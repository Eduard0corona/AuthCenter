using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Contracts.Requests.Federation;
using AuthCenter.Contracts.Responses;
using AuthCenter.Contracts.Responses.Auth;
using AuthCenter.Contracts.Responses.Federation;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AuthCenter.IntegrationTests;

/// <summary>Two hosts over one database: organization self-service switched on in one and off in the other.</summary>
public sealed class ApplicationJoinHosts : IDisposable
{
    public const string AdministratorEmail = "administrator@authcenter.test";

    public static readonly Dictionary<string, string?> SelfService = new()
    {
        ["Organizations:Enabled"] = "true",
        ["Organizations:TermsVersion"] = "2026-12",
        ["Organizations:TermsUrl"] = "https://authcenter.test/terms",
        ["Organizations:DataProcessingUrl"] = "https://authcenter.test/data-processing",
        ["Organizations:AdministratorEmail"] = AdministratorEmail
    };

    public const string ClientAddress = "203.0.113.7";

    private readonly FederationAuthCenterFactory _root = new();
    private readonly SqlServerWebApplicationFactory _sqlServerRoot = new(SelfService.ToDictionary(item => item.Key, item => item.Value!));
    private readonly Lazy<WebApplicationFactory<Program>> _sqlServer;

    public ApplicationJoinHosts()
    {
        _sqlServer = new(() => _sqlServerRoot.WithWebHostBuilder(UseClientAddress));
        SwitchedOn = With(SelfService);
        SwitchedOff = With([]);
        // One after the other: both seed the same database.
        _ = SwitchedOn.Services;
        _ = SwitchedOff.Services;
    }

    public WebApplicationFactory<Program> SwitchedOn { get; }
    public WebApplicationFactory<Program> SwitchedOff { get; }
    public FakeIdentityProviders IdentityProviders => _root.IdentityProviders;

    /// <summary>Switched on, for what the in-memory database cannot do: passkeys and concurrency.</summary>
    public WebApplicationFactory<Program> SqlServer => _sqlServer.Value;

    public void Dispose()
    {
        if (_sqlServer.IsValueCreated)
            _sqlServerRoot.Dispose();
        SwitchedOn.Dispose();
        SwitchedOff.Dispose();
        _root.Dispose();
    }

    private WebApplicationFactory<Program> With(Dictionary<string, string?> settings) => _root.WithWebHostBuilder(builder =>
    {
        UseClientAddress(builder);
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(settings));
    });

    private static void UseClientAddress(IWebHostBuilder builder) =>
        builder.ConfigureServices(services => services.AddTransient<IStartupFilter, ClientAddressFilter>());

    /// <summary>The in-memory server has no connection, so its requests carry no client address.</summary>
    private sealed class ClientAddressFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, following) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(ClientAddress);
                return following(context);
            });
            next(app);
        };
    }
}

/// <summary>
/// An existing account enters the organizations panel: it proves who it is, accepts, completes
/// every step the sign-in requires and only then gets access.
/// </summary>
public sealed class ApplicationJoinTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string Panel = DomainConstants.SystemCodes.Organizations;
    private const string AcceptedPurpose = "application_join_accepted";
    private const string OfferPurpose = "application_join";
    private const string UserAgent = "application-join-tests";
    private const string Denied = "You do not have access to this application.";

    private WebApplicationFactory<Program> On => hosts.SwitchedOn;
    private WebApplicationFactory<Program> Off => hosts.SwitchedOff;
    private WebApplicationFactory<Program> SqlServer => hosts.SqlServer;

    // --- Joining ---------------------------------------------------------------------------

    [Fact]
    public async Task ExistingAccount_JoinsThePanel_OnlyAfterAcceptingAndProvingTheSecondFactor()
    {
        var person = await CreatePersonAsync();
        using var browser = Browser(On);

        var offer = await ReadDataAsync(await LoginAsync(browser, person));
        Assert.True(offer.GetProperty("requiresJoin").GetBoolean());
        Assert.Equal("AuthCenter para empresas", offer.GetProperty("applicationName").GetString());
        Assert.Equal(person.Email, offer.GetProperty("email").GetString());
        Assert.Equal(600, offer.GetProperty("expiresIn").GetInt32());
        Assert.False(await HasAccessRowAsync(person));
        await AssertOffersAuditedAsync(person, 1);

        var enrollment = await ReadDataAsync(await JoinAsync(browser, offer));
        Assert.True(enrollment.GetProperty("requiresMfaEnrollment").GetBoolean());
        Assert.False(await HasAccessRowAsync(person));
        Assert.False(await WasAuditedAsync(person, "APPLICATION_JOINED"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/ui-api/session")).StatusCode);

        var enrolled = await ReadDataAsync(await EnrollAsync(browser, enrollment));
        Assert.Equal(person.Email, enrolled.GetProperty("user").GetProperty("email").GetString());
        Assert.NotEmpty(enrolled.GetProperty("backupCodes").EnumerateArray());
        await AssertJoinedAsync(person, "pwd otp mfa");
        await AssertOffersAuditedAsync(person, 1);
        var session = await ReadDataAsync(await browser.GetAsync("/ui-api/session"));
        Assert.Contains(Panel, session.GetProperty("user").GetProperty("applications").EnumerateArray().Select(item => item.GetString()));

        // From now on it is one more application of the account.
        using var again = Browser(On);
        Assert.True((await ReadDataAsync(await LoginAsync(again, person))).GetProperty("requiresMfa").GetBoolean());
    }

    [Fact]
    public async Task AccountWithASecondFactor_JoinsAfterVerifyingIt()
    {
        var person = await CreatePersonAsync();
        var secret = await EnableTotpAsync(person);
        using var browser = Browser(On);

        var pending = await ReadDataAsync(await JoinAsync(browser, await ReadDataAsync(await LoginAsync(browser, person))));
        Assert.True(pending.GetProperty("requiresMfa").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, (await VerifyMfaAsync(browser, pending, "000000")).StatusCode);
        Assert.False(await HasAccessRowAsync(person));

        Assert.Equal(HttpStatusCode.OK, (await VerifyMfaAsync(browser, pending, TestTotp.Code(secret))).StatusCode);
        await AssertJoinedAsync(person, "pwd otp mfa");
    }

    [Fact]
    public async Task AbandoningTheSecondFactor_LeavesNoAccess_AndAsksAgain()
    {
        var person = await CreatePersonAsync();
        using (var browser = Browser(On))
            Assert.True((await ReadDataAsync(await JoinAsync(browser, await ReadDataAsync(await LoginAsync(browser, person))))).GetProperty("requiresMfaEnrollment").GetBoolean());
        Assert.False(await HasAccessRowAsync(person));

        // The acceptance lasts a few minutes: signing in again shortly after continues where it was.
        using (var browser = Browser(On))
            Assert.True((await ReadDataAsync(await LoginAsync(browser, person))).GetProperty("requiresMfaEnrollment").GetBoolean());
        Assert.False(await HasAccessRowAsync(person));

        await ExpireAcceptanceAsync(person);
        using (var browser = Browser(On))
            Assert.True((await ReadDataAsync(await LoginAsync(browser, person))).GetProperty("requiresJoin").GetBoolean());
        Assert.False(await HasAccessRowAsync(person));
        Assert.False(await WasAuditedAsync(person, "APPLICATION_JOINED"));
    }

    [Fact]
    public async Task AcceptanceThatExpiresWhileEnrollingTheFactor_IsAskedForAgain_BeforeEnablingIt()
    {
        var person = await CreatePersonAsync();
        using var browser = Browser(On);
        var enrollment = await ReadDataAsync(await JoinAsync(browser, await ReadDataAsync(await LoginAsync(browser, person))));
        await ExpireAcceptanceAsync(person);

        var offer = await ReadDataAsync(await EnrollAsync(browser, enrollment));

        // The factor is not enabled yet, so its backup codes are not lost with this answer.
        Assert.True(offer.GetProperty("requiresJoin").GetBoolean());
        await AssertOffersAuditedAsync(person, 2);
        Assert.False(await InDatabaseAsync(db => db.UserMfaCredentials.AnyAsync(item => item.UserId == person.Id && item.IsEnabled)));
        Assert.False(await HasAccessRowAsync(person));
        var again = await ReadDataAsync(await JoinAsync(browser, offer));
        Assert.Equal(HttpStatusCode.OK, (await EnrollAsync(browser, again)).StatusCode);
        await AssertJoinedAsync(person, "pwd otp mfa");
    }

    [Fact]
    public async Task AcceptanceThatExpiresBeforeTheCode_IsAskedForAgain()
    {
        var person = await CreatePersonAsync();
        var secret = await EnableTotpAsync(person);
        using var browser = Browser(On);
        var pending = await ReadDataAsync(await JoinAsync(browser, await ReadDataAsync(await LoginAsync(browser, person))));
        await ExpireAcceptanceAsync(person);

        var offer = await ReadDataAsync(await VerifyMfaAsync(browser, pending, TestTotp.Code(secret)));

        Assert.True(offer.GetProperty("requiresJoin").GetBoolean());
        await AssertOffersAuditedAsync(person, 2);
        // Accepting again does not stand in for the second factor.
        Assert.True((await ReadDataAsync(await JoinAsync(browser, offer))).GetProperty("requiresMfa").GetBoolean());
        Assert.False(await HasAccessRowAsync(person));
    }

    [RelationalFact]
    public async Task PasskeySignIn_AlsoAsksBeforeJoining()
    {
        var person = await CreatePersonAsync(SqlServer);
        using var passkey = await AddPasskeyAsync(person);
        using var browser = Browser(SqlServer);
        await AssertDeniedByApiAsync(await PasskeyLoginAsync(browser, passkey, person, api: true), HttpStatusCode.Unauthorized, SqlServer);

        var offer = await ReadDataAsync(await PasskeyLoginAsync(browser, passkey, person));
        Assert.True(offer.GetProperty("requiresJoin").GetBoolean());
        await AssertOffersAuditedAsync(person, 2);
        Assert.Equal(person.Email, offer.GetProperty("email").GetString());
        Assert.False(await HasAccessRowAsync(person));

        // A passkey is already a second factor: accepting completes the sign-in.
        var signedIn = await ReadDataAsync(await JoinAsync(browser, offer));
        Assert.Equal(person.Email, signedIn.GetProperty("user").GetProperty("email").GetString());
        await AssertJoinedAsync(person, $"{DomainConstants.AuthenticationMethods.ProofOfPossession} {DomainConstants.AuthenticationMethods.MultiFactor}");
    }

    [Fact]
    public async Task TemporaryPassword_IsReplacedBeforeJoiningCompletes()
    {
        var person = await CreatePersonAsync(mustChangePassword: true);
        using var browser = Browser(On);

        var change = await ReadDataAsync(await JoinAsync(browser, await ReadDataAsync(await LoginAsync(browser, person))));
        Assert.True(change.GetProperty("requiresPasswordChange").GetBoolean());
        Assert.False(await HasAccessRowAsync(person));

        var enrollment = await ReadDataAsync(await browser.PostAsJsonAsync("/ui-api/session/forced-change", new ForcedChangePasswordRequest
        {
            ForcedChangePendingToken = change.GetProperty("passwordChangeToken").GetString()!,
            NewPassword = TestSecretGenerator.CreatePassword()
        }));
        Assert.True(enrollment.GetProperty("requiresMfaEnrollment").GetBoolean());
        Assert.False(await HasAccessRowAsync(person));

        Assert.Equal(HttpStatusCode.OK, (await EnrollAsync(browser, enrollment)).StatusCode);
        await AssertJoinedAsync(person, "pwd otp mfa");
    }

    [Fact]
    public async Task EmailedSignInLink_AlsoAsksBeforeJoining()
    {
        var person = await CreatePersonAsync();
        await SetPanelAsync(settings => settings.AllowMagicLink = true);
        try
        {
            using var browser = Browser(On);
            await browser.PostAsJsonAsync("/api/auth/magic-link/request", new MagicLinkRequest { Email = person.Email, ApplicationCode = Panel });
            await AssertOffersAuditedAsync(person, 0);

            var offer = await ReadDataAsync(await browser.PostAsJsonAsync("/ui-api/session/magic-link", new { token = (await LatestMagicLinkAsync(person)).Secret }));
            Assert.True(offer.GetProperty("requiresJoin").GetBoolean());
            await AssertOffersAuditedAsync(person, 1);
            Assert.False(await HasAccessRowAsync(person));
            Assert.Equal(HttpStatusCode.OK, (await EnrollAsync(browser, await ReadDataAsync(await JoinAsync(browser, offer)))).StatusCode);
            await AssertJoinedAsync(person, "otp mfa");
        }
        finally
        {
            await SetPanelAsync(settings => settings.AllowMagicLink = false);
        }
    }

    [Fact]
    public async Task FederatedSignIn_AlsoAsksBeforeJoining()
    {
        var person = await CreatePersonAsync();
        var idp = hosts.IdentityProviders.CreateOidc();
        var provider = await CreatePanelProviderAsync(idp);
        using var browser = Browser(On);

        var offer = await ReadDataAsync(await FederateAsync(browser, provider, idp, person.Email));
        Assert.True(offer.GetProperty("requiresJoin").GetBoolean());
        await AssertOffersAuditedAsync(person, 1);
        Assert.False(await HasAccessRowAsync(person));
        Assert.Equal(HttpStatusCode.OK, (await EnrollAsync(browser, await ReadDataAsync(await JoinAsync(browser, offer)))).StatusCode);
        await AssertJoinedAsync(person, "fed otp mfa");

        // Switched off, the provider brings nobody new in.
        var stranger = await CreatePersonAsync();
        using var closed = Browser(Off);
        await AssertDeniedAsync(await FederateAsync(closed, provider, idp, stranger.Email));
        Assert.False(await HasAccessRowAsync(stranger));
        var newcomer = $"new-{Guid.NewGuid():N}@example.com";
        var refused = await FederateAsync(closed, provider, idp, newcomer);
        Assert.Equal("REGISTRATION_CLOSED", await ErrorCodeAsync(refused));
        Assert.False(await InDatabaseAsync(db => db.Users.AnyAsync(user => user.Email == newcomer)));
    }

    // --- The token -------------------------------------------------------------------------

    [Fact]
    public async Task JoinToken_WorksOnce_AndNotForAnotherApplication()
    {
        var person = await CreatePersonAsync();
        var other = await CreateOpenApplicationAsync();
        using var browser = Browser(On);
        var offer = await ReadDataAsync(await LoginAsync(browser, person));

        var enrollment = await ReadDataAsync(await JoinAsync(browser, offer));

        await AssertInvalidOfferAsync(await JoinAsync(browser, offer));
        await AssertInvalidOfferAsync(await browser.PostAsJsonAsync("/ui-api/session/join", new { joinToken = "not-a-token" }));
        await AssertInvalidOfferAsync(await browser.PostAsJsonAsync("/ui-api/session/join", new { }));
        // Another single-use token of the same sign-in is not an offer.
        await AssertInvalidOfferAsync(await browser.PostAsJsonAsync("/ui-api/session/join", new { joinToken = enrollment.GetProperty("enrollmentToken").GetString() }));

        // The acceptance opens the panel and nothing else.
        await AssertDeniedAsync(await LoginAsync(browser, person, other.Code));
        Assert.Equal(HttpStatusCode.OK, (await EnrollAsync(browser, enrollment)).StatusCode);
        Assert.Equal([Panel], await InDatabaseAsync(db => db.UserApplicationAccesses.Where(item => item.UserId == person.Id).Select(item => item.ApplicationSystem.Code).ToListAsync()));

        // And it was used up: losing the access record does not let the person back in without asking.
        await InDatabaseAsync(async db =>
        {
            db.UserApplicationAccesses.RemoveRange(await db.UserApplicationAccesses.Where(item => item.UserId == person.Id).ToListAsync());
            return await db.SaveChangesAsync();
        });
        using var again = Browser(On);
        Assert.True((await ReadDataAsync(await LoginAsync(again, person))).GetProperty("requiresJoin").GetBoolean());
    }

    // --- Who is not offered to join ----------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevokedOrPendingAccess_IsNotOfferedToJoin(bool revoked)
    {
        var person = await CreatePersonAsync();
        await AddAccessRowAsync(person, revoked);
        using var browser = Browser(On);

        await AssertDeniedAsync(await LoginAsync(browser, person));
        await AssertNotInAsync(person);
    }

    [Fact]
    public async Task UnconfirmedEmail_IsNotOfferedToJoin()
    {
        var person = await CreatePersonAsync(emailConfirmed: false);
        using var browser = Browser(On);

        var login = await LoginAsync(browser, person);
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        Assert.Equal("EMAIL_NOT_CONFIRMED", await ErrorCodeAsync(login));
        Assert.False(await HasAccessRowAsync(person));
    }

    /// <summary>Joining is another way in, so it follows the domains that registering does.</summary>
    [Fact]
    public async Task EmailDomainThePanelDoesNotAllow_IsNotOfferedToJoin()
    {
        var stranger = await CreatePersonAsync();
        var member = await CreatePersonAsync();
        await AddToOrganizationAsync(member, OrganizationStatus.Active);
        var accepted = await CreatePersonAsync();
        using var late = Browser(On);
        var offer = await ReadDataAsync(await LoginAsync(late, accepted));
        await AllowDomainsAsync("acme.test");
        try
        {
            using var browser = Browser(On);
            await AssertDeniedAsync(await LoginAsync(browser, stranger));
            await AssertNotInAsync(stranger);

            // Offered before the domains changed.
            await AssertDeniedAsync(await JoinAsync(late, offer));
            await AssertNotInAsync(accepted);

            // Whoever is in an organization was let in by its team or by AuthCenter's administrator.
            Assert.True((await ReadDataAsync(await LoginAsync(browser, member))).GetProperty("requiresJoin").GetBoolean());

            await AllowDomainsAsync("acme.test, @Example.com");
            Assert.True((await ReadDataAsync(await LoginAsync(browser, stranger))).GetProperty("requiresJoin").GetBoolean());
        }
        finally
        {
            await AllowDomainsAsync(null);
        }
    }

    private Task AllowDomainsAsync(string? domains) => InDatabaseAsync(async db =>
    {
        (await db.ApplicationRegistrationSettings.SingleAsync(item => item.ApplicationSystem.Code == Panel)).AllowedEmailDomains = domains;
        return await db.SaveChangesAsync();
    });

    /// <summary>A passkey does not ask for a confirmed address by itself, so joining has to.</summary>
    [RelationalFact]
    public async Task PasskeySignIn_OffersNothing_ToWhoMayNotJoin()
    {
        var unconfirmed = await CreatePersonAsync(SqlServer, emailConfirmed: false);
        var revoked = await CreatePersonAsync(SqlServer);
        await AddAccessRowAsync(revoked, revoked: true);
        foreach (var person in new[] { unconfirmed, revoked })
        {
            using var passkey = await AddPasskeyAsync(person);
            using var browser = Browser(SqlServer);
            await AssertDeniedAsync(await PasskeyLoginAsync(browser, passkey, person));
            await AssertNotInAsync(person);
        }
    }

    [Fact]
    public async Task OtherInternalApplications_StillDenyAccess()
    {
        var person = await CreatePersonAsync();
        var application = await CreateOpenApplicationAsync();
        using var browser = Browser(On);

        await AssertDeniedAsync(await LoginAsync(browser, person, application.Code));
        await AssertDeniedAsync(await LoginAsync(browser, person, DomainConstants.SystemCodes.AuthCenter));
        Assert.False(await HasAccessRowAsync(person));
    }

    // --- Switched off ------------------------------------------------------------------------

    [Fact]
    public async Task SwitchedOff_NobodyNewRegistersNorJoins_ButMembersStillDo()
    {
        using var browser = Browser(Off);
        Assert.False(await OffersRegistrationAsync(browser, Panel));
        Assert.True(await OffersRegistrationAsync(browser, (await CreateOpenApplicationAsync()).Code));
        using (var open = Browser(On))
            Assert.True(await OffersRegistrationAsync(open, Panel));

        foreach (var path in new[] { "/ui-api/session/register", "/api/auth/register" })
        {
            var email = $"late-{Guid.NewGuid():N}@example.com";
            var refused = await browser.PostAsJsonAsync(path, new RegisterRequest { FullName = "Ana", Email = email, Password = TestSecretGenerator.CreatePassword(), ApplicationCode = Panel });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("REGISTRATION_CLOSED", await ErrorCodeAsync(refused));
            Assert.False(await InDatabaseAsync(db => db.Users.AnyAsync(user => user.Email == email)));
        }

        var stranger = await CreatePersonAsync();
        await AssertDeniedAsync(await LoginAsync(browser, stranger));

        foreach (var status in new[] { OrganizationStatus.Active, OrganizationStatus.Suspended })
        {
            var member = await CreatePersonAsync();
            await AddToOrganizationAsync(member, status);
            using var own = Browser(Off);
            var offer = await ReadDataAsync(await LoginAsync(own, member));
            Assert.True(offer.GetProperty("requiresJoin").GetBoolean());
            Assert.Equal(HttpStatusCode.OK, (await EnrollAsync(own, await ReadDataAsync(await JoinAsync(own, offer)))).StatusCode);
            await AssertJoinedAsync(member, "pwd otp mfa");
        }

        var former = await CreatePersonAsync();
        await AddToOrganizationAsync(former, OrganizationStatus.Closed);
        await AssertDeniedAsync(await LoginAsync(browser, former));
    }

    // --- Losing the right to join after accepting ----------------------------------------------

    [Theory]
    [InlineData("user-inactive")]
    [InlineData("revoked")]
    [InlineData("application-inactive")]
    [InlineData("switched-off")]
    public async Task AcceptedOffer_LetsNobodyIn_WhoMayNoLongerJoin(string change)
    {
        var person = await CreatePersonAsync();
        using var browser = Browser(On);
        using var closed = Browser(Off);
        var enrollment = await ReadDataAsync(await JoinAsync(browser, await ReadDataAsync(await LoginAsync(browser, person))));
        var secret = await StartEnrollmentAsync(browser, enrollment);

        await LoseEligibilityAsync(person, change);
        try
        {
            var finished = await FinishEnrollmentAsync(change == "switched-off" ? closed : browser, enrollment, secret);

            Assert.False(finished.IsSuccessStatusCode);
            Assert.Contains(await ErrorCodeAsync(finished), new[] { "ACCESS_DENIED", "USER_INACTIVE" });
            await AssertNotInAsync(person);
        }
        finally
        {
            await SetPanelActiveAsync(true);
        }
    }

    [Theory]
    [InlineData("user-inactive")]
    [InlineData("revoked")]
    [InlineData("application-inactive")]
    [InlineData("switched-off")]
    public async Task IssuingTheSession_ChecksTheAcceptanceAgain(string change)
    {
        var person = await CreatePersonAsync();
        await AcceptAsync(person);

        await LoseEligibilityAsync(person, change);
        try
        {
            await using var scope = (change == "switched-off" ? Off : On).Services.CreateAsyncScope();
            var issued = await IssueAsync(scope.ServiceProvider, person);

            Assert.False(issued.IsSuccess);
            Assert.Equal("ACCESS_DENIED", issued.ErrorCode);
            await AssertNotInAsync(person);
        }
        finally
        {
            await SetPanelActiveAsync(true);
        }
    }

    [Fact]
    public async Task Acceptance_IsOnlyForThePersonWhoAccepted()
    {
        var person = await CreatePersonAsync();
        var other = await CreatePersonAsync();
        await AcceptAsync(person);
        await using var scope = On.Services.CreateAsyncScope();

        Assert.Equal("ACCESS_DENIED", (await IssueAsync(scope.ServiceProvider, other)).ErrorCode);
        await AssertNotInAsync(other);
        Assert.False(await HasAccessRowAsync(person));

        Assert.True((await IssueAsync(scope.ServiceProvider, person)).IsSuccess);
        await AssertJoinedAsync(person, "pwd");
    }

    // --- The JSON API ------------------------------------------------------------------------

    [Fact]
    public async Task ApiLogin_KeepsItsContract()
    {
        var person = await CreatePersonAsync();
        using var api = Browser(On);

        var login = await LoginAsync(api, person, path: "/api/auth/login");

        await AssertDeniedByApiAsync(login, HttpStatusCode.Unauthorized);
        Assert.False(await HasAccessRowAsync(person));
        await AssertOffersAuditedAsync(person, 1);
    }

    [Fact]
    public async Task EveryApiSignIn_KeepsItsContract()
    {
        var person = await CreatePersonAsync();
        using var api = Browser(On);

        await SetPanelAsync(settings => settings.AllowMagicLink = true);
        try
        {
            await api.PostAsJsonAsync("/api/auth/magic-link/request", new MagicLinkRequest { Email = person.Email, ApplicationCode = Panel });
            await AssertDeniedByApiAsync(
                await api.PostAsJsonAsync("/api/auth/magic-link/verify", new VerifyMagicLinkRequest { Token = (await LatestMagicLinkAsync(person)).Secret, ApplicationCode = Panel }),
                HttpStatusCode.Unauthorized);
        }
        finally
        {
            await SetPanelAsync(settings => settings.AllowMagicLink = false);
        }

        // The later steps of a hosted sign-in whose acceptance expired, finished through the API.
        await EnableTotpAsync(person);
        var pending = await ReadDataAsync(await JoinAsync(api, await ReadDataAsync(await LoginAsync(api, person))));
        await ExpireAcceptanceAsync(person);
        await AssertDeniedByApiAsync(
            await api.PostAsJsonAsync("/api/auth/mfa/verify", new VerifyMfaRequest { MfaPendingToken = pending.GetProperty("mfaPendingToken").GetString()!, TotpCode = "000000" }),
            HttpStatusCode.BadRequest);

        var temporary = await CreatePersonAsync(mustChangePassword: true);
        var change = await ReadDataAsync(await JoinAsync(api, await ReadDataAsync(await LoginAsync(api, temporary))));
        await ExpireAcceptanceAsync(temporary);
        await AssertDeniedByApiAsync(await api.PostAsJsonAsync("/api/auth/forced-change-password", new ForcedChangePasswordRequest
        {
            ForcedChangePendingToken = change.GetProperty("passwordChangeToken").GetString()!, NewPassword = TestSecretGenerator.CreatePassword()
        }), HttpStatusCode.BadRequest);

        var idp = hosts.IdentityProviders.CreateOidc();
        var provider = await CreatePanelProviderAsync(idp);
        var begin = await ReadDataAsync(await api.PostAsJsonAsync("/api/federation/oidc/begin", new BeginOidcFederationRequest { ProviderId = provider.Id }));
        var callback = QueryHelpers.ParseQuery(new Uri(idp.SignIn(begin.GetProperty("authorizationUrl").GetString()!, new FakeUpstreamUser(Guid.NewGuid().ToString("N"), person.Email))).Query);
        await AssertDeniedByApiAsync(await api.PostAsJsonAsync("/api/federation/oidc/complete", new CompleteOidcFederationRequest
        {
            InteractionId = begin.GetProperty("interactionId").GetString()!, State = callback["state"].ToString(), Code = callback["code"].ToString()
        }), HttpStatusCode.Unauthorized);
        Assert.False(await HasAccessRowAsync(person));
        Assert.False(await HasAccessRowAsync(temporary));
        await AssertOffersAuditedAsync(person, 4);
        await AssertOffersAuditedAsync(temporary, 2);
    }

    // --- Configuration and SQL Server ----------------------------------------------------------

    [Fact]
    public void SelfServiceWithoutItsTermsOrItsAdministrator_FailsStartup()
    {
        using var root = new AuthCenterWebApplicationFactory();
        using var factory = root.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Organizations:Enabled"] = "true" })));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Organizations:TermsVersion", exception.ToString());
        Assert.Contains("Organizations:AdministratorEmail", exception.ToString());
    }

    [RelationalFact]
    public async Task OnSqlServer_OneAcceptance_GrantsAccessOnce_WithItsAuditEntry()
    {
        var person = await CreatePersonAsync(SqlServer);
        await AcceptAsync(person);

        var issued = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            await using var scope = SqlServer.Services.CreateAsyncScope();
            return await IssueAsync(scope.ServiceProvider, person);
        }));

        Assert.Contains(issued, result => result.IsSuccess);
        Assert.All(issued.Where(result => !result.IsSuccess), result => Assert.Equal("ACCESS_DENIED", result.ErrorCode));
        await AssertJoinedAsync(person, "pwd");
    }

    // --- Steps -------------------------------------------------------------------------------

    private static HttpClient Browser(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri(HttpsAuthCenterFactory.Authority),
            AllowAutoRedirect = false,
            HandleCookies = true
        });
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }

    private static Task<HttpResponseMessage> LoginAsync(HttpClient browser, Person person, string application = Panel, string path = "/ui-api/session/login") =>
        browser.PostAsJsonAsync(path, new LoginRequest { Email = person.Email, Password = person.Password, ApplicationCode = application });

    private static Task<HttpResponseMessage> JoinAsync(HttpClient browser, JsonElement offer) =>
        browser.PostAsJsonAsync("/ui-api/session/join", new { joinToken = offer.GetProperty("joinToken").GetString() });

    private static Task<HttpResponseMessage> VerifyMfaAsync(HttpClient browser, JsonElement pending, string code) =>
        browser.PostAsJsonAsync("/ui-api/session/mfa", new VerifyMfaRequest { MfaPendingToken = pending.GetProperty("mfaPendingToken").GetString()!, TotpCode = code });

    private static async Task<HttpResponseMessage> EnrollAsync(HttpClient browser, JsonElement step) =>
        await FinishEnrollmentAsync(browser, step, await StartEnrollmentAsync(browser, step));

    private static async Task<string> StartEnrollmentAsync(HttpClient browser, JsonElement step) =>
        (await ReadDataAsync(await browser.PostAsJsonAsync("/ui-api/session/mfa/enrollment/start", new TotpEnrollmentRequest { EnrollmentToken = step.GetProperty("enrollmentToken").GetString()! })))
            .GetProperty("secretBase32").GetString()!;

    private static Task<HttpResponseMessage> FinishEnrollmentAsync(HttpClient browser, JsonElement step, string secret) =>
        browser.PostAsJsonAsync("/ui-api/session/mfa/enrollment/complete", new TotpEnrollmentRequest
        {
            EnrollmentToken = step.GetProperty("enrollmentToken").GetString()!,
            TotpCode = TestTotp.Code(secret)
        });

    private static async Task<HttpResponseMessage> PasskeyLoginAsync(HttpClient browser, TestPasskey passkey, Person person, bool api = false)
    {
        var path = api ? "/api/auth/passkeys/login" : "/ui-api/session/passkey";
        var options = await ReadDataAsync(await browser.PostAsJsonAsync($"{path}/options", new BeginPasskeyLoginRequest { ApplicationCode = Panel, Email = person.Email }));
        return await browser.PostAsJsonAsync($"{path}/complete", new CompletePasskeyLoginRequest
        {
            InteractionId = options.GetProperty("interactionId").GetString()!,
            CredentialJson = passkey.Assert(options.GetProperty("publicKey"), person.Id)
        });
    }

    private static async Task<HttpResponseMessage> FederateAsync(HttpClient browser, FederationProviderDto provider, FakeOidcProvider idp, string email)
    {
        var start = await ReadDataAsync(await browser.PostAsJsonAsync("/ui-api/session/federation/start", new { providerId = provider.Id, applicationCode = Panel }));
        var callback = await browser.GetAsync(new Uri(idp.SignIn(start.GetProperty("redirectUrl").GetString()!, new FakeUpstreamUser(Guid.NewGuid().ToString("N"), email))).PathAndQuery);
        var location = callback.Headers.Location!.OriginalString;
        var handle = QueryHelpers.ParseQuery(location[location.IndexOf('?')..])["federation_result"].ToString();
        return await browser.PostAsJsonAsync("/ui-api/session/federation/complete", new { handle });
    }

    private static async Task<bool> OffersRegistrationAsync(HttpClient browser, string application) =>
        (await ReadDataAsync(await browser.GetAsync($"/ui-api/session/login-options?applicationCode={application}"))).GetProperty("allowSelfRegistration").GetBoolean();

    // Straight through the services, up to the acceptance.
    private async Task AcceptAsync(Person person)
    {
        await using var scope = person.Host.Services.CreateAsyncScope();
        var joins = scope.ServiceProvider.GetRequiredService<IApplicationJoinService>();
        var user = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(person.Id.ToString());
        var panel = await scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>().ApplicationSystems.AsNoTracking().SingleAsync(item => item.Code == Panel);
        var check = await joins.CheckAsync(user!, panel, AuthCenter.Application.Models.AuthenticationContext.Password);
        Assert.False(check.IsAdmitted);
        var offer = await joins.AcceptAsync(check.JoinToken!);
        Assert.Equal((person.Id, Panel, "pwd"), (offer!.UserId, offer.ApplicationCode, offer.Authentication.MethodsValue));
    }

    private static async Task<AuthCenter.Application.Common.OperationResult<AuthResponse>> IssueAsync(IServiceProvider services, Person person)
    {
        var user = await services.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(person.Id.ToString());
        var panelId = await services.GetRequiredService<AuthCenterDbContext>().ApplicationSystems.Where(item => item.Code == Panel).Select(item => item.Id).SingleAsync();
        return await services.GetRequiredService<IAuthenticationSessionIssuer>().IssueAsync(user!, panelId, Panel, null, null);
    }

    // --- Data --------------------------------------------------------------------------------

    private sealed record Person(Guid Id, string Email, string Password, WebApplicationFactory<Program> Host);

    /// <summary>An account with no access to any application.</summary>
    private async Task<Person> CreatePersonAsync(WebApplicationFactory<Program>? host = null, bool emailConfirmed = true, bool mustChangePassword = false)
    {
        var person = new Person(Guid.NewGuid(), $"join-{Guid.NewGuid():N}@example.com", TestSecretGenerator.CreatePassword(), host ?? On);
        await using var scope = person.Host.Services.CreateAsyncScope();
        var created = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().CreateAsync(new ApplicationUser
        {
            Id = person.Id,
            FullName = "Ana Existente",
            Email = person.Email,
            UserName = person.Email,
            EmailConfirmed = emailConfirmed,
            HasLocalPassword = true,
            MustChangePassword = mustChangePassword,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        }, person.Password);
        Assert.True(created.Succeeded, string.Join(", ", created.Errors.Select(error => error.Description)));
        return person;
    }

    private async Task<string> EnableTotpAsync(Person person)
    {
        await using var scope = person.Host.Services.CreateAsyncScope();
        var mfa = scope.ServiceProvider.GetRequiredService<IMfaService>();
        var secret = (await mfa.SetupTotpAsync(person.Id)).Data!.SecretBase32;
        Assert.True((await mfa.EnableTotpAsync(person.Id, new EnableMfaRequest { TotpCode = TestTotp.Code(secret) })).IsSuccess);
        return secret;
    }

    private async Task<TestPasskey> AddPasskeyAsync(Person person)
    {
        var passkey = new TestPasskey();
        await using var scope = person.Host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var stored = await users.AddOrUpdatePasskeyAsync((await users.FindByIdAsync(person.Id.ToString()))!, passkey.ToStoredCredential());
        Assert.True(stored.Succeeded);
        return passkey;
    }

    private Task AddAccessRowAsync(Person person, bool revoked) => InDatabaseAsync(person.Host, async db =>
    {
        db.UserApplicationAccesses.Add(new UserApplicationAccess
        {
            Id = Guid.NewGuid(),
            UserId = person.Id,
            ApplicationSystemId = await db.ApplicationSystems.Where(item => item.Code == Panel).Select(item => item.Id).SingleAsync(),
            IsActive = false,
            CreatedAt = DateTime.UtcNow,
            RevokedAt = revoked ? DateTime.UtcNow : null
        });
        return await db.SaveChangesAsync();
    });

    private Task AddToOrganizationAsync(Person person, OrganizationStatus status) => InDatabaseAsync(person.Host, db =>
    {
        db.OrganizationMembers.Add(new OrganizationMember
        {
            Id = Guid.NewGuid(),
            UserId = person.Id,
            Role = OrganizationMemberRole.Reader,
            CreatedAt = DateTime.UtcNow,
            Organization = new Organization
            {
                Id = Guid.NewGuid(),
                Name = $"Acme {Guid.NewGuid():N}",
                Status = status,
                CreatedByUserId = person.Id,
                CreatedAt = DateTime.UtcNow,
                AcceptedTermsVersion = "2026-12",
                AcceptedTermsAt = DateTime.UtcNow
            }
        });
        return db.SaveChangesAsync();
    });

    private Task LoseEligibilityAsync(Person person, string change) => change switch
    {
        "user-inactive" => InDatabaseAsync(async db =>
        {
            (await db.Users.SingleAsync(user => user.Id == person.Id)).IsActive = false;
            return await db.SaveChangesAsync();
        }),
        "revoked" => AddAccessRowAsync(person, revoked: true),
        "application-inactive" => SetPanelActiveAsync(false),
        // Nothing to change in the database: the sign-in finishes on the host where it is off.
        _ => Task.CompletedTask
    };

    private Task SetPanelActiveAsync(bool active) => InDatabaseAsync(async db =>
    {
        (await db.ApplicationSystems.SingleAsync(item => item.Code == Panel)).IsActive = active;
        return await db.SaveChangesAsync();
    });

    private async Task SetPanelAsync(Action<ApplicationRegistrationSettings> change)
    {
        await InDatabaseAsync(async db =>
        {
            change(await db.ApplicationRegistrationSettings.SingleAsync(item => item.ApplicationSystem.Code == Panel));
            return await db.SaveChangesAsync();
        });
        // As the console does when it changes them: the settings of an application are cached.
        On.Services.GetRequiredService<IMemoryCache>().Remove($"app_settings:{Panel}");
    }

    private Task ExpireAcceptanceAsync(Person person) => InDatabaseAsync(person.Host, async db =>
    {
        var acceptance = await db.TransientStates.SingleAsync(item => item.Purpose == AcceptedPurpose && item.Key.StartsWith(person.Id.ToString("N")));
        acceptance.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
        return await db.SaveChangesAsync();
    });

    private async Task<OutboxMail> LatestMagicLinkAsync(Person person)
    {
        await using var scope = person.Host.Services.CreateAsyncScope();
        return (await OutboxMail.ReadAsync(scope.ServiceProvider)).Last(mail => mail.Kind == "magic-link" && mail.ToEmail == person.Email);
    }

    private async Task<FederationProviderDto> CreatePanelProviderAsync(FakeOidcProvider idp)
    {
        using var admin = await CreateAdminClientAsync();
        await admin.AddReauthenticationProofAsync(AuthCenterWebApplicationFactory.AdminPassword, "admin.federation.change");
        var response = await admin.PostAsJsonAsync("/api/federation/providers", new UpsertFederationProviderRequest
        {
            ApplicationSystemId = await InDatabaseAsync(db => db.ApplicationSystems.Where(item => item.Code == Panel).Select(item => item.Id).SingleAsync()),
            Name = $"Panel-{Guid.NewGuid():N}",
            Protocol = "Oidc",
            Issuer = idp.Issuer,
            ClientId = idp.ClientId,
            ClientSecret = idp.ClientSecret,
            JitProvisioningEnabled = true,
            AccountLinkingMode = "VerifiedEmail",
            RequireVerifiedEmail = true
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ApiResponse<FederationProviderDto>>())!.Data!;
    }

    private async Task<(Guid Id, string Code)> CreateOpenApplicationAsync()
    {
        using var admin = await CreateAdminClientAsync();
        var code = "JOIN" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var created = await ReadDataAsync(await admin.PostAsJsonAsync("/api/applications", new { Code = code, Name = "Open " + code, RegistrationMode = "Open", AllowPasswordLogin = true }));
        return (created.GetProperty("id").GetGuid(), code);
    }

    private async Task<HttpClient> CreateAdminClientAsync()
    {
        var client = Browser(On);
        var auth = (await (await client.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Email = AuthCenterWebApplicationFactory.AdminEmail,
            Password = AuthCenterWebApplicationFactory.AdminPassword,
            ApplicationCode = DomainConstants.SystemCodes.AuthCenter
        })).Content.ReadFromJsonAsync<ApiResponse<AuthResponse>>())!.Data!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }

    private Task<T> InDatabaseAsync<T>(Func<AuthCenterDbContext, Task<T>> work) => InDatabaseAsync(On, work);

    private static async Task<T> InDatabaseAsync<T>(WebApplicationFactory<Program> host, Func<AuthCenterDbContext, Task<T>> work)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>());
    }

    // --- Expectations --------------------------------------------------------------------------

    private Task<bool> HasAccessRowAsync(Person person) => InDatabaseAsync(person.Host, db => db.UserApplicationAccesses.AnyAsync(item => item.UserId == person.Id));

    private Task<bool> WasAuditedAsync(Person person, string action) => InDatabaseAsync(person.Host, db => db.AuditLogs.AnyAsync(item => item.UserId == person.Id && item.Action == action));

    /// <summary>One active access, recorded once, and the methods the session was opened with.</summary>
    private async Task AssertJoinedAsync(Person person, string methods)
    {
        var access = Assert.Single(await InDatabaseAsync(person.Host, db => db.UserApplicationAccesses.AsNoTracking().Include(item => item.ApplicationSystem).Where(item => item.UserId == person.Id).ToListAsync()));
        Assert.Equal(Panel, access.ApplicationSystem.Code);
        Assert.True(access.IsActive);
        Assert.Null(access.RevokedAt);
        var audit = Assert.Single(await InDatabaseAsync(person.Host, db => db.AuditLogs.AsNoTracking().Where(item => item.UserId == person.Id && item.Action == "APPLICATION_JOINED").ToListAsync()));
        Assert.Equal(Panel, audit.ApplicationCode);
        Assert.Equal([methods], await InDatabaseAsync(person.Host, db => db.RefreshTokens
            .Where(item => item.UserId == person.Id && item.ApplicationCode == Panel).Select(item => item.AuthenticationMethods).Distinct().ToListAsync()));
    }

    /// <summary>One entry per offer made, with who, where and from where, and nowhere for its token.</summary>
    private static async Task AssertOffersAuditedAsync(Person person, int offers)
    {
        var entries = await InDatabaseAsync(person.Host, db => db.AuditLogs.AsNoTracking().Where(item => item.UserId == person.Id && item.Action == "APPLICATION_JOIN_OFFERED").ToListAsync());
        Assert.Equal(offers, entries.Count);
        Assert.All(entries, entry =>
        {
            Assert.Equal(Panel, entry.ApplicationCode);
            Assert.Equal(ApplicationJoinHosts.ClientAddress, entry.IpAddress);
            Assert.Equal(UserAgent, entry.UserAgent);
            Assert.Null(entry.EntityName);
            Assert.Null(entry.EntityId);
            Assert.Null(entry.MetadataJson);
        });
        Assert.False(await InDatabaseAsync(person.Host, db => db.AuditLogs.AnyAsync(item => item.UserId == person.Id && item.Action == "LOGIN_FAILED")));
    }

    private async Task AssertNotInAsync(Person person)
    {
        Assert.False(await InDatabaseAsync(person.Host, db => db.UserApplicationAccesses.AnyAsync(item => item.UserId == person.Id && item.IsActive)));
        Assert.False(await InDatabaseAsync(person.Host, db => db.RefreshTokens.AnyAsync(item => item.UserId == person.Id)));
        Assert.False(await WasAuditedAsync(person, "APPLICATION_JOINED"));
    }

    private static async Task AssertDeniedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("ACCESS_DENIED", await ErrorCodeAsync(response));
    }

    private async Task AssertDeniedByApiAsync(HttpResponseMessage response, HttpStatusCode status, WebApplicationFactory<Program>? host = null)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(status, response.StatusCode);
        var error = JsonSerializer.Deserialize<ApiResponse<object>>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal("ACCESS_DENIED", error.ErrorCode);
        Assert.Contains(error.Message, new[] { Denied, "User or application access is inactive." });
        foreach (var token in await InDatabaseAsync(host ?? On, db => db.TransientStates.Where(item => item.Purpose == OfferPurpose).Select(item => item.Key).ToListAsync()))
            Assert.DoesNotContain(token, body);
    }

    private static async Task AssertInvalidOfferAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("INVALID_JOIN_TOKEN", await ErrorCodeAsync(response));
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ApiResponse<object>>())?.ErrorCode;

    private static async Task<JsonElement> ReadDataAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("data").Clone();
    }
}

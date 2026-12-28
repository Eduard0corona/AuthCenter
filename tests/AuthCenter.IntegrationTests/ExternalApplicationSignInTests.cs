using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Contracts.Requests.Federation;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Services;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// Signing in towards an organization's application proves who the person is and gives no access: the
/// organization sees nobody who has not accepted. Only the hosted login does it, never the JSON API.
/// </summary>
public sealed class ExternalApplicationSignInTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string RedirectUri = "https://app.example.test/signin-authcenter";

    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

    private sealed record App(Guid Id, string Code, string ClientId, WebApplicationFactory<Program> Host);

    // --- Proving who one is --------------------------------------------------------------------

    [Fact]
    public async Task ExistingAccount_SignsInWithoutGettingAccess()
    {
        var app = await RegisterAsync();
        var person = await CreatePersonAsync(On);
        using var browser = Browser();

        var session = await DataAsync(await LoginAsync(browser, person, app));

        Assert.False(session.TryGetProperty("requiresJoin", out _));
        Assert.Equal(person.Email, session.GetProperty("user").GetProperty("email").GetString());
        await AssertSignedInWithoutAccessAsync(browser, person.Id, app);
        // Until the person accepts, the application gets no code.
        var answer = await AuthorizeAsync(browser, app);
        Assert.StartsWith(RedirectUri, answer);
        Assert.Contains("error=access_denied", answer);
        Assert.DoesNotContain("code=", answer);
    }

    [Fact]
    public async Task NewAccount_IsCreatedWithoutAccessNorRole()
    {
        var app = await RegisterAsync();
        var role = await AddRoleAsync(app);
        await ConfigureAsync(app, settings => settings.DefaultRoleId = role);
        var person = new OrganizationPerson(Guid.Empty, "Ana Nueva", $"new-{Guid.NewGuid():N}@example.com", TestSecretGenerator.CreatePassword());
        using var browser = Browser();

        var registered = await RegisterAsync(browser, person, app);

        Assert.True((await DataAsync(registered)).GetProperty("confirmationRequired").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/ui-api/session")).StatusCode);
        var id = await InDatabaseAsync(On, db => db.Users.Where(user => user.Email == person.Email).Select(user => user.Id).SingleAsync());
        await AssertHasNothingAsync(id, app);
        await AssertRefusedAsync(await LoginAsync(browser, person, app), "EMAIL_NOT_CONFIRMED");

        var mail = await MailAsync("email-confirmation", person);
        Assert.True((await browser.PostAsJsonAsync("/api/auth/confirm-email", new ConfirmEmailRequest { Email = person.Email, Token = mail.Secret })).IsSuccessStatusCode);
        await DataAsync(await LoginAsync(browser, person, app));

        await AssertSignedInWithoutAccessAsync(browser, id, app);

        // An address that already has an account gets the same answer.
        using var other = Browser();
        Assert.Equal(WithoutTrace(await registered.Content.ReadAsStringAsync()), WithoutTrace(await (await RegisterAsync(other, person, app)).Content.ReadAsStringAsync()));
    }

    [Theory]
    [InlineData("second-factor")]
    [InlineData("new-second-factor")]
    [InlineData("temporary-password")]
    [InlineData("magic-link")]
    public async Task EverySignInMethod_FollowsTheSameRule(string method)
    {
        var app = await RegisterAsync();
        var person = await CreatePersonAsync(On);
        using var browser = Browser();

        await DataAsync(await SignInAsync(browser, person, app, method));

        await AssertSignedInWithoutAccessAsync(browser, person.Id, app);
    }

    [RelationalFact]
    public async Task PasskeySignIn_FollowsTheSameRule()
    {
        var app = await RegisterAsync(host: hosts.SqlServer);
        var closed = await RegisterAsync("InviteOnly", hosts.SqlServer);
        var person = await CreatePersonAsync(hosts.SqlServer);
        using var passkey = await AddPasskeyAsync(person);
        using var browser = Browser(hosts.SqlServer);

        await DataAsync(await PasskeyLoginAsync(browser, passkey, person, app));
        await AssertSignedInWithoutAccessAsync(browser, person.Id, app);

        using var other = Browser(hosts.SqlServer);
        await AssertRefusedAsync(await PasskeyLoginAsync(other, passkey, person, closed), "ACCESS_DENIED");

        var unconfirmed = await CreatePersonAsync(hosts.SqlServer, emailConfirmed: false);
        using var itsPasskey = await AddPasskeyAsync(unconfirmed);
        await AssertRefusedAsync(await PasskeyLoginAsync(other, itsPasskey, unconfirmed, app), "EMAIL_NOT_CONFIRMED");
        await AssertHasNothingAsync(unconfirmed.Id, app);
    }

    /// <summary>What the person has in the application counts only while they have access to it.</summary>
    [Fact]
    public async Task SessionWithoutAccess_CarriesNoRolesNorPermissions()
    {
        var app = await RegisterAsync();
        var role = await AddRoleAsync(app);
        var person = await CreatePersonAsync(On);
        await InDatabaseAsync(On, async db =>
        {
            db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = person.Id, RoleId = role });
            // A role of no application, as those of AuthCenter's administrators.
            db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = person.Id, RoleId = await db.Roles.Where(item => item.IsSystemRole).Select(item => item.Id).FirstAsync() });
            return await db.SaveChangesAsync();
        });
        using var browser = Browser();

        var answered = (await DataAsync(await LoginAsync(browser, person, app))).GetProperty("user");
        var session = (await DataAsync(await browser.GetAsync("/ui-api/session"))).GetProperty("user");

        foreach (var user in new[] { answered, session })
        {
            Assert.Empty(user.GetProperty("roles").EnumerateArray());
            Assert.Empty(user.GetProperty("permissions").EnumerateArray());
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.GetAsync("/api/users")).StatusCode);

        await GiveAccessAsync(person, app);
        using var again = Browser();
        var withAccess = (await DataAsync(await LoginAsync(again, person, app))).GetProperty("user");
        Assert.NotEmpty(withAccess.GetProperty("roles").EnumerateArray());
        Assert.NotEmpty(withAccess.GetProperty("permissions").EnumerateArray());
    }

    /// <summary>The consent screen is where they are told that there is no room.</summary>
    [Fact]
    public async Task FullApplication_StillTellsWhoThePersonIs()
    {
        var app = await RegisterAsync();
        await FillAsync(app, 25);
        var person = await CreatePersonAsync(On);
        using var browser = Browser();

        await DataAsync(await LoginAsync(browser, person, app));

        await AssertSignedInWithoutAccessAsync(browser, person.Id, app);
    }

    // --- Who may not ---------------------------------------------------------------------------

    [Fact]
    public async Task InviteOnly_WithoutAccess_IsDenied()
    {
        var app = await RegisterAsync("InviteOnly");
        var person = await CreatePersonAsync(On);
        var member = await CreatePersonAsync(On);
        await GiveAccessAsync(member, app);
        using var browser = Browser();

        await AssertRefusedAsync(await LoginAsync(browser, person, app), "ACCESS_DENIED");
        await AssertHasNothingAsync(person.Id, app);
        // Neither to somebody new nor to somebody with an account.
        foreach (var email in new[] { $"new-{Guid.NewGuid():N}@example.com", person.Email })
            await AssertRefusedAsync(await RegisterAsync(browser, person with { Email = email }, app), "REGISTRATION_CLOSED", HttpStatusCode.BadRequest);

        await DataAsync(await LoginAsync(browser, member, app));
    }

    [Fact]
    public async Task WithdrawnPerson_IsDenied()
    {
        var app = await RegisterAsync();
        var person = await CreatePersonAsync(On);
        await GiveAccessAsync(person, app, active: false);
        using var browser = Browser();

        await AssertRefusedAsync(await LoginAsync(browser, person, app), "ACCESS_DENIED");

        await AssertHasNoSessionAsync(person.Id);
    }

    [Fact]
    public async Task UnconfirmedEmail_IsAskedToConfirm()
    {
        var app = await RegisterAsync();
        var person = await CreatePersonAsync(On, emailConfirmed: false);
        using var browser = Browser();

        await AssertRefusedAsync(await LoginAsync(browser, person, app), "EMAIL_NOT_CONFIRMED");
        // Whatever its settings say: the organization would take the address for proven.
        await ConfigureAsync(app, settings => settings.RequireEmailConfirmation = false);
        await AssertRefusedAsync(await LoginAsync(browser, person, app), "EMAIL_NOT_CONFIRMED");
        await AssertHasNothingAsync(person.Id, app);
        var newcomer = person with { Email = $"new-{Guid.NewGuid():N}@example.com" };
        Assert.True((await DataAsync(await RegisterAsync(browser, newcomer, app))).GetProperty("confirmationRequired").GetBoolean());
    }

    /// <summary>Having access already is no exception, whichever step asks.</summary>
    [Fact]
    public async Task UnconfirmedEmail_WithAccess_IsAskedToConfirmToo()
    {
        var app = await RegisterAsync();
        await ConfigureAsync(app, settings => (settings.RequireEmailConfirmation, settings.AllowMagicLink) = (false, true));
        var person = await CreatePersonAsync(On, emailConfirmed: false);
        await GiveAccessAsync(person, app);
        using var browser = Browser();

        await AssertRefusedAsync(await LoginAsync(browser, person, app), "EMAIL_NOT_CONFIRMED");
        Assert.True((await browser.PostAsJsonAsync("/api/auth/magic-link/request", new MagicLinkRequest { Email = person.Email, ApplicationCode = app.Code })).IsSuccessStatusCode);

        await AssertHasNoSessionAsync(person.Id);
        await using var scope = On.Services.CreateAsyncScope();
        Assert.DoesNotContain(await OutboxMail.ReadAsync(scope.ServiceProvider), mail => mail.ToEmail == person.Email);
        var user = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(person.Id.ToString());
        scope.ServiceProvider.GetRequiredService<SignInChannel>().IsHostedLogin = true;
        Assert.Equal("ACCESS_DENIED", (await scope.ServiceProvider.GetRequiredService<IAuthenticationSessionIssuer>().IssueAsync(user!, app.Id, app.Code, null, null)).ErrorCode);
    }

    /// <summary>The session of the browser is one: the one that says only who the person is replaces what the panel allowed.</summary>
    [Fact]
    public async Task SessionWithoutAccess_OpensNothingElse()
    {
        var app = await RegisterAsync();
        var person = await CreatePersonAsync(On);
        await SetPanelAccessAsync(On, person, active: true);
        var organization = await CreateOrganizationAsync(On, person);
        var others = await CreateInternalClientAsync();
        using var browser = Browser();
        var panel = await PanelAsync();
        // The second factor the panel asks for has its own tests.
        await ConfigureAsync(panel, settings => settings.RequireMfa = false);
        await DataAsync(await LoginAsync(browser, person, panel));
        await ConfigureAsync(panel, settings => settings.RequireMfa = true);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync($"/api/organizations/{organization}")).StatusCode);

        var csrf = (await DataAsync(await browser.GetAsync("/ui-api/session"))).GetProperty("csrfToken").GetString();
        browser.DefaultRequestHeaders.Add("X-AuthCenter-CSRF", csrf);
        await DataAsync(await LoginAsync(browser, person, app));

        await AssertSignedInWithoutAccessAsync(browser, person.Id, app);
        Assert.Equal("ORGANIZATION_SIGN_IN_REQUIRED", await ErrorCodeAsync(await browser.GetAsync($"/api/organizations/{organization}")));
        var answer = await AuthorizeAsync(browser, others);
        Assert.StartsWith(RedirectUri, answer);
        Assert.Contains("error=access_denied", answer);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.GetAsync("/api/users")).StatusCode);
    }

    [Theory]
    [InlineData("open", EntryEligibility.Open)]
    [InlineData("allowed-domain", EntryEligibility.Open)]
    [InlineData("other-domain", EntryEligibility.NotOpen)]
    [InlineData("invite-only", EntryEligibility.NotOpen)]
    [InlineData("internal", EntryEligibility.NotOpen)]
    [InlineData("application-off", EntryEligibility.NotOpen)]
    [InlineData("person-off", EntryEligibility.NotOpen)]
    [InlineData("withdrawn", EntryEligibility.NotOpen)]
    [InlineData("already-in", EntryEligibility.NotOpen)]
    [InlineData("unconfirmed", EntryEligibility.EmailNotConfirmed)]
    [InlineData("24-people", EntryEligibility.Open)]
    [InlineData("25-people", EntryEligibility.Full)]
    public async Task Eligibility_SaysWhoCouldEnterByAccepting(string situation, EntryEligibility expected)
    {
        var app = situation == "internal" ? await CreateInternalAsync() : await RegisterAsync(situation == "invite-only" ? "InviteOnly" : "Open");
        var person = await CreatePersonAsync(On, emailConfirmed: situation != "unconfirmed");
        await (situation switch
        {
            "allowed-domain" => ConfigureAsync(app, settings => settings.AllowedEmailDomains = "acme.example, @Example.com"),
            "other-domain" => ConfigureAsync(app, settings => settings.AllowedEmailDomains = "acme.example"),
            "application-off" => InDatabaseAsync(On, async db =>
            {
                (await db.ApplicationSystems.SingleAsync(item => item.Id == app.Id)).IsActive = false;
                return await db.SaveChangesAsync();
            }),
            "person-off" => InDatabaseAsync(On, async db =>
            {
                (await db.Users.SingleAsync(item => item.Id == person.Id)).IsActive = false;
                return await db.SaveChangesAsync();
            }),
            "withdrawn" => GiveAccessAsync(person, app, active: false),
            "already-in" => GiveAccessAsync(person, app),
            "24-people" => FillAsync(app, 24),
            "25-people" => FillAsync(app, 25),
            _ => Task.CompletedTask
        });
        await using var scope = On.Services.CreateAsyncScope();

        Assert.Equal(expected, await scope.ServiceProvider.GetRequiredService<ExternalApplicationEntry>().CheckAsync(person.Id, app.Id, CancellationToken.None));
    }

    // --- The JSON API --------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task JsonApi_NeverSignsInToAnExternalApplication(bool withAccess)
    {
        var app = await RegisterAsync();
        await ConfigureAsync(app, settings => (settings.AllowMagicLink, settings.AllowGoogleLogin) = (true, true));
        using var api = Browser();

        var person = await PersonAsync();
        await AssertRefusedAsync(await LoginAsync(api, person, app, "/api/auth/login"), "ACCESS_DENIED");
        await AssertRefusedAsync(await api.PostAsJsonAsync("/api/auth/magic-link/verify", await MagicLinkAsync(api, person, app)), "ACCESS_DENIED");

        // Begun in the hosted login and finished in the API.
        var withFactor = await PersonAsync();
        var secret = await EnableTotpAsync(withFactor);
        var pending = await DataAsync(await LoginAsync(api, withFactor, app));
        await AssertRefusedAsync(await api.PostAsJsonAsync("/api/auth/mfa/verify", Verify(pending, secret)), "ACCESS_DENIED", HttpStatusCode.BadRequest);

        var temporary = await PersonAsync();
        var change = await DataAsync(await LoginWithTemporaryPasswordAsync(api, temporary, app));
        await AssertRefusedAsync(await api.PostAsJsonAsync("/api/auth/forced-change-password", NewPassword(change)), "ACCESS_DENIED", HttpStatusCode.BadRequest);

        foreach (var refused in new[] { person, withFactor, temporary })
            await AssertHasNoSessionAsync(refused.Id);

        async Task<OrganizationPerson> PersonAsync()
        {
            var created = await CreatePersonAsync(On);
            if (withAccess)
                await GiveAccessAsync(created, app);
            return created;
        }
    }

    [Fact]
    public async Task JsonApi_NeverRegistersInAnExternalApplication()
    {
        var app = await RegisterAsync();
        var person = await CreatePersonAsync(On);
        using var api = Browser();

        // The same for a new address as for one with an account.
        foreach (var email in new[] { $"new-{Guid.NewGuid():N}@example.com", person.Email })
            await AssertRefusedAsync(await RegisterAsync(api, person with { Email = email }, app, "/api/auth/register"), "REGISTRATION_CLOSED", HttpStatusCode.BadRequest);

        Assert.Equal(1, await InDatabaseAsync(On, db => db.Users.CountAsync(user => user.FullName == person.FullName)));
    }

    /// <summary>The console cannot allow the providers there, so this goes through the database.</summary>
    [Fact]
    public async Task ExternalTokens_NeverSignInNorCreateAccounts()
    {
        var google = new StubGoogle();
        using var host = On.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.Replace(ServiceDescriptor.Scoped<IGoogleAuthService>(_ => google))));
        var app = await RegisterAsync();
        await ConfigureAsync(app, settings => settings.AllowGoogleLogin = true);
        var member = await CreatePersonAsync(On);
        await GiveAccessAsync(member, app);
        await InDatabaseAsync(On, db =>
        {
            db.ExternalIdentityProviders.Add(new ExternalIdentityProvider { Id = Guid.NewGuid(), UserId = member.Id, Provider = DomainConstants.Providers.Google, ProviderUserId = member.Email, Email = member.Email, LinkedAt = DateTime.UtcNow });
            return db.SaveChangesAsync();
        });
        using var api = Browser(host);

        foreach (var email in new[] { member.Email, $"new-{Guid.NewGuid():N}@example.com" })
        {
            google.Email = email;
            await AssertRefusedAsync(await api.PostAsJsonAsync("/api/auth/google", new GoogleLoginRequest { IdToken = "stub", ApplicationCode = app.Code }), "ACCESS_DENIED");
        }

        await AssertHasNoSessionAsync(member.Id);
        Assert.False(await InDatabaseAsync(On, db => db.Users.AnyAsync(user => user.Email == google.Email)));
    }

    [RelationalFact]
    public async Task JsonApi_RefusesPasskeysOfAnExternalApplication()
    {
        var app = await RegisterAsync(host: hosts.SqlServer);
        var person = await CreatePersonAsync(hosts.SqlServer);
        using var passkey = await AddPasskeyAsync(person);
        using var api = Browser(hosts.SqlServer);

        await AssertRefusedAsync(await PasskeyLoginAsync(api, passkey, person, app, "/api/auth/passkeys/login"), "ACCESS_DENIED");
        await GiveAccessAsync(person, app);
        await AssertRefusedAsync(await PasskeyLoginAsync(api, passkey, person, app, "/api/auth/passkeys/login"), "ACCESS_DENIED");

        await AssertHasNoSessionAsync(person.Id, hosts.SqlServer);
    }

    /// <summary>The hosted login never hands out this token, but one from before must not go on giving others.</summary>
    [Fact]
    public async Task JsonApi_DoesNotRefreshASessionOfAnExternalApplication()
    {
        var app = await RegisterAsync();
        var person = await CreatePersonAsync(On);
        var issued = await IssueSessionAsync(On, person, app.Code);
        using var api = Browser();

        await AssertRefusedAsync(await api.PostAsJsonAsync("/api/auth/refresh-token", new { issued.RefreshToken }), "ACCESS_DENIED");
    }

    /// <summary>The issuer is the last word for whatever sign-in is added later.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Issuer_OnlyAnswersTheHostedLogin(bool withAccess)
    {
        var app = await RegisterAsync();
        var person = await CreatePersonAsync(On);
        if (withAccess)
            await GiveAccessAsync(person, app);
        await using var scope = On.Services.CreateAsyncScope();
        var user = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(person.Id.ToString());

        var issued = await scope.ServiceProvider.GetRequiredService<IAuthenticationSessionIssuer>().IssueAsync(user!, app.Id, app.Code, null, null);

        Assert.Equal("ACCESS_DENIED", issued.ErrorCode);
        await AssertHasNoSessionAsync(person.Id);
    }

    // --- What the hosted login asks the API for ------------------------------------------------

    [Fact]
    public async Task EmailLinks_StillWorkFromTheHostedLogin()
    {
        var app = await RegisterAsync();
        await ConfigureAsync(app, settings => settings.AllowMagicLink = true);
        var person = await CreatePersonAsync(On);
        var unconfirmed = await CreatePersonAsync(On, emailConfirmed: false);
        var withdrawn = await CreatePersonAsync(On);
        await GiveAccessAsync(withdrawn, app, active: false);
        using var browser = Browser();

        await DataOrOkAsync(await browser.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest { Email = person.Email, ApplicationCode = app.Code }));
        await DataOrOkAsync(await browser.PostAsJsonAsync("/api/auth/resend-email-confirmation", new ResendEmailConfirmationRequest { Email = unconfirmed.Email, ApplicationCode = app.Code }));
        foreach (var anybody in new[] { person, withdrawn })
            await DataOrOkAsync(await browser.PostAsJsonAsync("/api/auth/magic-link/request", new MagicLinkRequest { Email = anybody.Email, ApplicationCode = app.Code }));

        foreach (var (kind, to) in new[] { ("password-reset", person), ("email-confirmation", unconfirmed), ("magic-link", person) })
            Assert.Contains($"application={app.Code}", (await MailAsync(kind, to)).ActionUrl);
        await using var scope = On.Services.CreateAsyncScope();
        Assert.DoesNotContain(await OutboxMail.ReadAsync(scope.ServiceProvider), mail => mail.ToEmail == withdrawn.Email);

        static async Task DataOrOkAsync(HttpResponseMessage response) => Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    // --- Around them ---------------------------------------------------------------------------

    [Fact]
    public async Task SwitchedOff_ExternalApplicationsKeepWorking()
    {
        var app = await RegisterAsync();
        var member = await CreatePersonAsync(On);
        await GiveAccessAsync(member, app);
        var person = await CreatePersonAsync(On);
        using var browser = Browser(hosts.SwitchedOff);
        using var other = Browser(hosts.SwitchedOff);

        await DataAsync(await LoginAsync(browser, member, app));
        Assert.StartsWith("/login?interaction_id=", await AuthorizeAsync(browser, app));
        Assert.True((await DataAsync(await RegisterAsync(other, person with { Email = $"new-{Guid.NewGuid():N}@example.com" }, app))).GetProperty("confirmationRequired").GetBoolean());
        await DataAsync(await LoginAsync(other, person, app));
        await AssertSignedInWithoutAccessAsync(other, person.Id, app);
    }

    [Theory]
    [InlineData("/ui-api/session")]
    [InlineData("/api/auth")]
    public async Task OtherInternalApplications_KeepTheirBehaviour(string path)
    {
        var app = await CreateInternalAsync();
        var newcomer = new OrganizationPerson(Guid.Empty, "Ana Nueva", $"new-{Guid.NewGuid():N}@example.com", TestSecretGenerator.CreatePassword());
        var person = await CreatePersonAsync(On);
        using var browser = Browser();
        using var other = Browser();

        await DataAsync(await RegisterAsync(browser, newcomer, app, $"{path}/register"));
        Assert.True(await InDatabaseAsync(On, db => db.UserApplicationAccesses.AnyAsync(item => item.User.Email == newcomer.Email && item.ApplicationSystemId == app.Id && item.IsActive)));
        await AssertRefusedAsync(await LoginAsync(other, person, app, $"{path}/login"), "ACCESS_DENIED");
        await DataAsync(await LoginAsync(other, newcomer, app, $"{path}/login"));
    }

    /// <summary>
    /// Nobody can give one a provider of its own, whose word about an email address would open other
    /// people's accounts. If one had it, it would open and create none.
    /// </summary>
    [Fact]
    public async Task ItsOwnIdentityProvider_WouldLetNobodyIn()
    {
        var app = await CreateInternalAsync();
        var idp = hosts.IdentityProviders.CreateOidc();
        var provider = await CreateProviderAsync(app, idp);
        var owner = await RegisterAsync();
        await InDatabaseAsync(On, async db =>
        {
            var organization = await db.ApplicationSystems.Where(item => item.Id == owner.Id).Select(item => item.OrganizationId).SingleAsync();
            (await db.ApplicationSystems.SingleAsync(item => item.Id == app.Id)).OrganizationId = organization;
            return await db.SaveChangesAsync();
        });
        var person = await CreatePersonAsync(On);
        var newEmail = $"new-{Guid.NewGuid():N}@example.com";
        using var browser = Browser();

        foreach (var email in new[] { person.Email, newEmail })
        {
            var start = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/federation/start", new { providerId = provider, applicationCode = app.Code }));
            var callback = await browser.GetAsync(new Uri(idp.SignIn(start.GetProperty("redirectUrl").GetString()!, new FakeUpstreamUser(Guid.NewGuid().ToString("N"), email))).PathAndQuery);
            var location = callback.Headers.Location!.OriginalString;
            var handle = QueryHelpers.ParseQuery(location[location.IndexOf('?')..])["federation_result"].ToString();
            await AssertRefusedAsync(await browser.PostAsJsonAsync("/ui-api/session/federation/complete", new { handle }), "ACCESS_DENIED");
        }

        await AssertHasNothingAsync(person.Id, app);
        Assert.False(await InDatabaseAsync(On, db => db.ExternalIdentityProviders.AnyAsync(item => item.UserId == person.Id)));
        Assert.False(await InDatabaseAsync(On, db => db.Users.AnyAsync(user => user.Email == newEmail)));
    }

    // --- Steps ---------------------------------------------------------------------------------

    private HttpClient Browser(WebApplicationFactory<Program>? host = null) => (host ?? On).CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri(HttpsAuthCenterFactory.Authority), AllowAutoRedirect = false, HandleCookies = true
    });

    private static Task<HttpResponseMessage> LoginAsync(HttpClient browser, OrganizationPerson person, App app, string path = "/ui-api/session/login") =>
        browser.PostAsJsonAsync(path, new LoginRequest { Email = person.Email, Password = person.Password, ApplicationCode = app.Code });

    private static Task<HttpResponseMessage> RegisterAsync(HttpClient browser, OrganizationPerson person, App app, string path = "/ui-api/session/register") =>
        browser.PostAsJsonAsync(path, new RegisterRequest { FullName = person.FullName, Email = person.Email, Password = person.Password, ApplicationCode = app.Code });

    private async Task<HttpResponseMessage> SignInAsync(HttpClient browser, OrganizationPerson person, App app, string method)
    {
        switch (method)
        {
            case "second-factor":
                var secret = await EnableTotpAsync(person);
                return await browser.PostAsJsonAsync("/ui-api/session/mfa", Verify(await DataAsync(await LoginAsync(browser, person, app)), secret));
            case "new-second-factor":
                await ConfigureAsync(app, settings => settings.RequireMfa = true);
                var token = (await DataAsync(await LoginAsync(browser, person, app))).GetProperty("enrollmentToken").GetString()!;
                var setup = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/mfa/enrollment/start", new TotpEnrollmentRequest { EnrollmentToken = token }));
                return await browser.PostAsJsonAsync("/ui-api/session/mfa/enrollment/complete", new TotpEnrollmentRequest { EnrollmentToken = token, TotpCode = TestTotp.Code(setup.GetProperty("secretBase32").GetString()!) });
            case "temporary-password":
                return await browser.PostAsJsonAsync("/ui-api/session/forced-change", NewPassword(await DataAsync(await LoginWithTemporaryPasswordAsync(browser, person, app))));
            default:
                await ConfigureAsync(app, settings => settings.AllowMagicLink = true);
                return await browser.PostAsJsonAsync("/ui-api/session/magic-link", new { (await MagicLinkAsync(browser, person, app)).Token });
        }
    }

    private static VerifyMfaRequest Verify(JsonElement pending, string secret) =>
        new() { MfaPendingToken = pending.GetProperty("mfaPendingToken").GetString()!, TotpCode = TestTotp.Code(secret) };

    private static ForcedChangePasswordRequest NewPassword(JsonElement change) =>
        new() { ForcedChangePendingToken = change.GetProperty("passwordChangeToken").GetString()!, NewPassword = TestSecretGenerator.CreatePassword() };

    private async Task<HttpResponseMessage> LoginWithTemporaryPasswordAsync(HttpClient browser, OrganizationPerson person, App app)
    {
        await InDatabaseAsync(app.Host, async db =>
        {
            (await db.Users.SingleAsync(user => user.Id == person.Id)).MustChangePassword = true;
            return await db.SaveChangesAsync();
        });
        return await LoginAsync(browser, person, app);
    }

    private async Task<VerifyMagicLinkRequest> MagicLinkAsync(HttpClient browser, OrganizationPerson person, App app)
    {
        await browser.PostAsJsonAsync("/api/auth/magic-link/request", new MagicLinkRequest { Email = person.Email, ApplicationCode = app.Code });
        return new VerifyMagicLinkRequest { Token = (await MailAsync("magic-link", person)).Secret, ApplicationCode = app.Code };
    }

    private static async Task<HttpResponseMessage> PasskeyLoginAsync(HttpClient browser, TestPasskey passkey, OrganizationPerson person, App app, string path = "/ui-api/session/passkey")
    {
        var options = await DataAsync(await browser.PostAsJsonAsync($"{path}/options", new BeginPasskeyLoginRequest { ApplicationCode = app.Code, Email = person.Email }));
        return await browser.PostAsJsonAsync($"{path}/complete", new CompletePasskeyLoginRequest
        {
            InteractionId = options.GetProperty("interactionId").GetString()!,
            CredentialJson = passkey.Assert(options.GetProperty("publicKey"), person.Id)
        });
    }

    /// <summary>Where the browser is sent when the application asks for its person.</summary>
    private static async Task<string> AuthorizeAsync(HttpClient browser, App app)
    {
        var answer = await browser.GetAsync($"/oauth/authorize?response_type=code&client_id={app.ClientId}&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
            $"&scope=openid&state=state&nonce=nonce&code_challenge={new string('a', 43)}&code_challenge_method=S256");
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        return answer.Headers.Location!.OriginalString;
    }

    // --- Data ----------------------------------------------------------------------------------

    /// <summary>An application that an organization registered, and opened if asked to, from its panel.</summary>
    private async Task<App> RegisterAsync(string entry = "Open", WebApplicationFactory<Program>? host = null)
    {
        host ??= On;
        var administrator = await CreatePersonAsync(host);
        var organization = await CreateOrganizationAsync(host, administrator);
        using var panel = await PanelClientAsync(host, administrator);
        var (application, _) = await RegisterApplicationAsync(panel, organization);
        var id = application.GetProperty("id").GetGuid();
        await DataAsync(await panel.PutAsJsonAsync($"/api/organizations/{organization}/applications/{id}", new { name = $"App {Guid.NewGuid():N}", entry }));
        var code = await InDatabaseAsync(host, db => db.ApplicationSystems.Where(item => item.Id == id).Select(item => item.Code).SingleAsync());
        return new App(id, code, application.GetProperty("clientId").GetString()!, host);
    }

    private async Task<App> CreateInternalAsync()
    {
        using var admin = await AdministratorAsync();
        var code = "SIGN" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var created = await DataAsync(await admin.PostAsJsonAsync("/api/applications", new { Code = code, Name = "Open " + code, RegistrationMode = "Open", AllowPasswordLogin = true }));
        return new App(created.GetProperty("id").GetGuid(), code, "", On);
    }

    /// <summary>Another application of AuthCenter's own, connected as the external ones are.</summary>
    private async Task<App> CreateInternalClientAsync()
    {
        var app = await CreateInternalAsync();
        var clientId = $"client-{Guid.NewGuid():N}";
        await InDatabaseAsync(On, db =>
        {
            db.OAuthClients.Add(new OAuthClient
            {
                Id = Guid.NewGuid(), ApplicationSystemId = app.Id, ClientId = clientId, DisplayName = clientId, ClientType = OAuthClientType.Public,
                GrantTypesJson = """["authorization_code"]""", AllowedScopesJson = """["openid"]""", RedirectUrisJson = $"""["{RedirectUri}"]""",
                LoginUrl = "/login", AccessTokenLifetimeSeconds = 900, RequirePkce = true, AutoConsent = true, IsActive = true, CreatedAt = DateTime.UtcNow
            });
            return db.SaveChangesAsync();
        });
        return app with { ClientId = clientId };
    }

    private async Task<App> PanelAsync() => new(
        await InDatabaseAsync(On, db => db.ApplicationSystems.Where(item => item.Code == DomainConstants.SystemCodes.Organizations).Select(item => item.Id).SingleAsync()),
        DomainConstants.SystemCodes.Organizations, "", On);

    private async Task<Guid> CreateProviderAsync(App app, FakeOidcProvider idp)
    {
        using var admin = await AdministratorAsync();
        await admin.AddReauthenticationProofAsync(AuthCenterWebApplicationFactory.AdminPassword, "admin.federation.change");
        return (await DataAsync(await admin.PostAsJsonAsync("/api/federation/providers", new UpsertFederationProviderRequest
        {
            ApplicationSystemId = app.Id, Name = $"Idp-{Guid.NewGuid():N}", Protocol = "Oidc", Issuer = idp.Issuer, ClientId = idp.ClientId, ClientSecret = idp.ClientSecret,
            JitProvisioningEnabled = true, AccountLinkingMode = "VerifiedEmail", RequireVerifiedEmail = true
        }))).GetProperty("id").GetGuid();
    }

    private async Task<HttpClient> AdministratorAsync()
    {
        var client = Browser();
        var login = await DataAsync(await client.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Email = AuthCenterWebApplicationFactory.AdminEmail, Password = AuthCenterWebApplicationFactory.AdminPassword, ApplicationCode = DomainConstants.SystemCodes.AuthCenter
        }));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("accessToken").GetString());
        return client;
    }

    private static async Task ConfigureAsync(App app, Action<ApplicationRegistrationSettings> change)
    {
        await InDatabaseAsync(app.Host, async db =>
        {
            change(await db.ApplicationRegistrationSettings.SingleAsync(item => item.ApplicationSystemId == app.Id));
            return await db.SaveChangesAsync();
        });
        app.Host.Services.GetRequiredService<IMemoryCache>().Remove($"app_settings:{app.Code}");
    }

    private static Task GiveAccessAsync(OrganizationPerson person, App app, bool active = true) => InDatabaseAsync(app.Host, db =>
    {
        db.UserApplicationAccesses.Add(new UserApplicationAccess
        {
            Id = Guid.NewGuid(), UserId = person.Id, ApplicationSystemId = app.Id, IsActive = active, CreatedAt = DateTime.UtcNow, RevokedAt = active ? null : DateTime.UtcNow
        });
        return db.SaveChangesAsync();
    });

    /// <summary>So many people inside, and one who left and takes no place.</summary>
    private static Task FillAsync(App app, int people) => InDatabaseAsync(app.Host, db =>
    {
        foreach (var number in Enumerable.Range(0, people + 1))
            db.UserApplicationAccesses.Add(new UserApplicationAccess { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), ApplicationSystemId = app.Id, IsActive = number < people, CreatedAt = DateTime.UtcNow });
        return db.SaveChangesAsync();
    });

    /// <summary>A role of the application with one permission.</summary>
    private static Task<Guid> AddRoleAsync(App app) => InDatabaseAsync(app.Host, async db =>
    {
        var name = $"role-{Guid.NewGuid():N}";
        var role = new ApplicationRole { Id = Guid.NewGuid(), Name = name, NormalizedName = name.ToUpperInvariant(), DisplayName = "Seller", ApplicationSystemId = app.Id, CreatedAt = DateTime.UtcNow };
        var permission = new Permission { Id = Guid.NewGuid(), Code = "SELL", Name = "Sell", ApplicationSystemId = app.Id, CreatedAt = DateTime.UtcNow };
        db.AddRange(role, permission, new RolePermission { RoleId = role.Id, PermissionId = permission.Id });
        await db.SaveChangesAsync();
        return role.Id;
    });

    private async Task<string> EnableTotpAsync(OrganizationPerson person)
    {
        await using var scope = On.Services.CreateAsyncScope();
        var mfa = scope.ServiceProvider.GetRequiredService<IMfaService>();
        var secret = (await mfa.SetupTotpAsync(person.Id)).Data!.SecretBase32;
        Assert.True((await mfa.EnableTotpAsync(person.Id, new EnableMfaRequest { TotpCode = TestTotp.Code(secret) })).IsSuccess);
        return secret;
    }

    private async Task<TestPasskey> AddPasskeyAsync(OrganizationPerson person)
    {
        var passkey = new TestPasskey();
        await using var scope = hosts.SqlServer.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.True((await users.AddOrUpdatePasskeyAsync((await users.FindByIdAsync(person.Id.ToString()))!, passkey.ToStoredCredential())).Succeeded);
        return passkey;
    }

    private async Task<OutboxMail> MailAsync(string kind, OrganizationPerson person)
    {
        await using var scope = On.Services.CreateAsyncScope();
        return (await OutboxMail.ReadAsync(scope.ServiceProvider)).Last(mail => mail.Kind == kind && mail.ToEmail == person.Email);
    }

    private sealed class StubGoogle : IGoogleAuthService
    {
        public string Email { get; set; } = "";
        public Task<GoogleTokenPayload?> ValidateIdTokenAsync(string idToken, CancellationToken ct = default) =>
            Task.FromResult<GoogleTokenPayload?>(new() { Subject = Email, Email = Email, EmailVerified = true, Name = "Google" });
    }

    // --- Expectations --------------------------------------------------------------------------

    /// <summary>A session that says who the person is, and nothing in the application that its organization could see.</summary>
    private static async Task AssertSignedInWithoutAccessAsync(HttpClient browser, Guid userId, App app)
    {
        var user = (await DataAsync(await browser.GetAsync("/ui-api/session"))).GetProperty("user");
        Assert.Equal(userId, user.GetProperty("id").GetGuid());
        Assert.Empty(user.GetProperty("roles").EnumerateArray());
        Assert.Empty(user.GetProperty("permissions").EnumerateArray());
        await AssertHasNothingAsync(userId, app);
    }

    private static async Task AssertHasNothingAsync(Guid userId, App app)
    {
        Assert.False(await InDatabaseAsync(app.Host, db => db.UserApplicationAccesses.AnyAsync(item => item.UserId == userId && item.ApplicationSystemId == app.Id)));
        Assert.False(await InDatabaseAsync(app.Host, db => db.UserRoles.AnyAsync(item => item.UserId == userId)));
        Assert.False(await InDatabaseAsync(app.Host, db => db.AuditLogs.AnyAsync(item => item.UserId == userId && item.Action.StartsWith("APPLICATION_JOIN"))));
    }

    private Task AssertHasNoSessionAsync(Guid userId) => AssertHasNoSessionAsync(userId, On);

    private static async Task AssertHasNoSessionAsync(Guid userId, WebApplicationFactory<Program> host) =>
        Assert.False(await InDatabaseAsync(host, db => db.RefreshTokens.AnyAsync(item => item.UserId == userId)));

    private static async Task AssertRefusedAsync(HttpResponseMessage response, string code, HttpStatusCode status = HttpStatusCode.Unauthorized)
    {
        Assert.Equal((status, code), (response.StatusCode, await ErrorCodeAsync(response)));
        Assert.DoesNotContain("Token", await response.Content.ReadAsStringAsync());
    }

    private static string WithoutTrace(string body) => body[..body.IndexOf("\"traceId\"", StringComparison.Ordinal)];
}

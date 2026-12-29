using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;
using Serilog.Events;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// From the link of an invitation to being in: nothing is given until whoever has the address accepts.
/// How an organization invites is <see cref="OrganizationInvitationTests"/>.
/// </summary>
public sealed class InvitationAcceptanceTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string Panel = DomainConstants.SystemCodes.Organizations;
    private const string NotAvailable = "INVITATION_NOT_AVAILABLE";
    private const string LimitReached = "APPLICATION_TEST_LIMIT_REACHED";
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);
    private static readonly string[] AllScopes = ["email", "offline_access", "openid", "profile"];

    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

    /// <summary>An organization with an application where people only enter invited, and its panel.</summary>
    private sealed record Company(ExternalApp App, Guid Organization, OrganizationPerson Administrator, HttpClient Client) : IDisposable
    {
        public WebApplicationFactory<Program> Host => App.Host;
        public string Team => $"/api/organizations/{Organization}/invitations";
        public string People => $"/api/organizations/{Organization}/applications/{App.Id}/invitations";
        public void Dispose() => Client.Dispose();
    }

    private sealed record Invitation(Guid Id, string Email, string Token);

    // --- Somebody new --------------------------------------------------------------------------

    [Fact] public Task NewPerson_CreatesTheAccount_AndEnters() => CheckNewPersonAsync(On);
    [RelationalFact] public Task NewPerson_CreatesTheAccount_AndEnters_OnSqlServer() => CheckNewPersonAsync(hosts.SqlServer);

    private static async Task CheckNewPersonAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host);
        var (role, byDefault) = (await RoleAsync(company), await RoleAsync(company));
        await ConfigureAsync(company.App, settings => settings.DefaultRoleId = byDefault);
        var invitation = await InviteAsync(company, NewEmail(), role);
        var person = Newcomer(invitation.Email);
        using var browser = BrowserOf(host);

        var offer = await OfferAsync(browser, invitation);
        var (organization, application) = await NamesAsync(company);
        Assert.Equal((organization, application, company.App.Code, invitation.Email), (Text(offer, "organizationName"), Text(offer, "applicationName"), Text(offer, "applicationCode"), Text(offer, "email")));
        Assert.Equal(("None", true, true, false), (Text(offer, "account"), Is(offer, "asksPassword"), Is(offer, "inTesting"), Is(offer, "isAccepted")));
        Assert.Equal(JsonValueKind.Null, offer.GetProperty("memberRole").ValueKind);
        Assert.Equal(AllScopes, offer.GetProperty("scopes").EnumerateArray().Select(scope => scope.GetString()).Order());

        var session = await DataAsync(await RegisterAsync(browser, invitation, person));

        Assert.Equal((person.FullName, invitation.Email), (Text(session.GetProperty("user"), "fullName"), Text(session.GetProperty("user"), "email")));
        var user = await UserAsync(host, invitation.Email);
        Assert.Equal((true, true, true, false), (user.EmailConfirmed, user.HasLocalPassword, user.IsActive, user.IsExternalUser));
        // They have an account and a session, and the organization has nobody yet.
        await AssertNotInAsync(company, user.Id);
        Assert.Null((await StoredAsync(company, invitation)).AcceptedAt);
        Assert.Equal("Ready", Text(await OfferAsync(UsingCsrf(browser, session), invitation), "account"));

        var accepted = await DataAsync(await AcceptAsync(browser, invitation));

        Assert.Equal(("https://app.example.test", JsonValueKind.Null), (Text(accepted, "applicationUrl"), accepted.GetProperty("organizationId").ValueKind));
        var access = await AssertInAsync(company, user.Id, role);
        Assert.Equal(AllScopes, await ConsentedAsync(company, user.Id));
        var stored = await StoredAsync(company, invitation);
        Assert.Equal((user.Id, null, null, null), (stored.AcceptedByUserId, stored.Email, stored.NormalizedEmail, stored.EndedAt));
        AssertIsNow(stored.AcceptedAt);
        var joined = Assert.Single(await AuditAsync(company, "APPLICATION_JOINED"));
        Assert.Equal((user.Id, company.App.Code, access.Id.ToString()), (joined.UserId, joined.ApplicationCode, joined.EntityId));
        Assert.Equal(invitation.Id, JsonDocument.Parse(joined.MetadataJson!).RootElement.GetProperty("invitationId").GetGuid());
        Assert.DoesNotContain(invitation.Email, joined.MetadataJson!, StringComparison.OrdinalIgnoreCase);

        // The application does not ask again, not even for all that it may ask for.
        Assert.NotEmpty(Answer(await AuthorizeAsync(browser, company.App, "openid profile email offline_access"))["code"].ToString());
        // And its page sends them on, and nobody else.
        var after = await OfferAsync(browser, invitation);
        Assert.Equal((true, invitation.Email, application), (Is(after, "isAccepted"), Text(after, "email"), Text(after, "applicationName")));
        using var stranger = BrowserOf(host);
        await AssertRefusedAsync(await DescribeAsync(stranger, invitation), HttpStatusCode.NotFound, NotAvailable);
        // The company sees them as accepted.
        Assert.Equal("Accepted", Text(Assert.Single((await DataAsync(await company.Client.GetAsync(company.People))).EnumerateArray()), "state"));
    }

    [Fact]
    public async Task Register_WithAWeakPassword_CreatesNothing()
    {
        using var company = await CompanyAsync(On);
        var unconfirmed = await CreatePersonAsync(On, emailConfirmed: false);
        using var browser = BrowserOf(On);

        foreach (var invitation in new[] { await InviteAsync(company, NewEmail()), await InviteAsync(company, unconfirmed.Email) })
        {
            foreach (var password in new[] { null, "", "short", unconfirmed.Email.ToLowerInvariant() })
                await AssertRefusedAsync(await browser.PostAsJsonAsync("/ui-api/session/invitation/register", new { invitation.Token, fullName = "Ana", password }), HttpStatusCode.BadRequest, "WEAK_PASSWORD");
            await AssertRefusedAsync(await browser.PostAsJsonAsync("/ui-api/session/invitation/register", new { invitation.Token, fullName = " ", password = TestSecretGenerator.CreatePassword() }), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        }

        Assert.False(await InDatabaseAsync(On, db => db.Users.AnyAsync(user => user.FullName == "Ana")));
        var user = await UserAsync(On, unconfirmed.Email);
        Assert.Equal((unconfirmed.FullName, false), (user.FullName, user.EmailConfirmed));
    }

    [Fact]
    public async Task Register_AnAccountThatIsConfirmed_IsToldToSignIn()
    {
        using var company = await CompanyAsync(On);
        var person = await CreatePersonAsync(On);
        var invitation = await InviteAsync(company, person.Email);
        using var browser = BrowserOf(On);

        var offer = await OfferAsync(browser, invitation);
        Assert.Equal(("Ready", false), (Text(offer, "account"), Is(offer, "asksPassword")));
        await AssertRefusedAsync(await RegisterAsync(browser, invitation, person), HttpStatusCode.Conflict, "ACCOUNT_EXISTS");

        using var signedIn = await SignedInAsync(person, company.App);
        await DataAsync(await AcceptAsync(signedIn, invitation));
        await AssertInAsync(company, person.Id);
    }

    [Fact]
    public async Task WithoutPassword_TheAccountHasNone()
    {
        using var company = await CompanyAsync(On);
        await ConfigureAsync(company.App, settings => (settings.AllowPasswordLogin, settings.AllowMagicLink) = (false, true));
        var invitation = await InviteAsync(company, NewEmail());
        var person = Newcomer(invitation.Email);
        using var browser = BrowserOf(On);

        Assert.False(Is(await OfferAsync(browser, invitation), "asksPassword"));
        // Even if one is sent.
        UsingCsrf(browser, await DataAsync(await RegisterAsync(browser, invitation, person)));

        var user = await UserAsync(On, invitation.Email);
        Assert.Equal((false, null, true, false), (user.HasLocalPassword, user.PasswordHash, user.EmailConfirmed, user.IsExternalUser));
        Assert.Equal("otp", (await InDatabaseAsync(On, db => db.RefreshTokens.SingleAsync(token => token.UserId == user.Id))).AuthenticationMethods);
        await DataAsync(await AcceptAsync(browser, invitation));

        // From then on, with a link by email.
        using var later = BrowserOf(On);
        await later.PostAsJsonAsync("/api/auth/magic-link/request", new MagicLinkRequest { Email = person.Email, ApplicationCode = company.App.Code });
        var link = (await MailsAsync(On, person.Email)).Last(mail => mail.Kind == "magic-link").Secret;
        await DataAsync(await later.PostAsJsonAsync("/ui-api/session/magic-link", new { token = link }));
        Assert.NotEmpty(Answer(await AuthorizeAsync(later, company.App))["code"].ToString());
    }

    /// <summary>Registering is no way around the second factor of the application.</summary>
    [Fact]
    public async Task Register_StillNeedsWhatTheApplicationDemands()
    {
        using var company = await CompanyAsync(On);
        await ConfigureAsync(company.App, settings => settings.RequireMfa = true);
        var invitation = await InviteAsync(company, NewEmail());
        using var browser = BrowserOf(On);

        var enrollment = await DataAsync(await RegisterAsync(browser, invitation, Newcomer(invitation.Email)));

        Assert.True(Is(enrollment, "requiresMfaEnrollment"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/ui-api/session")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await AcceptAsync(browser, invitation)).StatusCode);
        UsingCsrf(browser, await EnrollAsync(browser, enrollment));
        await DataAsync(await AcceptAsync(browser, invitation));
        await AssertInAsync(company, (await UserAsync(On, invitation.Email)).Id);
    }

    [RelationalFact]
    public async Task RegisteringTwiceAtOnce_CreatesOneAccount()
    {
        using var company = await CompanyAsync(hosts.SqlServer);
        var unconfirmed = await CreatePersonAsync(company.Host, emailConfirmed: false);
        // Several times, because the second one may find out in three places.
        foreach (var email in Enumerable.Range(0, 6).Select(_ => NewEmail()).Append(unconfirmed.Email))
        {
            var invitation = await InviteAsync(company, email);
            var people = Enumerable.Range(0, 4).Select(_ => Newcomer(invitation.Email)).ToList();
            var browsers = people.Select(_ => BrowserOf(company.Host)).ToList();

            var responses = await Task.WhenAll(people.Zip(browsers, (person, browser) => RegisterAsync(browser, invitation, person)));

            var winner = Assert.Single(people.Zip(responses), item => item.Second.IsSuccessStatusCode).First;
            foreach (var refused in responses.Where(response => !response.IsSuccessStatusCode))
                await AssertRefusedAsync(refused, HttpStatusCode.Conflict, "ACCOUNT_EXISTS");
            // The name and the password of the same one.
            Assert.Equal(winner.FullName, (await UserAsync(company.Host, invitation.Email)).FullName);
            using var again = await SignedInAsync(winner, company.App);
            browsers.ForEach(browser => browser.Dispose());
        }
    }

    // --- An account that nobody confirmed ------------------------------------------------------

    [Fact] public Task UnconfirmedAccount_IsTakenBack() => CheckTakenBackAsync(On, passkey: null);

    [RelationalFact]
    public async Task UnconfirmedAccount_IsTakenBack_WithItsPasskeys_OnSqlServer()
    {
        using var passkey = new TestPasskey();
        await CheckTakenBackAsync(hosts.SqlServer, passkey);
    }

    /// <summary>Somebody created it with the address of another person, set up everything that they could, and waits.</summary>
    private static async Task CheckTakenBackAsync(WebApplicationFactory<Program> host, TestPasskey? passkey)
    {
        using var company = await CompanyAsync(host);
        var stranger = await CreatePersonAsync(host, emailConfirmed: false);
        var app = await InternalAsync(host);
        var strict = await InternalAsync(host);
        await ConfigureAsync(strict, settings => settings.RequireMfa = true);
        foreach (var given in new[] { app, strict })
            await GiveAccessAsync(stranger, given);
        using var strangers = BrowserOf(host);
        using var api = BrowserOf(host);
        // A sign-in left where it would set up a second factor, and another one that finished.
        var halfway = await DataAsync(await strangers.PostAsJsonAsync("/ui-api/session/login", Login(stranger, strict)));
        var enrollmentToken = Text(halfway, "enrollmentToken");
        var secret = await EnableTotpAsync(host, stranger);
        var pending = await DataAsync(await strangers.PostAsJsonAsync("/ui-api/session/login", Login(stranger, app)));
        UsingCsrf(strangers, await DataAsync(await strangers.PostAsJsonAsync("/ui-api/session/mfa", new VerifyMfaRequest { MfaPendingToken = Text(pending, "mfaPendingToken"), TotpCode = TestTotp.Code(secret) })));
        await AnswerAsync(await CompleteAsync(strangers, InteractionId(await AuthorizeAsync(strangers, app))));
        var backupCodes = await InDatabaseAsync(host, db => db.UserMfaCredentials.Where(factor => factor.UserId == stranger.Id).Select(factor => factor.HashedBackupCodes).SingleAsync());
        Assert.NotNull(backupCodes);
        var (reset, change, elsewhere) = await LinksAsync(host, stranger);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
            db.UserTrustedDevices.Add(new UserTrustedDevice { Id = Guid.NewGuid(), UserId = stranger.Id, TokenHash = $"{Guid.NewGuid():N}", CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(30) });
            foreach (var provider in new[] { DomainConstants.Providers.Google, $"Federation:{Guid.NewGuid()}" })
                db.ExternalIdentityProviders.Add(new ExternalIdentityProvider { Id = Guid.NewGuid(), UserId = stranger.Id, Provider = provider, ProviderUserId = $"{Guid.NewGuid():N}", Email = elsewhere, LinkedAt = DateTime.UtcNow });
            var user = await db.Users.SingleAsync(item => item.Id == stranger.Id);
            (user.PictureUrl, user.AccessFailedCount, user.LockoutEnd) = ("https://elsewhere.example/picture.png", 3, DateTimeOffset.UtcNow.AddMinutes(10));
            await db.SaveChangesAsync();
            if (passkey is not null)
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                Assert.True((await users.AddOrUpdatePasskeyAsync(user, passkey.ToStoredCredential())).Succeeded);
            }
        }
        Assert.All(await LeftAsync(host, stranger.Id, passkey is not null), left => Assert.True(left.Count > 0, left.What));

        var invitation = await InviteAsync(company, stranger.Email);
        var owner = Newcomer(stranger.Email);
        using var browser = BrowserOf(host);
        // Looking at it is not taking it back.
        Assert.Equal(("Unconfirmed", true), (Text(await OfferAsync(browser, invitation), "account"), Is(await OfferAsync(browser, invitation), "asksPassword")));
        Assert.Equal(HttpStatusCode.OK, (await strangers.GetAsync("/ui-api/session")).StatusCode);

        UsingCsrf(browser, await DataAsync(await RegisterAsync(browser, invitation, owner)));

        var taken = await UserAsync(host, stranger.Email);
        Assert.Equal((stranger.Id, owner.FullName, true, true, null, 0, null), (taken.Id, taken.FullName, taken.EmailConfirmed, taken.HasLocalPassword, taken.PictureUrl, taken.AccessFailedCount, taken.LockoutEnd));
        Assert.Equal(1, await InDatabaseAsync(host, db => db.AuditLogs.CountAsync(audit => audit.Action == "ACCOUNT_TAKEN_BACK" && audit.UserId == stranger.Id)));
        // Nothing of the stranger's works any more.
        Assert.Equal(HttpStatusCode.Unauthorized, (await strangers.GetAsync("/ui-api/session")).StatusCode);
        Assert.StartsWith("/login?interaction_id=", await AuthorizeAsync(strangers, app));
        await AssertRefusedAsync(await api.PostAsJsonAsync("/ui-api/session/login", Login(stranger, app)), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        await AssertRefusedAsync(await api.PostAsJsonAsync("/ui-api/session/mfa/enrollment/start", new TotpEnrollmentRequest { EnrollmentToken = enrollmentToken }), HttpStatusCode.BadRequest, "INVALID_ENROLLMENT");
        await AssertRefusedAsync(await api.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordRequest { Email = stranger.Email, Token = reset, NewPassword = TestSecretGenerator.CreatePassword() }), HttpStatusCode.BadRequest, "INVALID_TOKEN");
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var changed = await scope.ServiceProvider.GetRequiredService<IAccountManagementService>().ConfirmEmailChangeAsync(new ConfirmEmailChangeRequest { UserId = stranger.Id, NewEmail = elsewhere, Token = change });
            Assert.Equal("EMAIL_CHANGE_FAILED", changed.ErrorCode);
        }
        if (passkey is not null)
        {
            var options = await DataAsync(await api.PostAsJsonAsync("/ui-api/session/passkey/options", new BeginPasskeyLoginRequest { ApplicationCode = app.Code, Email = stranger.Email }));
            Assert.Equal(HttpStatusCode.Unauthorized, (await api.PostAsJsonAsync("/ui-api/session/passkey/complete", new CompletePasskeyLoginRequest
            {
                InteractionId = Text(options, "interactionId"), CredentialJson = passkey.Assert(options.GetProperty("publicKey"), stranger.Id)
            })).StatusCode);
        }
        Assert.All(await LeftAsync(host, stranger.Id, passkey is not null), left => Assert.Equal((left.What, left.What == "sessions" ? 1 : 0), left));

        // The owner enters with the new password and nothing else, also where the address had been given access.
        using var again = await SignedInAsync(owner, app);
        Assert.Equal(HttpStatusCode.OK, (await again.GetAsync("/ui-api/session")).StatusCode);
        await DataAsync(await AcceptAsync(browser, invitation));
        await AssertInAsync(company, stranger.Id);
    }

    private static Task<(string What, int Count)[]> LeftAsync(WebApplicationFactory<Program> host, Guid userId, bool withPasskeys) => InDatabaseAsync(host, async db => new (string, int)[]
    {
        ("sessions", await db.RefreshTokens.CountAsync(item => item.UserId == userId && item.RevokedAt == null)),
        ("codes", await db.OAuthAuthorizationCodes.CountAsync(item => item.UserId == userId && !item.IsUsed)),
        ("second factor", await db.UserMfaCredentials.CountAsync(item => item.UserId == userId)),
        ("devices", await db.UserTrustedDevices.CountAsync(item => item.UserId == userId)),
        ("providers", await db.ExternalIdentityProviders.CountAsync(item => item.UserId == userId)),
        ("consents", await db.OAuthConsentGrants.CountAsync(item => item.UserId == userId)),
        ("passkeys", withPasskeys ? await db.UserPasskeys.CountAsync(item => item.UserId == userId) : 0)
    }.Where(left => withPasskeys || left.Item1 != "passkeys").ToArray());

    /// <summary>What was emailed before: the stranger may have asked for the address to be another one, theirs.</summary>
    private static async Task<(string Reset, string Change, string NewEmail)> LinksAsync(WebApplicationFactory<Program> host, OrganizationPerson person)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await users.FindByIdAsync(person.Id.ToString()))!;
        var email = NewEmail();
        return (await users.GeneratePasswordResetTokenAsync(user), await users.GenerateChangeEmailTokenAsync(user, email), email);
    }

    /// <summary>Whoever had begun to replace a temporary password does not choose the next one.</summary>
    [Fact]
    public async Task UnconfirmedAccount_APendingPasswordChange_EndsToo()
    {
        using var company = await CompanyAsync(On);
        var stranger = await CreatePersonAsync(On, emailConfirmed: false);
        var app = await InternalAsync(On);
        await GiveAccessAsync(stranger, app);
        await InDatabaseAsync(On, async db =>
        {
            (await db.Users.SingleAsync(user => user.Id == stranger.Id)).MustChangePassword = true;
            return await db.SaveChangesAsync();
        });
        using var strangers = BrowserOf(On);
        var change = await DataAsync(await strangers.PostAsJsonAsync("/ui-api/session/login", Login(stranger, app)));
        var invitation = await InviteAsync(company, stranger.Email);
        var owner = Newcomer(stranger.Email);
        using var browser = BrowserOf(On);
        await DataAsync(await RegisterAsync(browser, invitation, owner));

        await AssertRefusedAsync(await strangers.PostAsJsonAsync("/ui-api/session/forced-change",
            new ForcedChangePasswordRequest { ForcedChangePendingToken = Text(change, "passwordChangeToken"), NewPassword = TestSecretGenerator.CreatePassword() }), HttpStatusCode.Unauthorized, "INVALID_FORCED_CHANGE_TOKEN");

        using var again = await SignedInAsync(owner, app);
    }

    // --- The link ------------------------------------------------------------------------------

    /// <summary>Mail scanners open the links before their person does.</summary>
    [Fact]
    public async Task Describe_ChangesNothing()
    {
        using var company = await CompanyAsync(On);
        var unconfirmed = await CreatePersonAsync(On, emailConfirmed: false);
        Invitation[] invitations = [await InviteAsync(company, NewEmail()), await InviteAsync(company, unconfirmed.Email), await InviteToTeamAsync(company, NewEmail())];
        async Task<string> StateAsync() => await InDatabaseAsync(On, async db => JsonSerializer.Serialize(new
        {
            invitations = await db.OrganizationInvitations.AsNoTracking().Where(item => item.OrganizationId == company.Organization).OrderBy(item => item.Id).ToListAsync(),
            users = await db.Users.CountAsync(), audits = await db.AuditLogs.CountAsync(), states = await db.TransientStates.CountAsync(),
            stamp = (await db.Users.SingleAsync(user => user.Id == unconfirmed.Id)).SecurityStamp
        }));
        var before = await StateAsync();
        using var browser = BrowserOf(On);

        for (var time = 0; time < 20; time++)
            await OfferAsync(browser, invitations[time % 3]);

        Assert.Equal(before, await StateAsync());
    }

    [Fact]
    public async Task Accept_NeedsThatConfirmedEmail()
    {
        using var company = await CompanyAsync(On);
        var (invited, other, unconfirmed) = (await CreatePersonAsync(On), await CreatePersonAsync(On), await CreatePersonAsync(On, emailConfirmed: false));
        var app = await InternalAsync(On);
        foreach (var person in new[] { other, unconfirmed })
            await GiveAccessAsync(person, app);

        foreach (var (person, email) in new[] { (other, invited.Email), (other, NewEmail()), (unconfirmed, unconfirmed.Email) })
        {
            foreach (var invitation in new[] { await InviteAsync(company, email), await InviteToTeamAsync(company, email) })
            {
                using var browser = await SignedInAsync(person, app);
                // The page says which address it is for.
                Assert.Equal(email, Text(await OfferAsync(browser, invitation), "email"));
                await AssertRefusedAsync(await AcceptAsync(browser, invitation), HttpStatusCode.Conflict, "INVITATION_FOR_ANOTHER_ACCOUNT");
                Assert.Null((await StoredAsync(company, invitation)).AcceptedAt);
                await AssertNotInAsync(company, person.Id);
            }
        }
    }

    /// <summary>A link that does not work says nothing of what became of it.</summary>
    [Fact]
    public async Task OldLink_AfterResendingOrCanceling_IsNotAvailable()
    {
        using var company = await CompanyAsync(On);
        var (person, somebody) = (await CreatePersonAsync(On), await CreatePersonAsync(On));
        var resent = await InviteAsync(company, person.Email);
        var current = await ResendAsync(company, resent);
        var canceled = await InviteToTeamAsync(company, person.Email);
        Assert.Equal(HttpStatusCode.OK, (await CancelAsync(company, canceled)).StatusCode);
        // Canceled and expired is canceled.
        var both = await InviteAsync(company, NewEmail());
        await CancelAsync(company, both);
        await AgeAsync(company, both, Week);
        var taken = await InviteAsync(company, somebody.Email);
        using (var browser = await SignedInAsync(somebody, company.App))
            await DataAsync(await AcceptAsync(browser, taken));
        await AgeAsync(company, taken, Week);
        using var signedIn = await SignedInAsync(person, company.App);
        using var anonymous = BrowserOf(On);

        var answers = new HashSet<string>();
        foreach (var token in new[] { resent.Token, canceled.Token, both.Token, taken.Token, current.Token[..^1], "", new string('a', 5000) })
        {
            var invitation = new Invitation(Guid.Empty, "", token);
            foreach (var response in new[] { await DescribeAsync(anonymous, invitation), await DescribeAsync(signedIn, invitation), await RegisterAsync(anonymous, invitation, person), await AcceptAsync(signedIn, invitation) })
            {
                await AssertRefusedAsync(response, HttpStatusCode.NotFound, NotAvailable);
                var body = await response.Content.ReadAsStringAsync();
                answers.Add(body[..body.IndexOf("\"traceId\"", StringComparison.Ordinal)]);
            }
        }

        Assert.Single(answers);
        await AssertNotInAsync(company, person.Id);
        await DataAsync(await AcceptAsync(signedIn, current));
    }

    [Fact]
    public async Task Expired_SaysSo()
    {
        using var company = await CompanyAsync(On);
        var person = await CreatePersonAsync(On);
        var (toApplication, toTeam) = (await InviteAsync(company, person.Email), await InviteToTeamAsync(company, person.Email));
        using var browser = await SignedInAsync(person, company.App);

        foreach (var invitation in new[] { toApplication, toTeam })
        {
            await AgeAsync(company, invitation, Week - TimeSpan.FromMinutes(1));
            await OfferAsync(browser, invitation);
            await AgeAsync(company, invitation, TimeSpan.FromMinutes(1));

            foreach (var response in new[] { await DescribeAsync(browser, invitation), await RegisterAsync(browser, invitation, person), await AcceptAsync(browser, invitation) })
                await AssertRefusedAsync(response, HttpStatusCode.Gone, "INVITATION_EXPIRED");
        }
        await AssertNotInAsync(company, person.Id);
        // Nor does it let them in through the application.
        Assert.Contains("error=access_denied", await AuthorizeAsync(browser, company.App));
    }

    [Fact]
    public async Task LastMinute_IsStillTime()
    {
        using var company = await CompanyAsync(On);
        var person = await CreatePersonAsync(On);
        var invitation = await InviteAsync(company, person.Email);
        await AgeAsync(company, invitation, Week - TimeSpan.FromMinutes(1));
        using var browser = await SignedInAsync(person, company.App);

        await DataAsync(await AcceptAsync(browser, invitation));
    }

    [Fact]
    public async Task AcceptTwice_IsTheSame()
    {
        using var company = await CompanyAsync(On);
        var person = await CreatePersonAsync(On);
        var invitation = await InviteAsync(company, person.Email);
        using var browser = await SignedInAsync(person, company.App);

        Assert.Equal(Json(await DataAsync(await AcceptAsync(browser, invitation))), Json(await DataAsync(await AcceptAsync(browser, invitation))));

        Assert.Single(await AuditAsync(company, "APPLICATION_JOINED"));
        // Whoever left does not come back with a link that was used.
        await RevokeConsentAsync(browser);
        await AssertRefusedAsync(await AcceptAsync(browser, invitation), HttpStatusCode.NotFound, NotAvailable);
        await AssertRefusedAsync(await DescribeAsync(browser, invitation), HttpStatusCode.NotFound, NotAvailable);
        await AssertNotInAsync(company, person.Id);
    }

    [RelationalFact]
    public async Task AcceptTwice_AtTheSameTime_IsTheSame()
    {
        using var company = await CompanyAsync(hosts.SqlServer);
        var person = await CreatePersonAsync(company.Host);
        var (toApplication, toTeam) = (await InviteAsync(company, person.Email), await InviteToTeamAsync(company, person.Email));
        using var browser = await SignedInAsync(person, company.App);

        foreach (var (invitation, action) in new[] { (toApplication, "APPLICATION_JOINED"), (toTeam, "ORGANIZATION_MEMBER_JOINED") })
        {
            foreach (var response in await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => AcceptAsync(browser, invitation))))
                await DataAsync(response);
            Assert.Single(await AuditAsync(company, action));
        }
        await AssertInAsync(company, person.Id);
        Assert.Equal(1, await InDatabaseAsync(company.Host, db => db.OrganizationMembers.CountAsync(member => member.UserId == person.Id)));
    }

    /// <summary>What an application of AuthCenter holds of the person is not the person.</summary>
    [Fact]
    public async Task Accept_NeedsTheSessionOfTheBrowser_AndItsProof()
    {
        using var company = await CompanyAsync(On);
        var person = await CreatePersonAsync(On);
        var invitation = await InviteAsync(company, person.Email);
        using var token = await PanelClientAsync(On, person);
        using var anonymous = BrowserOf(On);
        using var browser = await SignedInAsync(person, company.App);
        browser.DefaultRequestHeaders.Remove("X-AuthCenter-CSRF");

        Assert.Equal(HttpStatusCode.Unauthorized, (await AcceptAsync(token, invitation)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await AcceptAsync(anonymous, invitation)).StatusCode);
        await AssertRefusedAsync(await AcceptAsync(browser, invitation), HttpStatusCode.BadRequest, "INVALID_CSRF_TOKEN");

        await AssertNotInAsync(company, person.Id);
    }

    [Fact]
    public async Task InactiveAccount_IsNotAvailable()
    {
        using var company = await CompanyAsync(On);
        using var browser = BrowserOf(On);
        foreach (var confirmed in new[] { true, false })
        {
            var person = await CreatePersonAsync(On, confirmed);
            var invitation = await InviteAsync(company, person.Email);
            await InDatabaseAsync(On, async db =>
            {
                (await db.Users.SingleAsync(user => user.Id == person.Id)).IsActive = false;
                return await db.SaveChangesAsync();
            });

            await AssertRefusedAsync(await DescribeAsync(browser, invitation), HttpStatusCode.NotFound, NotAvailable);
            await AssertRefusedAsync(await RegisterAsync(browser, invitation, person), HttpStatusCode.NotFound, NotAvailable);
            Assert.Equal(confirmed, (await UserAsync(On, person.Email)).EmailConfirmed);
        }
    }

    [Fact]
    public async Task Token_IsNeitherLoggedNorRecorded_AndNothingIsCached()
    {
        var log = new RecordingSink();
        using var host = On.WithWebHostBuilder(builder => builder.UseSetting("Serilog:MinimumLevel:Default", "Verbose").ConfigureTestServices(services => services.AddSingleton<ILogEventSink>(log)));
        using var company = await CompanyAsync(host);
        var invitation = await InviteAsync(company, NewEmail());
        using var browser = BrowserOf(host);

        var described = await DescribeAsync(browser, invitation);
        var registered = await RegisterAsync(browser, invitation, Newcomer(invitation.Email));
        UsingCsrf(browser, await DataAsync(registered));
        var accepted = await AcceptAsync(browser, invitation);
        await DataAsync(accepted);
        var refused = await RegisterAsync(browser, invitation, Newcomer(invitation.Email));

        Assert.All(new[] { described, registered, accepted, refused }, response => Assert.True(response.Headers.CacheControl?.NoStore));
        Assert.Contains(log.Lines, line => line.Contains("/ui-api/session/invitation/register"));
        Assert.DoesNotContain(log.Lines, line => line.Contains(invitation.Token));
        var stored = await InDatabaseAsync(host, async db => Json(await db.AuditLogs.AsNoTracking().ToListAsync()) + Json(await db.TransientStates.AsNoTracking().ToListAsync()));
        Assert.DoesNotContain(invitation.Token, stored);
    }

    private sealed class RecordingSink : ILogEventSink
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public void Emit(LogEvent logEvent) => Lines.Enqueue($"{logEvent.RenderMessage()} {string.Join(' ', logEvent.Properties.Values)} {logEvent.Exception}");
    }

    /// <summary>As registering; but each step on its own, or one person would not get to the end in a minute.</summary>
    [Fact]
    public async Task Steps_AreLimitedPerAddress()
    {
        using var host = On.WithWebHostBuilder(builder => builder.UseSetting("RateLimiting:Enabled", "true"));
        using var browser = BrowserOf(host);
        var nothing = new Invitation(Guid.Empty, "", "nothing");
        foreach (var step in new Func<Task<HttpResponseMessage>>[] { () => DescribeAsync(browser, nothing), () => RegisterAsync(browser, nothing, Newcomer(NewEmail())), () => AcceptAsync(browser, nothing) })
        {
            for (var time = 0; time < 3; time++)
                Assert.NotEqual(HttpStatusCode.TooManyRequests, (await step()).StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await step()).StatusCode);
        }
    }

    [Theory]
    [InlineData("https://app.example.test/signin-authcenter", "https://app.example.test")]
    [InlineData("https://acme.example/tienda/callback", "https://acme.example/tienda")]
    [InlineData("http://localhost:5173/callback", "http://localhost:5173")]
    [InlineData("https://acme.example:8443/auth/return?from=authcenter", "https://acme.example:8443")]
    [InlineData("https://acme.example/", "https://acme.example")]
    public void ApplicationUrl_IsWhereTheApplicationIs(string returnAddress, string expected) =>
        Assert.Equal(expected, ExternalApplications.EntryAddress(new OAuthClient { RedirectUrisJson = Json(new[] { returnAddress, "https://other.example/callback" }) }));

    // --- Who may, once they are invited --------------------------------------------------------

    [Theory]
    [InlineData("Open")]
    [InlineData("InviteOnly")]
    public async Task WithdrawnPerson_ComesBackOnlyInvited(string entry)
    {
        using var company = await CompanyAsync(On, entry);
        var (before, role) = (await RoleAsync(company), await RoleAsync(company));
        var person = await CreatePersonAsync(On);
        await GiveAccessAsync(person, company.App, active: false);
        await InDatabaseAsync(On, async db =>
        {
            var access = await db.UserApplicationAccesses.SingleAsync(item => item.UserId == person.Id && item.ApplicationSystemId == company.App.Id);
            (access.CreatedAt, access.LastEntryAt) = (DateTime.UtcNow.AddDays(-90), DateTime.UtcNow.AddDays(-30));
            db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = person.Id, RoleId = before });
            return await db.SaveChangesAsync();
        });
        using var browser = BrowserOf(On);
        await AssertRefusedAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(person, company.App)), HttpStatusCode.Unauthorized, "ACCESS_DENIED");

        var invitation = await InviteAsync(company, person.Email, role);
        using var signedIn = await SignedInAsync(person, company.App);
        await DataAsync(await AcceptAsync(signedIn, invitation));

        // From today, and with nothing of what they had.
        var back = await AssertInAsync(company, person.Id, role);
        AssertIsNow(back.CreatedAt);
        Assert.Equal((null, null), (back.RevokedAt, back.LastEntryAt));
        Assert.NotEmpty(Answer(await AuthorizeAsync(signedIn, company.App))["code"].ToString());
    }

    /// <summary>Whoever has the account of that address proved the same as with the link.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InviteOnly_WithAPendingInvitation_MayBeAcceptedAtConsent(bool withASessionFromElsewhere)
    {
        using var company = await CompanyAsync(On);
        var role = await RoleAsync(company);
        var person = await CreatePersonAsync(On);
        var elsewhere = await InternalAsync(On);
        await GiveAccessAsync(person, elsewhere);
        using (var early = await SignedInAsync(person, elsewhere))
            Assert.Contains("error=access_denied", await AuthorizeAsync(early, company.App));
        var invitation = await InviteAsync(company, person.Email, role);

        using var browser = await SignedInAsync(person, withASessionFromElsewhere ? elsewhere : company.App);
        var interaction = InteractionId(await AuthorizeAsync(browser, company.App));
        Assert.True(Is((await DetailsAsync(browser, interaction)).GetProperty("external"), "isFirstEntry"));
        // Saying no is not using it up.
        Assert.Equal("access_denied", (await AnswerAsync(await CompleteAsync(browser, interaction, consent: false)))["error"]);
        Assert.Null((await StoredAsync(company, invitation)).AcceptedAt);

        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, company.App)))))["code"].ToString());

        await AssertInAsync(company, person.Id, role);
        var stored = await StoredAsync(company, invitation);
        Assert.Equal((person.Id, null), (stored.AcceptedByUserId, stored.Email));
        Assert.Contains(invitation.Id.ToString(), Assert.Single(await AuditAsync(company, "APPLICATION_JOINED")).MetadataJson);
        Assert.True(Is(await OfferAsync(browser, invitation), "isAccepted"));
    }

    /// <summary>A role that was turned off since is not given; the one of whoever enters is.</summary>
    [Fact]
    public async Task RoleThatIsOff_IsNotGiven()
    {
        using var company = await CompanyAsync(On);
        var (role, byDefault) = (await RoleAsync(company), await RoleAsync(company));
        await ConfigureAsync(company.App, settings => settings.DefaultRoleId = byDefault);
        var (person, other) = (await CreatePersonAsync(On), await CreatePersonAsync(On));
        var (withRole, without) = (await InviteAsync(company, person.Email, role), await InviteAsync(company, other.Email));
        await InDatabaseAsync(On, async db =>
        {
            (await db.Roles.SingleAsync(item => item.Id == role)).IsActive = false;
            return await db.SaveChangesAsync();
        });

        foreach (var (invited, invitation) in new[] { (person, withRole), (other, without) })
        {
            using var browser = await SignedInAsync(invited, company.App);
            await DataAsync(await AcceptAsync(browser, invitation));
            await AssertInAsync(company, invited.Id, byDefault);
        }
    }

    [Fact]
    public async Task WhoIsAlreadyIn_GetsTheRole_AndIsListedOnce()
    {
        using var company = await CompanyAsync(On);
        var (first, second) = (await RoleAsync(company), await RoleAsync(company));
        var person = await CreatePersonAsync(On);
        var original = await InviteAsync(company, person.Email, first);
        using var browser = await SignedInAsync(person, company.App);
        await DataAsync(await AcceptAsync(browser, original));
        var tokens = await ExchangeNextAsync(browser, company.App);
        // Sent to an address that is theirs since.
        var renamed = NewEmail();
        var (again, same) = (await InviteAsync(company, renamed, second), NewEmail());
        await RenameAsync(person, renamed);

        await DataAsync(await AcceptAsync(browser, again));

        await AssertInAsync(company, person.Id, first, second);
        // What the application had did not say it.
        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(company.App, tokens)));
        UsingCsrf(browser, await DataAsync(await browser.GetAsync("/ui-api/session")));
        Assert.Equal(again.Id, Assert.Single((await DataAsync(await company.Client.GetAsync(company.People))).EnumerateArray()).GetProperty("id").GetGuid());
        AssertIsNow((await StoredAsync(company, original)).EndedAt);

        // With nothing new, nothing ends.
        tokens = await ExchangeNextAsync(browser, company.App);
        var repeated = await InviteAsync(company, same, second);
        await RenameAsync(person, same);
        await DataAsync(await AcceptAsync(browser, repeated));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(company.App, tokens)).StatusCode);

        async Task RenameAsync(OrganizationPerson who, string email) => await InDatabaseAsync(On, async db =>
        {
            var user = await db.Users.SingleAsync(item => item.Id == who.Id);
            (user.Email, user.NormalizedEmail) = (email, email.ToUpperInvariant());
            return await db.SaveChangesAsync();
        });
    }

    [Fact]
    public async Task EmailDomains_StillApply()
    {
        using var company = await CompanyAsync(On);
        var person = await CreatePersonAsync(On);
        var invitation = await InviteAsync(company, person.Email);
        using var browser = await SignedInAsync(person, company.App);
        await ConfigureAsync(company.App, settings => settings.AllowedEmailDomains = "acme.example");

        await AssertRefusedAsync(await DescribeAsync(browser, invitation), HttpStatusCode.NotFound, NotAvailable);
        await AssertRefusedAsync(await AcceptAsync(browser, invitation), HttpStatusCode.NotFound, NotAvailable);
        await AssertNotInAsync(company, person.Id);
    }

    [Fact]
    public async Task TestLimit_AppliesToInvitedPeople()
    {
        using var company = await CompanyAsync(On);
        var person = await CreatePersonAsync(On);
        var invitation = await InviteAsync(company, person.Email);
        await FillAsync(company.App, 25);
        using var browser = await SignedInAsync(person, company.App);

        await AssertRefusedAsync(await AcceptAsync(browser, invitation), HttpStatusCode.Conflict, LimitReached);

        await AssertNotInAsync(company, person.Id);
        Assert.Null((await StoredAsync(company, invitation)).AcceptedAt);
        await FreeAPlaceAsync(company.App);
        await DataAsync(await AcceptAsync(browser, invitation));
    }

    [RelationalFact]
    public async Task TestLimit_AtTheSameTime_IsRespected()
    {
        using var company = await CompanyAsync(hosts.SqlServer);
        await FillAsync(company.App, 24);
        var contestants = new List<(HttpClient Browser, Invitation Invitation, string? Interaction, Guid PersonId)>();
        for (var number = 0; number < 8; number++)
        {
            var person = await CreatePersonAsync(company.Host);
            var invitation = await InviteAsync(company, person.Email);
            var browser = await SignedInAsync(person, company.App);
            // Some with the link and the others from the application itself.
            contestants.Add((browser, invitation, number % 2 == 0 ? null : InteractionId(await AuthorizeAsync(browser, company.App)), person.Id));
        }

        var responses = await Task.WhenAll(contestants.Select(item => item.Interaction is null
            ? AcceptAsync(item.Browser, item.Invitation)
            : CompleteAsync(item.Browser, item.Interaction, personId: item.PersonId)));

        Assert.Single(responses, response => response.IsSuccessStatusCode);
        foreach (var refused in responses.Where(response => !response.IsSuccessStatusCode))
            Assert.Equal(LimitReached, await ErrorCodeAsync(refused));
        Assert.Equal(25, await InDatabaseAsync(company.Host, db => ExternalApplications.People(db).CountAsync(access => access.ApplicationSystemId == company.App.Id)));
        Assert.Equal(1, await InDatabaseAsync(company.Host, db => db.OrganizationInvitations.CountAsync(item => item.OrganizationId == company.Organization && item.AcceptedAt != null)));
        contestants.ForEach(item => item.Browser.Dispose());
    }

    [Fact]
    public async Task SuspendedOrganization_AcceptsNobody()
    {
        using var company = await CompanyAsync(On);
        var person = await CreatePersonAsync(On);
        Invitation[] invitations = [await InviteAsync(company, person.Email), await InviteToTeamAsync(company, person.Email)];
        var elsewhere = await InternalAsync(On);
        await GiveAccessAsync(person, elsewhere);
        using var browser = await SignedInAsync(person, elsewhere);
        await ChangeStatusAsync(company.App, OrganizationStatusChange.Suspension);

        foreach (var invitation in invitations)
            foreach (var response in new[] { await DescribeAsync(browser, invitation), await RegisterAsync(browser, invitation, person), await AcceptAsync(browser, invitation) })
                await AssertRefusedAsync(response, HttpStatusCode.NotFound, NotAvailable);
        await AssertNotInAsync(company, person.Id);

        await ChangeStatusAsync(company.App, OrganizationStatusChange.Reactivation);
        foreach (var invitation in invitations)
            await DataAsync(await AcceptAsync(browser, invitation));
        await AssertInAsync(company, person.Id);

        // Nor does it send on whoever is in, while there is nowhere to go.
        await ChangeStatusAsync(company.App, OrganizationStatusChange.Suspension);
        foreach (var invitation in invitations)
            await AssertRefusedAsync(await AcceptAsync(browser, invitation), HttpStatusCode.NotFound, NotAvailable);
    }

    // --- The team ------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Team_JoinsWithItsRole(bool selfService)
    {
        var host = selfService ? On : hosts.SwitchedOff;
        using var company = await CompanyAsync(host);
        var invitation = await InviteToTeamAsync(company, NewEmail(), "Administrator");
        using var browser = BrowserOf(host);
        var offer = await OfferAsync(browser, invitation);
        Assert.Equal((Panel, "Administrator", JsonValueKind.Null, false, 0),
            (Text(offer, "applicationCode"), Text(offer, "memberRole"), offer.GetProperty("applicationName").ValueKind, Is(offer, "inTesting"), offer.GetProperty("scopes").GetArrayLength()));

        // The panel asks them for a second factor, and not whether they join it.
        var enrollment = await DataAsync(await RegisterAsync(browser, invitation, Newcomer(invitation.Email)));
        Assert.True(Is(enrollment, "requiresMfaEnrollment"));
        var id = (await UserAsync(host, invitation.Email)).Id;
        Assert.Equal((false, null), (await HasPanelAsync(host, id), await RoleInTeamAsync(company, id)));
        UsingCsrf(browser, await EnrollAsync(browser, enrollment));
        Assert.Equal((true, null), (await HasPanelAsync(host, id), await RoleInTeamAsync(company, id)));
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"/api/organizations/{company.Organization}")).StatusCode);

        var accepted = await DataAsync(await AcceptAsync(browser, invitation));

        Assert.Equal((company.Organization, JsonValueKind.Null), (accepted.GetProperty("organizationId").GetGuid(), accepted.GetProperty("applicationUrl").ValueKind));
        Assert.Equal("Administrator", Text(await DataAsync(await browser.GetAsync($"/api/organizations/{company.Organization}")), "role"));
        var joined = Assert.Single(await AuditAsync(company, "ORGANIZATION_MEMBER_JOINED"));
        Assert.Equal(id, joined.UserId);
        Assert.Contains(invitation.Id.ToString(), joined.MetadataJson);
        // The team is not the application.
        Assert.False(await InDatabaseAsync(host, db => db.UserApplicationAccesses.AnyAsync(access => access.UserId == id && access.ApplicationSystemId == company.App.Id)));
    }

    /// <summary>Whichever comes first, the membership or the panel, the other one can follow.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Team_AnExistingAccount_EndsWithMembershipAndPanel(bool acceptsFirst)
    {
        var host = hosts.SwitchedOff;
        using var company = await CompanyAsync(host);
        var person = await CreatePersonAsync(host);
        var elsewhere = await InternalAsync(host);
        await GiveAccessAsync(person, elsewhere);
        using var browser = BrowserOf(host);
        await AssertRefusedAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(person, PanelOf(host))), HttpStatusCode.Unauthorized, "ACCESS_DENIED");
        var invitation = await InviteToTeamAsync(company, person.Email);

        if (acceptsFirst)
        {
            using var other = await SignedInAsync(person, elsewhere);
            await DataAsync(await AcceptAsync(other, invitation));
            Assert.Equal((false, OrganizationMemberRole.Reader), (await HasPanelAsync(host, person.Id), await RoleInTeamAsync(company, person.Id)));
        }
        var join = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(person, PanelOf(host))));
        Assert.True(Is(join, "requiresJoin"));
        UsingCsrf(browser, await EnrollAsync(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/join", new { joinToken = Text(join, "joinToken") }))));
        if (!acceptsFirst)
            await DataAsync(await AcceptAsync(browser, invitation));

        Assert.Equal("Reader", Text(await DataAsync(await browser.GetAsync($"/api/organizations/{company.Organization}")), "role"));
    }

    /// <summary>Canceled while they signed in, it opens nothing.</summary>
    [Fact]
    public async Task Team_CanceledDuringTheSignIn_DoesNotOpenThePanel()
    {
        var host = hosts.SwitchedOff;
        using var company = await CompanyAsync(host);
        var invitation = await InviteToTeamAsync(company, NewEmail());
        using var browser = BrowserOf(host);
        var enrollment = await DataAsync(await RegisterAsync(browser, invitation, Newcomer(invitation.Email)));
        await CancelAsync(company, invitation);

        await AssertRefusedAsync(await CompleteEnrollmentAsync(browser, enrollment), HttpStatusCode.BadRequest, "ACCESS_DENIED");

        Assert.False(await HasPanelAsync(host, (await UserAsync(host, invitation.Email)).Id));
    }

    /// <summary>They would be of the team without being able to open its panel.</summary>
    [Fact]
    public async Task Team_WhoseWasWithdrawnFromThePanel_IsNotAvailable()
    {
        using var company = await CompanyAsync(On);
        using var anonymous = BrowserOf(On);
        var (withdrawn, unconfirmed, throughAGroup) = (await CreatePersonAsync(On), await CreatePersonAsync(On, emailConfirmed: false), await CreatePersonAsync(On));
        foreach (var person in new[] { withdrawn, unconfirmed, throughAGroup })
            await SetPanelAccessAsync(On, person, active: false);
        await GivePanelThroughGroupAsync(On, throughAGroup);

        var invitation = await InviteToTeamAsync(company, withdrawn.Email);
        using var browser = await SignedInElsewhereAsync(withdrawn);
        await AssertRefusedAsync(await DescribeAsync(anonymous, invitation), HttpStatusCode.NotFound, NotAvailable);
        await AssertRefusedAsync(await AcceptAsync(browser, invitation), HttpStatusCode.NotFound, NotAvailable);
        await AssertRefusedAsync(await RegisterAsync(anonymous, await InviteToTeamAsync(company, unconfirmed.Email), unconfirmed), HttpStatusCode.NotFound, NotAvailable);
        await AssertNotInAsync(company, withdrawn.Id);
        Assert.False((await UserAsync(On, unconfirmed.Email)).EmailConfirmed);

        using var member = await SignedInElsewhereAsync(throughAGroup);
        await DataAsync(await AcceptAsync(member, await InviteToTeamAsync(company, throughAGroup.Email)));

        async Task<HttpClient> SignedInElsewhereAsync(OrganizationPerson person)
        {
            var app = await InternalAsync(On);
            await GiveAccessAsync(person, app);
            return await SignedInAsync(person, app);
        }
    }

    [Fact]
    public async Task Team_WhoIsAlreadyInIt_LosesNothing()
    {
        using var company = await CompanyAsync(On);
        foreach (var (now, invited, then) in new[] { ("Administrator", "Reader", OrganizationMemberRole.Administrator), ("Reader", "Administrator", OrganizationMemberRole.Administrator) })
        {
            var person = await CreatePersonAsync(On);
            var invitation = await InviteToTeamAsync(company, person.Email, invited);
            await InDatabaseAsync(On, db =>
            {
                db.OrganizationMembers.Add(new OrganizationMember { Id = Guid.NewGuid(), OrganizationId = company.Organization, UserId = person.Id, Role = Enum.Parse<OrganizationMemberRole>(now), CreatedAt = DateTime.UtcNow });
                return db.SaveChangesAsync();
            });
            using var browser = await SignedInAsync(person, await OpenApplicationAsync());

            await DataAsync(await AcceptAsync(browser, invitation));

            Assert.Equal(then, await RoleInTeamAsync(company, person.Id));
            Assert.NotNull((await StoredAsync(company, invitation)).AcceptedAt);
        }
        Assert.Empty(await AuditAsync(company, "ORGANIZATION_MEMBER_JOINED"));
        Assert.Single(await AuditAsync(company, "ORGANIZATION_MEMBER_ROLE_CHANGED"));

        async Task<ExternalApp> OpenApplicationAsync() => await RegisterExternalAsync(On);
    }

    [RelationalFact]
    public async Task TeamLimit_AtTheSameTime_IsRespected()
    {
        // Lowered since they were invited.
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.UseSetting("Organizations:MaxMembers", "2"));
        using var company = await CompanyAsync(hosts.SqlServer);
        var app = await RegisterExternalAsync(hosts.SqlServer);
        var people = new[] { await CreatePersonAsync(company.Host), await CreatePersonAsync(company.Host), await CreatePersonAsync(company.Host) };
        var invitations = new List<Invitation>();
        foreach (var person in people)
            invitations.Add(await InviteToTeamAsync(company, person.Email));
        var browsers = await Task.WhenAll(people.Select(person => SignedInAsync(person, app with { Host = host })));

        var responses = await Task.WhenAll(browsers.Zip(invitations, AcceptAsync));

        Assert.Single(responses, response => response.IsSuccessStatusCode);
        foreach (var refused in responses.Where(response => !response.IsSuccessStatusCode))
            await AssertRefusedAsync(refused, HttpStatusCode.Conflict, "MEMBER_LIMIT_REACHED");
        Assert.Equal(2, await InDatabaseAsync(host, db => db.OrganizationMembers.CountAsync(member => member.OrganizationId == company.Organization)));
        foreach (var browser in browsers)
            browser.Dispose();
    }

    // --- At the same time ----------------------------------------------------------------------

    /// <summary>Does something else first, the next time that an invitation is about to be accepted or ended.</summary>
    private sealed class BeforeTheInvitationChanges : DbCommandInterceptor
    {
        public Func<Task>? Next { get; set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Next is { } next && command.CommandText.StartsWith("UPDATE", StringComparison.Ordinal) && command.CommandText.Contains("[OrganizationInvitations]", StringComparison.Ordinal))
            {
                Next = null;
                await next();
            }
            return result;
        }
    }

    /// <summary>Both had seen it pending: the one that writes later finds out.</summary>
    [RelationalFact]
    public async Task WhoeverComesSecond_IsToldSo()
    {
        var before = new BeforeTheInvitationChanges();
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(before))));
        using var company = await CompanyAsync(host);
        var app = await RegisterExternalAsync(host);
        foreach (var resends in new[] { false, true })
        {
            Task<HttpResponseMessage> EndAsync(Invitation invitation) => resends ? company.Client.PostAsync($"{company.Team}/{invitation.Id}/resend", null) : CancelAsync(company, invitation);

            // They accept while it is about to end.
            var first = await CreatePersonAsync(host);
            var accepted = await InviteAsync(company, first.Email);
            using var browser = await SignedInAsync(first, app);
            before.Next = async () => await DataAsync(await AcceptAsync(browser, accepted));
            await AssertRefusedAsync(await EndAsync(accepted), HttpStatusCode.Conflict, "ALREADY_IN_APPLICATION");
            await AssertInAsync(company, first.Id);
            Assert.Null((await StoredAsync(company, accepted)).EndedAt);
            Assert.Empty((await MailsAsync(host, first.Email)).Skip(1));

            // It ends while they are about to accept it, with the link and at consent.
            foreach (var atConsent in new[] { false, true })
            {
                var second = await CreatePersonAsync(host);
                var ended = await InviteAsync(company, second.Email);
                using var other = await SignedInAsync(second, app);
                var interaction = atConsent ? InteractionId(await AuthorizeAsync(other, company.App)) : null;
                before.Next = async () => Assert.True((await EndAsync(ended)).IsSuccessStatusCode);
                var answer = interaction is null ? await AcceptAsync(other, ended) : await CompleteAsync(other, interaction, personId: second.Id);

                Assert.Null((await StoredAsync(company, ended)).AcceptedAt);
                if (interaction is not null && resends)
                {
                    // At the application any pending one counts, also the one that took its place.
                    Assert.NotEmpty((await AnswerAsync(answer))["code"].ToString());
                    await AssertInAsync(company, second.Id);
                    continue;
                }
                if (interaction is null)
                    await AssertRefusedAsync(answer, HttpStatusCode.NotFound, NotAvailable);
                else
                    Assert.Equal("access_denied", (await AnswerAsync(answer))["error"]);
                await AssertNotInAsync(company, second.Id);
            }
        }
    }

    /// <summary>One of the two comes first, whichever it is, and nothing is left halfway.</summary>
    [RelationalFact]
    public async Task Accepting_WhileItIsCanceledOrSentAgain_HasOneOutcome()
    {
        using var company = await CompanyAsync(hosts.SqlServer);
        var app = await RegisterExternalAsync(hosts.SqlServer);
        for (var round = 0; round < 24; round++)
        {
            var (toTeam, resends, atConsent) = (round % 3 == 2, round % 2 == 0, round % 3 == 1);
            var person = await CreatePersonAsync(company.Host);
            var invitation = toTeam ? await InviteToTeamAsync(company, person.Email) : await InviteAsync(company, person.Email);
            using var browser = await SignedInAsync(person, app);
            var interaction = atConsent ? InteractionId(await AuthorizeAsync(browser, company.App)) : null;

            var accepting = interaction is null ? AcceptAsync(browser, invitation) : CompleteAsync(browser, interaction, personId: person.Id);
            var ending = resends ? company.Client.PostAsync($"{company.Team}/{invitation.Id}/resend", null) : CancelAsync(company, invitation);
            var (accepted, ended) = (await accepting, await ending);

            var stored = await InDatabaseAsync(company.Host, db => db.OrganizationInvitations.AsNoTracking()
                .Where(item => item.OrganizationId == company.Organization && (item.Id == invitation.Id || item.NormalizedEmail == person.Email.ToUpper())).ToListAsync());
            var original = stored.Single(item => item.Id == invitation.Id);
            var isIn = toTeam ? await RoleInTeamAsync(company, person.Id) is not null
                : await InDatabaseAsync(company.Host, db => db.UserApplicationAccesses.AnyAsync(access => access.UserId == person.Id && access.ApplicationSystemId == company.App.Id));
            // Never both, whatever each was told.
            Assert.False(original.AcceptedAt is not null && original.EndedAt is not null, $"Round {round}");
            if (ended.IsSuccessStatusCode)
            {
                Assert.NotNull(original.EndedAt);
                // At consent, one that was sent again also lets them in: it is the new one that they accept.
                var tookTheNewOne = atConsent && resends && await InDatabaseAsync(company.Host, db => db.OrganizationInvitations.AnyAsync(item => item.AcceptedByUserId == person.Id));
                Assert.Equal(tookTheNewOne, isIn);
                if (interaction is null)
                    await AssertRefusedAsync(accepted, HttpStatusCode.NotFound, NotAvailable);
            }
            else
            {
                await AssertRefusedAsync(ended, HttpStatusCode.Conflict, toTeam ? "ALREADY_A_MEMBER" : "ALREADY_IN_APPLICATION");
                await DataAsync(accepted);
                Assert.True(isIn);
                Assert.Equal(person.Id, original.AcceptedByUserId);
                Assert.Single(stored);
            }
        }
    }

    [RelationalFact]
    public async Task Accepting_WhileTheOrganizationIsSuspended_LeavesNothingHalfway()
    {
        for (var round = 0; round < 8; round++)
        {
            using var company = await CompanyAsync(hosts.SqlServer);
            var app = await RegisterExternalAsync(hosts.SqlServer);
            var person = await CreatePersonAsync(company.Host);
            var toTeam = round % 2 == 1;
            var invitation = toTeam ? await InviteToTeamAsync(company, person.Email) : await InviteAsync(company, person.Email);
            using var browser = await SignedInAsync(person, app);

            var accepting = AcceptAsync(browser, invitation);
            await ChangeStatusAsync(company.App, OrganizationStatusChange.Suspension);
            var accepted = await accepting;

            var stored = await StoredAsync(company, invitation);
            var isIn = toTeam ? await RoleInTeamAsync(company, person.Id) is not null
                : await InDatabaseAsync(company.Host, db => db.UserApplicationAccesses.AnyAsync(access => access.UserId == person.Id && access.ApplicationSystemId == company.App.Id));
            Assert.Equal((accepted.IsSuccessStatusCode, accepted.IsSuccessStatusCode), (isIn, stored.AcceptedAt is not null));
            if (!accepted.IsSuccessStatusCode)
                await AssertRefusedAsync(accepted, HttpStatusCode.NotFound, NotAvailable);
            // In or not, the application is off for them.
            await AssertRefusedAsync(await AcceptAsync(browser, invitation), HttpStatusCode.NotFound, NotAvailable);
            Assert.False(await InDatabaseAsync(company.Host, db => db.RefreshTokens.AnyAsync(token => token.UserId == person.Id && token.OAuthClientId == company.App.ClientId && token.RevokedAt == null)));
        }
    }

    /// <summary>It was made and only its answer was lost: it is tried again, and finds itself made.</summary>
    [RelationalFact]
    public async Task CommitThatGetsNoAnswer_IsMadeOnce()
    {
        var lost = new LostCommit();
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(lost))));
        using var company = await CompanyAsync(host);
        var unconfirmed = await CreatePersonAsync(host, emailConfirmed: false);
        foreach (var email in new[] { NewEmail(), unconfirmed.Email })
        {
            var invitation = await InviteAsync(company, email);
            using var browser = BrowserOf(host);
            UsingCsrf(browser, await LoseAsync(db => db.ChangeTracker.Entries<AuditLog>().Any(entry => entry.Entity.EntityName == nameof(ApplicationUser)), () => RegisterAsync(browser, invitation, Newcomer(email))));
            await LoseAsync(db => db.ChangeTracker.Entries<UserApplicationAccess>().Any(), () => AcceptAsync(browser, invitation));
            await LoseAsync(db => db.ChangeTracker.Entries<OrganizationMember>().Any(), async () => await AcceptAsync(browser, await InviteToTeamAsync(company, email)));
        }

        Assert.Equal((2, 2), ((await AuditAsync(company, "APPLICATION_JOINED")).Count, (await AuditAsync(company, "ORGANIZATION_MEMBER_JOINED")).Count));

        async Task<JsonElement> LoseAsync(Func<DbContext, bool> next, Func<Task<HttpResponseMessage>> change)
        {
            lost.Next = next;
            var data = await DataAsync(await change());
            Assert.Null(lost.Next);
            return data;
        }
    }

    // --- Requests ------------------------------------------------------------------------------

    private static Task<HttpResponseMessage> DescribeAsync(HttpClient browser, Invitation invitation) => browser.PostAsJsonAsync("/ui-api/session/invitation/describe", new { invitation.Token });
    private static async Task<JsonElement> OfferAsync(HttpClient browser, Invitation invitation) => await DataAsync(await DescribeAsync(browser, invitation));
    private static Task<HttpResponseMessage> RegisterAsync(HttpClient browser, Invitation invitation, OrganizationPerson person) =>
        browser.PostAsJsonAsync("/ui-api/session/invitation/register", new { invitation.Token, person.FullName, person.Password });
    private static Task<HttpResponseMessage> AcceptAsync(HttpClient browser, Invitation invitation) => browser.PostAsJsonAsync("/ui-api/session/invitation/accept", new { invitation.Token });

    private static HttpClient UsingCsrf(HttpClient browser, JsonElement session)
    {
        UseCsrf(browser, session);
        return browser;
    }

    private static async Task<HttpResponseMessage> CompleteEnrollmentAsync(HttpClient browser, JsonElement enrollment)
    {
        var token = Text(enrollment, "enrollmentToken");
        var setup = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/mfa/enrollment/start", new TotpEnrollmentRequest { EnrollmentToken = token }));
        return await browser.PostAsJsonAsync("/ui-api/session/mfa/enrollment/complete", new TotpEnrollmentRequest { EnrollmentToken = token, TotpCode = TestTotp.Code(Text(setup, "secretBase32")) });
    }

    private static async Task<JsonElement> EnrollAsync(HttpClient browser, JsonElement enrollment) => await DataAsync(await CompleteEnrollmentAsync(browser, enrollment));

    private static LoginRequest Login(OrganizationPerson person, ExternalApp app) => new() { Email = person.Email, Password = person.Password, ApplicationCode = app.Code };
    private static ExternalApp PanelOf(WebApplicationFactory<Program> host) => new(Guid.Empty, Panel, "", null, host);

    private static async Task RevokeConsentAsync(HttpClient browser)
    {
        var consent = Assert.Single((await DataAsync(await browser.GetAsync("/oauth/consents"))).EnumerateArray());
        Assert.True((await browser.DeleteAsync($"/oauth/consents/{consent.GetProperty("id").GetGuid()}")).IsSuccessStatusCode);
    }

    private static async Task<Invitation> InviteAsync(Company company, string email, Guid? roleId = null) =>
        await SentAsync(company, await company.Client.PostAsJsonAsync(company.People, new { email, roleId }));

    private static async Task<Invitation> InviteToTeamAsync(Company company, string email, string role = "Reader")
    {
        await company.Client.AddReauthenticationProofAsync(company.Administrator.Password, "organization.member.change");
        return await SentAsync(company, await company.Client.PostAsJsonAsync(company.Team, new { email, role }));
    }

    private static async Task<Invitation> ResendAsync(Company company, Invitation invitation) => await SentAsync(company, await company.Client.PostAsync($"{company.Team}/{invitation.Id}/resend", null));
    private static Task<HttpResponseMessage> CancelAsync(Company company, Invitation invitation) => company.Client.DeleteAsync($"{company.Team}/{invitation.Id}");

    /// <summary>With the token of its link, which is only in the email.</summary>
    private static async Task<Invitation> SentAsync(Company company, HttpResponseMessage response)
    {
        var sent = await DataAsync(response);
        var email = Text(sent, "email");
        var link = (await MailsAsync(company.Host, email)).Last(mail => mail.ActionUrl?.Contains("/invitacion?token=") == true).ActionUrl!;
        return new Invitation(sent.GetProperty("id").GetGuid(), email, link[(link.IndexOf('=') + 1)..]);
    }

    // --- Expectations --------------------------------------------------------------------------

    private static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string code) =>
        Assert.Equal((status, code), (response.StatusCode, await ErrorCodeAsync(response)));

    private static async Task<UserApplicationAccess> AssertInAsync(Company company, Guid userId, params Guid[] roles)
    {
        var access = await InDatabaseAsync(company.Host, db => db.UserApplicationAccesses.AsNoTracking().SingleAsync(item => item.UserId == userId && item.ApplicationSystemId == company.App.Id));
        Assert.True(access.IsActive);
        var held = await InDatabaseAsync(company.Host, db => db.UserRoles
            .Where(item => item.UserId == userId && db.Roles.Any(role => role.Id == item.RoleId && role.ApplicationSystemId == company.App.Id)).Select(item => item.RoleId).ToListAsync());
        Assert.Equal(roles.Order(), held.Order());
        return access;
    }

    /// <summary>Neither in the application nor in the team, and the organization knows nothing of them.</summary>
    private static async Task AssertNotInAsync(Company company, Guid userId) => await InDatabaseAsync(company.Host, async db =>
    {
        Assert.False(await db.UserApplicationAccesses.AnyAsync(access => access.UserId == userId && access.ApplicationSystemId == company.App.Id && access.IsActive));
        Assert.False(await db.OrganizationMembers.AnyAsync(member => member.UserId == userId && member.OrganizationId == company.Organization));
        Assert.False(await db.OAuthConsentGrants.AnyAsync(consent => consent.UserId == userId && consent.OAuthClient.ApplicationSystemId == company.App.Id));
        return true;
    });

    private static void AssertIsNow(DateTime? time) => Assert.InRange(time!.Value, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);

    private static string Text(JsonElement item, string property) => item.GetProperty(property).GetString()!;
    private static bool Is(JsonElement item, string property) => item.GetProperty(property).GetBoolean();
    private static string Json<T>(T item) => JsonSerializer.Serialize(item);

    // --- Data ----------------------------------------------------------------------------------

    private static async Task<Company> CompanyAsync(WebApplicationFactory<Program> host, string entry = "InviteOnly")
    {
        var administrator = await CreatePersonAsync(host);
        var organization = await CreateOrganizationAsync(host, administrator);
        var client = await PanelClientAsync(host, administrator);
        var (application, secret) = await RegisterApplicationAsync(client, organization);
        var id = application.GetProperty("id").GetGuid();
        if (entry != "InviteOnly")
            await DataAsync(await client.PutAsJsonAsync($"/api/organizations/{organization}/applications/{id}", new { name = $"App {Guid.NewGuid():N}", entry }));
        var code = await InDatabaseAsync(host, db => db.ApplicationSystems.Where(item => item.Id == id).Select(item => item.Code).SingleAsync());
        return new Company(new ExternalApp(id, code, Text(application, "clientId"), secret, host), organization, administrator, client);
    }

    /// <summary>An application of AuthCenter's own that lets unconfirmed accounts sign in.</summary>
    private static Task<ExternalApp> InternalAsync(WebApplicationFactory<Program> host) => InDatabaseAsync(host, async db =>
    {
        var (code, now) = ($"IN{Guid.NewGuid():N}"[..20].ToUpperInvariant(), DateTime.UtcNow);
        var client = new OAuthClient
        {
            Id = Guid.NewGuid(), ClientId = $"client-{Guid.NewGuid():N}", DisplayName = code, ClientType = OAuthClientType.Public, GrantTypesJson = """["authorization_code"]""",
            AllowedScopesJson = """["openid","profile","email"]""", RedirectUrisJson = $"""["{RedirectUri}"]""", LoginUrl = "/login", RequirePkce = true, IsActive = true, CreatedAt = now,
            ApplicationSystem = new ApplicationSystem
            {
                Id = Guid.NewGuid(), Code = code, Name = code, IsActive = true, CreatedAt = now,
                RegistrationSettings = new ApplicationRegistrationSettings { Id = Guid.NewGuid(), RegistrationMode = ApplicationRegistrationMode.Open, AllowPasswordLogin = true, CreatedAt = now }
            }
        };
        db.OAuthClients.Add(client);
        await db.SaveChangesAsync();
        return new ExternalApp(client.ApplicationSystem.Id, code, client.ClientId, null, host);
    });

    private static Task<Guid> RoleAsync(Company company) => InDatabaseAsync(company.Host, async db =>
    {
        var name = $"role-{Guid.NewGuid():N}";
        var role = new ApplicationRole { Id = Guid.NewGuid(), Name = name, NormalizedName = name.ToUpperInvariant(), DisplayName = "Ventas", ApplicationSystemId = company.App.Id, CreatedAt = DateTime.UtcNow };
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        return role.Id;
    });

    private static string NewEmail() => $"{Guid.NewGuid():N}@example.com";
    private static OrganizationPerson Newcomer(string email) => new(Guid.Empty, $"Ana {Guid.NewGuid():N}", email, TestSecretGenerator.CreatePassword());

    private static Task<(string Organization, string Application)> NamesAsync(Company company) => InDatabaseAsync(company.Host, async db =>
        (await db.Organizations.Where(item => item.Id == company.Organization).Select(item => item.Name).SingleAsync(),
        await db.ApplicationSystems.Where(item => item.Id == company.App.Id).Select(item => item.Name).SingleAsync()));

    private static Task<ApplicationUser> UserAsync(WebApplicationFactory<Program> host, string email) =>
        InDatabaseAsync(host, db => db.Users.AsNoTracking().SingleAsync(user => user.NormalizedEmail == email.ToUpperInvariant()));

    private static Task<OrganizationInvitation> StoredAsync(Company company, Invitation invitation) =>
        InDatabaseAsync(company.Host, db => db.OrganizationInvitations.AsNoTracking().SingleAsync(item => item.Id == invitation.Id));

    private static async Task<IEnumerable<string>> ConsentedAsync(Company company, Guid userId) => JsonSerializer.Deserialize<string[]>(await InDatabaseAsync(company.Host, db =>
        db.OAuthConsentGrants.Where(consent => consent.UserId == userId && consent.OAuthClient.ApplicationSystemId == company.App.Id).Select(consent => consent.ScopesJson).SingleAsync()))!.Order();

    private static Task<List<AuditLog>> AuditAsync(Company company, string action) => InDatabaseAsync(company.Host, db =>
        db.AuditLogs.AsNoTracking().Where(audit => audit.OrganizationId == company.Organization && audit.Action == action).ToListAsync());

    private static Task<bool> HasPanelAsync(WebApplicationFactory<Program> host, Guid userId) => InDatabaseAsync(host, db =>
        db.UserApplicationAccesses.AnyAsync(access => access.UserId == userId && access.IsActive && access.ApplicationSystem.Code == Panel));

    private static Task<OrganizationMemberRole?> RoleInTeamAsync(Company company, Guid userId) => InDatabaseAsync(company.Host, db =>
        db.OrganizationMembers.Where(member => member.OrganizationId == company.Organization && member.UserId == userId).Select(member => (OrganizationMemberRole?)member.Role).SingleOrDefaultAsync());

    /// <summary>As if it had been sent that long ago.</summary>
    private static Task AgeAsync(Company company, Invitation invitation, TimeSpan age) => InDatabaseAsync(company.Host, async db =>
    {
        var stored = await db.OrganizationInvitations.SingleAsync(item => item.Id == invitation.Id);
        (stored.CreatedAt, stored.ExpiresAt) = (stored.CreatedAt - age, stored.ExpiresAt - age);
        return await db.SaveChangesAsync();
    });

    private static Task FreeAPlaceAsync(ExternalApp app) => InDatabaseAsync(app.Host, async db =>
    {
        db.Remove(await db.UserApplicationAccesses.FirstAsync(access => access.ApplicationSystemId == app.Id && access.IsActive));
        return await db.SaveChangesAsync();
    });

    private static async Task<IReadOnlyList<OutboxMail>> MailsAsync(WebApplicationFactory<Program> host, string email)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return [.. (await OutboxMail.ReadAsync(scope.ServiceProvider)).Where(mail => mail.ToEmail.Equals(email, StringComparison.OrdinalIgnoreCase))];
    }
}

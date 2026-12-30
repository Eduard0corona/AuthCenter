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
using static AuthCenter.IntegrationTests.InvitationSteps;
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
        Assert.Equal(accepted.GetRawText(), after.GetProperty("accepted").GetRawText());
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
        // They have it open while somebody else tries.
        var elsewhere = await InternalAsync(On);
        await GiveAccessAsync(unconfirmed, elsewhere);
        using var signedIn = await SignedInAsync(unconfirmed, elsewhere);
        using var browser = BrowserOf(On);
        var before = await UserAsync(On, unconfirmed.Email);

        foreach (var invitation in new[] { await InviteAsync(company, NewEmail()), await InviteAsync(company, unconfirmed.Email) })
        {
            foreach (var password in new[] { null, "", "short", unconfirmed.Email.ToLowerInvariant() })
                await AssertRefusedAsync(await browser.PostAsJsonAsync("/ui-api/session/invitation/register", new { invitation.Token, fullName = "Ana", password }), HttpStatusCode.BadRequest, "WEAK_PASSWORD");
            await AssertRefusedAsync(await browser.PostAsJsonAsync("/ui-api/session/invitation/register", new { invitation.Token, fullName = " ", password = TestSecretGenerator.CreatePassword() }), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        }

        Assert.False(await InDatabaseAsync(On, db => db.Users.AnyAsync(user => user.FullName == "Ana")));
        var user = await UserAsync(On, unconfirmed.Email);
        Assert.Equal((unconfirmed.FullName, false, before.PasswordHash, before.SecurityStamp), (user.FullName, user.EmailConfirmed, user.PasswordHash, user.SecurityStamp));
        Assert.Equal(HttpStatusCode.OK, (await signedIn.GetAsync("/ui-api/session")).StatusCode);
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
        var before = await UserAsync(On, person.Email);
        // With another name and another password.
        await AssertRefusedAsync(await RegisterAsync(browser, invitation, Newcomer(person.Email)), HttpStatusCode.Conflict, "ACCOUNT_EXISTS");

        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/ui-api/session")).StatusCode);
        var after = await UserAsync(On, person.Email);
        Assert.Equal((before.FullName, before.PasswordHash, before.SecurityStamp), (after.FullName, after.PasswordHash, after.SecurityStamp));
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

    /// <summary>As when entering: whose AuthCenter knows that the application is, by the address where they would go.</summary>
    [Fact]
    public async Task Describe_SaysWhoseTheApplicationIs()
    {
        using var company = await CompanyAsync(On);
        await ConnectAsync(company.App, "https://app.example.test/callback", "https://elsewhere.test/callback");
        await SetDomainsAsync(company.App, OrganizationDomainState.Verified, "example.test", "elsewhere.test");
        var invitation = await InviteAsync(company, NewEmail());
        using var browser = BrowserOf(On);

        Assert.Equal((true, null, "app.example.test"), await ShownAsync(invitation));
        await SetProductionAsync(company.App);
        Assert.Equal((false, "example.test", "app.example.test"), await ShownAsync(invitation));
        await SetDomainsAsync(company.App, OrganizationDomainState.Lost, "example.test");
        Assert.Equal((false, null, "app.example.test"), await ShownAsync(invitation));
        // The panel is AuthCenter's own.
        Assert.Equal((false, null, ""), await ShownAsync(await InviteToTeamAsync(company, NewEmail())));

        async Task<(bool, string?, string)> ShownAsync(Invitation of)
        {
            var offer = await OfferAsync(browser, of);
            Assert.Equal(JsonValueKind.Null, offer.GetProperty("accepted").ValueKind);
            return (Is(offer, "inTesting"), offer.GetProperty("verifiedDomain").GetString(), Text(offer, "redirectHost"));
        }
    }

    /// <summary>
    /// The page tells whoever has no password that they can make one, but only where it would serve them and the
    /// recovery would give it (<see cref="PasswordlessAccountTests"/>).
    /// </summary>
    [Fact]
    public async Task Describe_SaysWhetherTheAccountMayGetAPassword()
    {
        using var company = await CompanyAsync(On);
        using var browser = BrowserOf(On);
        var (own, governed, with) = (await CreatePersonAsync(On), await CreatePersonAsync(On), await CreatePersonAsync(On));
        await InDatabaseAsync(On, async db =>
        {
            foreach (var account in await db.Users.Where(user => user.Id == own.Id || user.Id == governed.Id).ToListAsync())
                (account.HasLocalPassword, account.PasswordHash, account.IsExternalUser) = (false, null, account.Id == governed.Id);
            return await db.SaveChangesAsync();
        });
        var invitations = new List<(string Who, Invitation Invitation)>();
        foreach (var (who, email) in new[] { ("own", own.Email), ("governed", governed.Email), ("with one", with.Email), ("nobody", NewEmail()) })
        {
            invitations.Add(($"{who}, application", await InviteAsync(company, email)));
            invitations.Add(($"{who}, team", await InviteToTeamAsync(company, email)));
        }

        Assert.Equal(["own, application", "own, team"], await WhoMayAsync());
        await ConfigureAsync(company.App, settings => (settings.AllowPasswordLogin, settings.AllowMagicLink) = (false, true));
        Assert.Equal(["own, team"], await WhoMayAsync());

        async Task<List<string>> WhoMayAsync()
        {
            var may = new List<string>();
            foreach (var (who, invitation) in invitations)
            {
                if (Is(await OfferAsync(browser, invitation), "canGetPassword"))
                    may.Add(who);
            }
            return may;
        }
    }

    /// <summary>The page offers a password only to whoever has one: those whom a company's provider created may not.</summary>
    [Fact]
    public async Task Describe_SaysWhetherTheAccountHasAPassword()
    {
        using var company = await CompanyAsync(On);
        var (with, without) = (await CreatePersonAsync(On), await CreatePersonAsync(On));
        await InDatabaseAsync(On, async db =>
        {
            var account = await db.Users.SingleAsync(user => user.Id == without.Id);
            (account.HasLocalPassword, account.PasswordHash, account.IsExternalUser) = (false, null, true);
            return await db.SaveChangesAsync();
        });
        using var browser = BrowserOf(On);

        foreach (var (email, account, hasPassword) in new[] { (with.Email, "Ready", true), (without.Email, "Ready", false), (NewEmail(), "None", false) })
        {
            var offer = await OfferAsync(browser, await InviteAsync(company, email));
            Assert.Equal((account, hasPassword), (Text(offer, "account"), Is(offer, "hasPassword")));
        }
    }

    /// <summary>The portal tells whoever is about to leave, who could not come back on their own.</summary>
    [Theory]
    [InlineData("InviteOnly", true)]
    [InlineData("Open", false)]
    public async Task Leaving_SaysWhetherAnotherInvitationIsNeeded(string entry, bool needsInvitation)
    {
        using var company = await CompanyAsync(On, entry);
        var invitation = await InviteAsync(company, NewEmail());
        using var browser = BrowserOf(On);
        UsingCsrf(browser, await DataAsync(await RegisterAsync(browser, invitation, Newcomer(invitation.Email))));
        await DataAsync(await AcceptAsync(browser, invitation));

        var consent = Assert.Single((await DataAsync(await browser.GetAsync("/oauth/consents"))).EnumerateArray());

        Assert.Equal(needsInvitation, Is(consent, "needsInvitation"));
    }

    [Fact]
    public async Task Accept_NeedsThatConfirmedEmail()
    {
        using var company = await CompanyAsync(On);
        var (invited, unconfirmed, other) = (await CreatePersonAsync(On), await CreatePersonAsync(On, emailConfirmed: false), await CreatePersonAsync(On));
        var app = await InternalAsync(On);
        await GiveAccessAsync(other, app);

        foreach (var (person, email) in new[] { (other, invited.Email), (other, NewEmail()), (other, unconfirmed.Email) })
        {
            foreach (var invitation in new[] { await InviteAsync(company, email), await InviteToTeamAsync(company, email) })
            {
                using var browser = await SignedInAsync(person, app);
                // The page says which address it is for.
                Assert.Equal((email, false), (Text(await OfferAsync(browser, invitation), "email"), Is(await OfferAsync(browser, invitation), "isSignedIn")));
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

    /// <summary>Whoever registers may be anybody, and is counted by their address; whoever accepts is signed in, and a whole office accepts from one.</summary>
    [Fact]
    public async Task Steps_AreLimited_AndAcceptingOnlyPerPerson()
    {
        using var host = On.WithWebHostBuilder(builder => builder.UseSetting("RateLimiting:Enabled", "true"));
        using var browser = BrowserOf(host);
        var nothing = new Invitation(Guid.Empty, "", "nothing");
        var app = await RegisterExternalAsync(host);
        using var one = await SignedInAsync(await CreatePersonAsync(host), app);
        using var another = await SignedInAsync(await CreatePersonAsync(host), app);
        foreach (var (limit, step) in new (int, Func<Task<HttpResponseMessage>>)[]
        {
            (30, () => DescribeAsync(browser, nothing)), (3, () => RegisterAsync(browser, nothing, Newcomer(NewEmail()))),
            (3, () => AcceptAsync(one, nothing)), (3, () => AcceptAsync(another, nothing))
        })
        {
            for (var time = 0; time < limit; time++)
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

    /// <summary>They stop whoever is new, not somebody who is in and was invited, at another address of theirs, to have a role.</summary>
    [Fact]
    public async Task EmailDomains_DoNotStopWhoIsAlreadyIn()
    {
        using var company = await CompanyAsync(On);
        var role = await RoleAsync(company);
        var person = await CreatePersonAsync(On);
        var invitation = await InviteAsync(company, person.Email, role);
        await GiveAccessAsync(person, company.App);
        using var browser = await SignedInAsync(person, company.App);
        await ConfigureAsync(company.App, settings => settings.AllowedEmailDomains = "acme.example");

        await DataAsync(await AcceptAsync(browser, invitation));

        await AssertInAsync(company, person.Id, role);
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
        Assert.Equal(accepted.GetRawText(), (await OfferAsync(browser, invitation)).GetProperty("accepted").GetRawText());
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

    /// <summary>The panel takes the emailed link too, and always its second factor.</summary>
    [Fact]
    public async Task Team_AnAccountWithoutPassword_EndsInsideThePanel()
    {
        using var company = await CompanyAsync(On);
        await ConfigureAsync(company.App, settings => (settings.AllowPasswordLogin, settings.AllowMagicLink) = (false, true));
        var invitation = await InviteAsync(company, NewEmail());
        using var browser = BrowserOf(On);
        UsingCsrf(browser, await DataAsync(await RegisterAsync(browser, invitation, Newcomer(invitation.Email))));
        Assert.Null((await UserAsync(On, invitation.Email)).PasswordHash);
        await DataAsync(await AcceptAsync(browser, await InviteToTeamAsync(company, invitation.Email)));

        using var other = BrowserOf(On);
        await other.PostAsJsonAsync("/api/auth/magic-link/request", new MagicLinkRequest { Email = invitation.Email, ApplicationCode = Panel });
        var link = (await MailsAsync(On, invitation.Email)).Single(mail => mail.Kind == "magic-link").Secret;
        var join = await DataAsync(await other.PostAsJsonAsync("/ui-api/session/magic-link", new { token = link }));
        var enrollment = await DataAsync(await other.PostAsJsonAsync("/ui-api/session/join", new { joinToken = Text(join, "joinToken") }));
        Assert.True(Is(enrollment, "requiresMfaEnrollment"));
        await EnrollAsync(other, enrollment);

        Assert.Equal("Reader", Text(await DataAsync(await other.GetAsync($"/api/organizations/{company.Organization}")), "role"));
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

    [Fact] public Task Team_WhoIsOut_CannotComeBackAlone() => CheckOutOfTheTeamAsync(On);
    [RelationalFact] public Task Team_WhoIsOut_CannotComeBackAlone_OnSqlServer() => CheckOutOfTheTeamAsync(hosts.SqlServer);

    /// <summary>An invitation that they had not used, from when their address was another one, would bring back whoever was taken out.</summary>
    private static async Task CheckOutOfTheTeamAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host);
        using var other = await CompanyAsync(host);
        var open = await RegisterExternalAsync(host);
        foreach (var leavesAlone in new[] { false, true })
        {
            var (person, somebody) = (await CreatePersonAsync(host), await CreatePersonAsync(host));
            var pending = await InviteToTeamAsync(company, person.Email, "Administrator");
            var (elsewhere, toApplication, notTheirs) = (await InviteToTeamAsync(other, person.Email), await InviteAsync(company, person.Email), await InviteToTeamAsync(company, somebody.Email));
            await InDatabaseAsync(host, db =>
            {
                db.OrganizationMembers.Add(new OrganizationMember { Id = Guid.NewGuid(), OrganizationId = company.Organization, UserId = person.Id, Role = OrganizationMemberRole.Administrator, CreatedAt = DateTime.UtcNow });
                return db.SaveChangesAsync();
            });
            using var theirs = await PanelClientAsync(host, person);
            var (client, password) = leavesAlone ? (theirs, person.Password) : (company.Client, company.Administrator.Password);
            await client.AddReauthenticationProofAsync(password, "organization.member.change");

            Assert.True((await client.DeleteAsync($"/api/organizations/{company.Organization}/members/{person.Id}")).IsSuccessStatusCode);

            AssertIsNow((await StoredAsync(company, pending)).EndedAt);
            foreach (var invitation in new[] { elsewhere, toApplication, notTheirs })
                Assert.Null((await StoredAsync(company, invitation)).EndedAt);
            using var browser = await SignedInAsync(person, open);
            await AssertRefusedAsync(await AcceptAsync(browser, pending), HttpStatusCode.NotFound, NotAvailable);
            Assert.Null(await RoleInTeamAsync(company, person.Id));
            // Only if the team asks them again.
            await DataAsync(await AcceptAsync(browser, await InviteToTeamAsync(company, person.Email)));
            Assert.Equal(OrganizationMemberRole.Reader, await RoleInTeamAsync(company, person.Id));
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

    /// <summary>Does something else, once, after a transaction reads the invitations.</summary>
    private sealed class AfterReadingInvitations : DbCommandInterceptor
    {
        public Func<Task>? Next { get; set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (Next is { } next && command.Transaction is not null && command.CommandText.Contains("FROM [OrganizationInvitations]", StringComparison.Ordinal))
            {
                Next = null;
                await next();
            }
            return result;
        }
    }

    /// <summary>It would let them in without its role, and stay pending.</summary>
    [RelationalFact]
    public async Task AnInvitationThatArrivesWhileEntering_WaitsForTheNextTime()
    {
        var after = new AfterReadingInvitations();
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(after))));
        using var company = await CompanyAsync(hosts.SqlServer);
        var role = await RoleAsync(company);
        var person = await CreatePersonAsync(host);
        after.Next = () => InviteAsync(company, person.Email, role);

        Assert.Equal(ExternalApplicationEntry.AccessDeniedCode, (await EnterAsync()).ErrorCode);
        Assert.Null(after.Next);
        await AssertNotInAsync(company, person.Id);

        Assert.True((await EnterAsync()).IsSuccess);
        await AssertInAsync(company, person.Id, role);

        async Task<OperationResult> EnterAsync()
        {
            await using var scope = host.Services.CreateAsyncScope();
            var client = await scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>().OAuthClients.Include(item => item.ApplicationSystem).SingleAsync(item => item.ApplicationSystemId == company.App.Id);
            return await scope.ServiceProvider.GetRequiredService<ExternalApplicationEntry>().EnterAsync(person.Id, client, ["openid"], CancellationToken.None);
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
}

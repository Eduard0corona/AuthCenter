using System.Net;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// Signing in towards an organization's application proves who the person is and gives no access: the
/// organization sees nobody who has not accepted. Only the hosted login does it, never the JSON API.
/// </summary>
public sealed class ExternalApplicationSignInTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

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
        Assert.StartsWith("/login?interaction_id=", await AuthorizeAsync(browser, app));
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
        Assert.True((await browser.PostAsJsonAsync("/api/auth/confirm-email", new ConfirmEmailRequest { Email = person.Email, Token = mail.Secret, Password = person.Password })).IsSuccessStatusCode);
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
        var others = await CreateInternalClientAsync(On);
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
    [InlineData("invited", EntryEligibility.Open)]
    [InlineData("invited-withdrawn", EntryEligibility.Open)]
    [InlineData("invited-already-in", EntryEligibility.NotOpen)]
    [InlineData("invited-other-domain", EntryEligibility.NotOpen)]
    [InlineData("invited-application-off", EntryEligibility.NotOpen)]
    [InlineData("invited-person-off", EntryEligibility.NotOpen)]
    [InlineData("invited-unconfirmed", EntryEligibility.NotOpen)]
    [InlineData("invited-25-people", EntryEligibility.Full)]
    [InlineData("invited-expired", EntryEligibility.NotOpen)]
    [InlineData("invited-canceled", EntryEligibility.NotOpen)]
    [InlineData("invited-to-another", EntryEligibility.NotOpen)]
    [InlineData("invited-to-the-team", EntryEligibility.NotOpen)]
    public async Task Eligibility_SaysWhoCouldEnterByAccepting(string situation, EntryEligibility expected)
    {
        var app = situation == "internal" ? await CreateInternalAsync(On) : await RegisterAsync(situation.StartsWith("invite") ? "InviteOnly" : "Open");
        var person = await CreatePersonAsync(On, emailConfirmed: !situation.EndsWith("unconfirmed"));
        if (situation.StartsWith("invited"))
            await InviteAsync(situation == "invited-to-another" ? await RegisterAsync("InviteOnly") : app, person, situation);
        await (situation.Replace("invited-", "") switch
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

    private static Task InviteAsync(ExternalApp app, OrganizationPerson person, string situation) => InDatabaseAsync(app.Host, async db =>
    {
        var now = DateTime.UtcNow;
        var isToTeam = situation == "invited-to-the-team";
        db.OrganizationInvitations.Add(new OrganizationInvitation
        {
            Id = Guid.NewGuid(), OrganizationId = (await db.ApplicationSystems.SingleAsync(item => item.Id == app.Id)).OrganizationId!.Value,
            ApplicationSystemId = isToTeam ? null : app.Id, MemberRole = isToTeam ? OrganizationMemberRole.Reader : null,
            Email = person.Email, NormalizedEmail = person.Email.ToUpperInvariant(), TokenHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}", InvitedByUserId = Guid.NewGuid(),
            CreatedAt = now.AddDays(-7), ExpiresAt = situation == "invited-expired" ? now : now.AddMinutes(1), EndedAt = situation == "invited-canceled" ? now : null
        });
        return await db.SaveChangesAsync();
    });

    // --- As its organization chooses -----------------------------------------------------------

    [Fact]
    public async Task Access_AppliesToTheNextSignIn()
    {
        using var company = await InvitationSteps.CompanyAsync(On, "Open");
        var app = company.App;
        var (person, member) = (await CreatePersonAsync(On), await CreatePersonAsync(On));
        using var before = Browser();
        InvitationSteps.UsingCsrf(before, await DataAsync(await LoginAsync(before, member, app)));
        Assert.NotEmpty((await ExternalApplicationSteps.AnswerAsync(await ExternalApplicationSteps.CompleteAsync(before, InteractionIn(await AuthorizeAsync(before, app)))))["code"].ToString());
        Assert.Contains("code=", await AuthorizeAsync(before, app));
        Assert.Equal((true, false, true), await OfferedAsync());

        await ChangeAccessAsync(company, new { entry = "Open", allowEmailLink = true });

        // Without passwords nobody creates an account by themselves.
        Assert.Equal((false, true, false), await OfferedAsync());
        using var browser = Browser();
        await AssertRefusedAsync(await LoginAsync(browser, person, app), "PASSWORD_LOGIN_DISABLED");
        await AssertRefusedAsync(await RegisterAsync(browser, person with { Email = InvitationSteps.NewEmail() }, app), "PASSWORD_LOGIN_DISABLED", HttpStatusCode.BadRequest);
        await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/magic-link", new { (await MagicLinkAsync(browser, person, app)).Token }));
        await AssertSignedInWithoutAccessAsync(browser, person.Id, app);
        // Whoever is in with a session goes on as they were.
        Assert.Contains("code=", await AuthorizeAsync(before, app));

        await ChangeAccessAsync(company, new { entry = "Open", allowPassword = true, requireMfa = true });

        Assert.Equal((true, false, true), await OfferedAsync());
        using var another = Browser();
        Assert.True((await DataAsync(await LoginAsync(another, person, app))).GetProperty("requiresMfaEnrollment").GetBoolean());
        // Also of whoever comes with the session open, in the application or about to enter it.
        InvitationSteps.UsingCsrf(browser, await DataAsync(await browser.GetAsync("/ui-api/session")));
        foreach (var signedIn in new[] { before, browser })
        {
            var interaction = InteractionIn(await AuthorizeAsync(signedIn, app));
            Assert.Equal("STEP_UP_REQUIRED", await ErrorCodeAsync(await ExternalApplicationSteps.CompleteAsync(signedIn, interaction)));
        }

        async Task<(bool Password, bool Link, bool Register)> OfferedAsync()
        {
            using var anybody = Browser();
            var interaction = InteractionIn(await AuthorizeAsync(anybody, app));
            var answers = new[]
            {
                await DataAsync(await anybody.GetAsync($"/ui-api/session/login-options?applicationCode={app.Code}")),
                await DataAsync(await anybody.GetAsync($"/oauth/interactions/{interaction}/context"))
            }.Select(options => (options.GetProperty("allowPasswordLogin").GetBoolean(), options.GetProperty("allowMagicLink").GetBoolean(), options.GetProperty("allowSelfRegistration").GetBoolean()));
            return Assert.Single(answers.Distinct());
        }
    }

    /// <summary>What another instance read before does not count there either.</summary>
    [Fact]
    public async Task Access_ReachesEveryInstanceAtOnce()
    {
        using var company = await InvitationSteps.CompanyAsync(On, "Open");
        var person = await CreatePersonAsync(On);
        using var another = Browser(hosts.SwitchedOff);
        await DataAsync(await LoginAsync(another, person, company.App));

        await ChangeAccessAsync(company, new { entry = "Open", allowEmailLink = true });

        using var next = Browser(hosts.SwitchedOff);
        await AssertRefusedAsync(await LoginAsync(next, person, company.App), "PASSWORD_LOGIN_DISABLED");
    }

    /// <summary>Only the password told them that their address is not confirmed. See <see cref="SquattedAddressTests"/>.</summary>
    [Fact]
    public async Task WithoutPasswords_AnUnconfirmedAccount_IsAskedToChooseAPassword()
    {
        using var company = await InvitationSteps.CompanyAsync(On, "Open");
        await ChangeAccessAsync(company, new { entry = "Open", allowPassword = true, allowEmailLink = true });
        var person = await CreatePersonAsync(On, emailConfirmed: false);
        using var browser = Browser();

        // With passwords the page tells them.
        await AskForTheLinkAsync();
        Assert.Empty(await InvitationSteps.MailsAsync(On, person.Email));
        await ChangeAccessAsync(company, new { entry = "Open", allowEmailLink = true });
        await AskForTheLinkAsync();
        var mail = Assert.Single(await InvitationSteps.MailsAsync(On, person.Email));
        Assert.Equal("password-reset", mail.Kind);
        Assert.Contains($"application={company.App.Code}", mail.ActionUrl);
        Assert.True((await browser.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordRequest { Email = person.Email, Token = mail.Secret, NewPassword = TestSecretGenerator.CreatePassword() })).IsSuccessStatusCode);

        await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/magic-link", new { (await MagicLinkAsync(browser, person, company.App)).Token }));
        await AssertSignedInWithoutAccessAsync(browser, person.Id, company.App);

        async Task AskForTheLinkAsync() => Assert.True((await browser.PostAsJsonAsync(
            "/api/auth/magic-link/request", new MagicLinkRequest { Email = person.Email, ApplicationCode = company.App.Code })).IsSuccessStatusCode);
    }

    /// <summary>An invitation is one more way of entering: the link reaches whoever has it, if they have an account.</summary>
    [Fact]
    public async Task WithoutPasswords_SomebodyInvited_EntersWithTheEmailedLink()
    {
        using var company = await InvitationSteps.CompanyAsync(On);
        await ChangeAccessAsync(company, new { entry = "InviteOnly", allowEmailLink = true });
        var (invited, stranger, unknown) = (await CreatePersonAsync(On), await CreatePersonAsync(On), InvitationSteps.NewEmail());
        await InvitationSteps.InviteAsync(company, invited.Email);
        await InvitationSteps.InviteAsync(company, unknown);
        using var browser = Browser();

        foreach (var email in new[] { stranger.Email, unknown })
        {
            Assert.True((await browser.PostAsJsonAsync("/api/auth/magic-link/request", new MagicLinkRequest { Email = email, ApplicationCode = company.App.Code })).IsSuccessStatusCode);
            Assert.DoesNotContain(await InvitationSteps.MailsAsync(On, email), mail => mail.Kind == "magic-link");
        }
        await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/magic-link", new { (await MagicLinkAsync(browser, invited, company.App)).Token }));
        await AssertSignedInWithoutAccessAsync(browser, invited.Id, company.App);
        InvitationSteps.UsingCsrf(browser, await DataAsync(await browser.GetAsync("/ui-api/session")));

        var completed = await ExternalApplicationSteps.CompleteAsync(browser, InteractionIn(await AuthorizeAsync(browser, company.App)));

        Assert.NotEmpty((await ExternalApplicationSteps.AnswerAsync(completed))["code"].ToString());
        await InvitationSteps.AssertInAsync(company, invited.Id);
    }

    [Fact]
    public async Task EmailDomains_StopNewPeople_NotThoseInside()
    {
        using var company = await InvitationSteps.CompanyAsync(On, "Open");
        var app = company.App;
        var (member, person, invited) = (await CreatePersonAsync(On), await CreatePersonAsync(On), await CreatePersonAsync(On));
        await GiveAccessAsync(member, app);
        var invitation = await InvitationSteps.InviteAsync(company, invited.Email);

        await ChangeAccessAsync(company, new { entry = "Open", allowPassword = true, allowEmailLink = true, emailDomains = new[] { "acme.example" } });

        using (var browser = Browser())
            await DataAsync(await LoginAsync(browser, member, app));
        using (var browser = Browser())
            await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/magic-link", new { (await MagicLinkAsync(browser, member, app)).Token }));
        using var other = Browser();
        foreach (var stopped in new[] { person, invited })
            await AssertRefusedAsync(await LoginAsync(other, stopped, app), "ACCESS_DENIED");
        await AssertRefusedAsync(await RegisterAsync(other, person with { Email = InvitationSteps.NewEmail() }, app), "EMAIL_DOMAIN_NOT_ALLOWED", HttpStatusCode.BadRequest);
        await InvitationSteps.AssertRefusedAsync(await InvitationSteps.DescribeAsync(other, invitation), HttpStatusCode.NotFound, "INVITATION_NOT_AVAILABLE");
        Assert.Equal("EMAIL_DOMAIN_NOT_ALLOWED", await ErrorCodeAsync(await company.Client.PostAsJsonAsync(company.People, new { email = InvitationSteps.NewEmail() })));
        await InvitationSteps.InviteAsync(company, $"{Guid.NewGuid():N}@acme.example");

        // Nothing was lost: with the domain admitted, the same people enter.
        await ChangeAccessAsync(company, new { entry = "Open", allowPassword = true, emailDomains = new[] { "acme.example", "Example.com" } });
        await InvitationSteps.OfferAsync(other, invitation);
        await DataAsync(await LoginAsync(other, person, app));
    }

    private static async Task ChangeAccessAsync(Company company, object access) =>
        await DataAsync(await company.Client.PutAsJsonAsync($"/api/organizations/{company.Organization}/applications/{company.App.Id}/access", access));

    private static string InteractionIn(string location) => ExternalApplicationSteps.InteractionId(location);

    // --- Asking without the person noticing ----------------------------------------------------

    /// <summary>
    /// An organization can ask of anybody who visits its site, sending them here and back at once. Those who
    /// are not in its application are not told apart, and nothing is recorded that it could read later.
    /// </summary>
    [Theory]
    [InlineData("open")]
    [InlineData("invite-only")]
    [InlineData("invited")]
    [InlineData("other-domain")]
    [InlineData("withdrawn")]
    [InlineData("full")]
    [InlineData("unconfirmed")]
    [InlineData("second-factor-of-the-application")]
    [InlineData("second-factor-of-the-person")]
    [InlineData("second-factor-of-the-request")]
    public async Task SilentRequest_NeverTellsWhetherAPersonMayEnter(string situation)
    {
        var app = await RegisterAsync(situation is "invite-only" or "invited" ? "InviteOnly" : "Open");
        var person = await CreatePersonAsync(On, emailConfirmed: situation != "unconfirmed");
        var elsewhere = await InvitationSteps.InternalAsync(On);
        await GiveAccessAsync(person, elsewhere);
        using var browser = await ExternalApplicationSteps.SignedInAsync(person, elsewhere);
        await (situation switch
        {
            "invited" => InviteAsync(app, person, situation),
            "other-domain" => ConfigureAsync(app, settings => settings.AllowedEmailDomains = "acme.example"),
            "withdrawn" => GiveAccessAsync(person, app, active: false),
            "full" => FillAsync(app, 25),
            "second-factor-of-the-application" => ConfigureAsync(app, settings => settings.RequireMfa = true),
            "second-factor-of-the-person" => EnableTotpAsync(On, person),
            _ => Task.CompletedTask
        });
        var acr = situation == "second-factor-of-the-request" ? DomainConstants.AuthenticationContextClasses.MultiFactor : null;
        var before = await RecordedAsync();

        var answer = ExternalApplicationSteps.Answer(await ExternalApplicationSteps.AuthorizeAsync(browser, app, prompt: "none", acr: acr));

        Assert.Equal("consent_required", answer["error"]);
        Assert.Equal("The user must grant consent.", answer["error_description"]);
        Assert.Equal(before, await RecordedAsync());

        Task<(int, int)> RecordedAsync() => InDatabaseAsync(On, async db =>
            (await db.AuditLogs.CountAsync(item => item.UserId == person.Id), await db.AuthenticationObservations.CountAsync(item => item.UserId == person.Id)));
    }

    /// <summary>Without a session, or with one that is too old for the request, it is told the same of everybody too.</summary>
    [Fact]
    public async Task SilentRequest_WithoutASessionThatServes_AsksToSignIn()
    {
        var app = await RegisterAsync();
        var (person, member) = (await CreatePersonAsync(On), await CreatePersonAsync(On));
        await GiveAccessAsync(member, app);
        using var nobody = Browser();
        Assert.Equal("login_required", await ErrorAsync(nobody));

        foreach (var anybody in new[] { person, member })
        {
            using var browser = await ExternalApplicationSteps.SignedInAsync(anybody, app);
            await InDatabaseAsync(On, async db =>
            {
                foreach (var session in await db.RefreshTokens.Where(token => token.UserId == anybody.Id).ToListAsync())
                    session.AuthenticatedAt = DateTime.UtcNow.AddHours(-1);
                return await db.SaveChangesAsync();
            });
            Assert.Equal("login_required", await ErrorAsync(browser, maxAge: 60));
        }

        async Task<string?> ErrorAsync(HttpClient browser, int? maxAge = null) =>
            ExternalApplicationSteps.Answer((await ExternalApplicationSteps.AuthorizeWithVerifierAsync(browser, app, prompt: "none", maxAge: maxAge)).Location)["error"];
    }

    /// <summary>
    /// The logo of an application is in AuthCenter's own pages, and its server may answer with a redirect to
    /// here: the request comes with the session, whatever its SameSite.
    /// </summary>
    [Theory]
    [InlineData("image", false)]
    [InlineData("style", false)]
    [InlineData("script", false)]
    [InlineData("font", false)]
    [InlineData("audio", false)]
    [InlineData("video", false)]
    [InlineData("document", true)]
    [InlineData("iframe", true)]
    [InlineData("empty", true)]
    [InlineData(null, true)]
    public async Task WhatAPageLoads_NeitherSignsInNorOut(string? destination, bool isServed)
    {
        var (external, own) = (await RegisterAsync(), await CreateInternalClientAsync(On));
        var person = await CreatePersonAsync(On);
        await GiveAccessAsync(person, own);
        using var browser = await ExternalApplicationSteps.SignedInAsync(person, external);
        await ExternalApplicationSteps.EnterAndExchangeAsync(browser, external);
        await InDatabaseAsync(On, async db =>
        {
            (await db.UserApplicationAccesses.SingleAsync(item => item.UserId == person.Id && item.ApplicationSystemId == external.Id)).LastEntryAt = null;
            return await db.SaveChangesAsync();
        });
        var before = await RecordedAsync();
        if (destination is not null)
            browser.DefaultRequestHeaders.Add("Sec-Fetch-Dest", destination);

        foreach (var app in new[] { external, own })
        {
            foreach (var post in new[] { false, true })
            {
                var answer = await AskAsync(browser, app.ClientId, accept: null, prompt: "none", post: post);
                if (isServed)
                {
                    Assert.StartsWith(RedirectUri, answer.Headers.Location!.OriginalString);
                    continue;
                }
                Assert.Equal((HttpStatusCode.BadRequest, "INVALID_REQUEST"), (answer.StatusCode, await ErrorCodeAsync(answer)));
                Assert.Null(answer.Headers.Location);
            }
        }
        var leaving = await browser.GetAsync($"/oauth/logout?client_id={external.ClientId}");
        Assert.Equal(isServed ? HttpStatusCode.Redirect : HttpStatusCode.BadRequest, leaving.StatusCode);
        if (!isServed)
            Assert.Equal(before, await RecordedAsync());

        Task<(int, int, int)> RecordedAsync() => InDatabaseAsync(On, async db => (
            await db.AuditLogs.CountAsync(item => item.UserId == person.Id),
            await db.OAuthAuthorizationCodes.CountAsync(item => item.UserId == person.Id),
            await db.UserApplicationAccesses.CountAsync(item => item.UserId == person.Id && item.LastEntryAt != null)));
    }

    // --- An application that is off ------------------------------------------------------------

    private const string BrowserAccept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";

    [Theory]
    [InlineData("application-off")]
    [InlineData("organization-suspended")]
    [InlineData("organization-closed")]
    public async Task UnavailableApplication_IsExplainedToPeople_AndNotToPrograms(string change)
    {
        var app = await RegisterAsync();
        await TurnOffAsync(app, change);
        using var browser = Browser();

        // Where it says to return to, registered or not, plays no part: the person never goes there.
        foreach (var redirectUri in new[] { RedirectUri, "https://elsewhere.example.test/" })
        {
            AssertUnavailablePage(await AskAsync(browser, app.ClientId, BrowserAccept, redirectUri));
            AssertUnavailablePage(await AskAsync(browser, app.ClientId, BrowserAccept, redirectUri, prompt: "none"));
            AssertUnavailablePage(await AskAsync(browser, app.ClientId, BrowserAccept, redirectUri, post: true));
        }
        foreach (var accept in new[] { null, "application/json", "*/*" })
            await AssertUnknownClientAsync(await AskAsync(browser, app.ClientId, accept));

        using var backend = On.CreateClient();
        backend.DefaultRequestHeaders.Add("Accept", BrowserAccept);
        var token = await backend.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = "any", ["client_id"] = app.ClientId, ["client_secret"] = app.Secret!
        }));
        Assert.Equal(HttpStatusCode.Unauthorized, token.StatusCode);
        Assert.Equal("application/json", token.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("internal-off")]
    [InlineData("client-off")]
    [InlineData("unknown")]
    public async Task AnyOtherClientThatCannotSignIn_KeepsItsAnswer(string client)
    {
        var app = client == "internal-off" ? await CreateInternalClientAsync(On) : await RegisterAsync();
        await TurnOffAsync(app, "application-off");
        if (client == "client-off")
        {
            await InDatabaseAsync(On, async db =>
            {
                (await db.OAuthClients.SingleAsync(item => item.ClientId == app.ClientId)).IsActive = false;
                return await db.SaveChangesAsync();
            });
        }
        using var browser = Browser();

        await AssertUnknownClientAsync(await AskAsync(browser, client == "unknown" ? $"app-{Guid.NewGuid():N}" : app.ClientId, BrowserAccept));
    }

    private Task TurnOffAsync(ExternalApp app, string change) => change == "application-off"
        ? InDatabaseAsync(On, async db =>
        {
            (await db.ApplicationSystems.SingleAsync(item => item.Id == app.Id)).IsActive = false;
            return await db.SaveChangesAsync();
        })
        : ExternalApplicationSteps.ChangeStatusAsync(app, change == "organization-closed" ? OrganizationStatusChange.Closure : OrganizationStatusChange.Suspension);

    private static async Task<HttpResponseMessage> AskAsync(
        HttpClient browser, string clientId, string? accept, string redirectUri = RedirectUri, string? prompt = null, bool post = false)
    {
        var parameters = new Dictionary<string, string?>
        {
            ["response_type"] = "code", ["client_id"] = clientId, ["redirect_uri"] = redirectUri, ["scope"] = "openid", ["state"] = "state", ["nonce"] = "nonce", ["prompt"] = prompt ?? "login"
        };
        using var request = post
            ? new HttpRequestMessage(HttpMethod.Post, "/oauth/authorize") { Content = new FormUrlEncodedContent(parameters) }
            : new HttpRequestMessage(HttpMethod.Get, QueryHelpers.AddQueryString("/oauth/authorize", parameters));
        if (accept is not null)
            request.Headers.Add("Accept", accept);
        return await browser.SendAsync(request);
    }

    /// <summary>It names neither the application nor whose it is, nor why.</summary>
    private static void AssertUnavailablePage(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/login?application_unavailable=1", response.Headers.Location?.OriginalString);
    }

    private static async Task AssertUnknownClientAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("INVALID_CLIENT", body.GetProperty("errorCode").GetString());
        Assert.Equal("Unknown, inactive, or unlinked OAuth client.", body.GetProperty("message").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("details").ValueKind);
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
        var secret = await EnableTotpAsync(On, withFactor);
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

        foreach (var (kind, to) in new[] { ("password-reset", person), ("password-reset", unconfirmed), ("magic-link", person) })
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
        var app = await CreateInternalAsync(On);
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
        var app = await CreateInternalAsync(On);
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

    private HttpClient Browser(WebApplicationFactory<Program>? host = null) => BrowserOf(host ?? On);

    private static Task<HttpResponseMessage> LoginAsync(HttpClient browser, OrganizationPerson person, ExternalApp app, string path = "/ui-api/session/login") =>
        browser.PostAsJsonAsync(path, new LoginRequest { Email = person.Email, Password = person.Password, ApplicationCode = app.Code });

    private static Task<HttpResponseMessage> RegisterAsync(HttpClient browser, OrganizationPerson person, ExternalApp app, string path = "/ui-api/session/register") =>
        browser.PostAsJsonAsync(path, new RegisterRequest { FullName = person.FullName, Email = person.Email, Password = person.Password, ApplicationCode = app.Code });

    private async Task<HttpResponseMessage> SignInAsync(HttpClient browser, OrganizationPerson person, ExternalApp app, string method)
    {
        switch (method)
        {
            case "second-factor":
                var secret = await EnableTotpAsync(On, person);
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

    private async Task<HttpResponseMessage> LoginWithTemporaryPasswordAsync(HttpClient browser, OrganizationPerson person, ExternalApp app)
    {
        await InDatabaseAsync(app.Host, async db =>
        {
            (await db.Users.SingleAsync(user => user.Id == person.Id)).MustChangePassword = true;
            return await db.SaveChangesAsync();
        });
        return await LoginAsync(browser, person, app);
    }

    private async Task<VerifyMagicLinkRequest> MagicLinkAsync(HttpClient browser, OrganizationPerson person, ExternalApp app)
    {
        await browser.PostAsJsonAsync("/api/auth/magic-link/request", new MagicLinkRequest { Email = person.Email, ApplicationCode = app.Code });
        return new VerifyMagicLinkRequest { Token = (await MailAsync("magic-link", person)).Secret, ApplicationCode = app.Code };
    }

    private static async Task<HttpResponseMessage> PasskeyLoginAsync(HttpClient browser, TestPasskey passkey, OrganizationPerson person, ExternalApp app, string path = "/ui-api/session/passkey")
    {
        var options = await DataAsync(await browser.PostAsJsonAsync($"{path}/options", new BeginPasskeyLoginRequest { ApplicationCode = app.Code, Email = person.Email }));
        return await browser.PostAsJsonAsync($"{path}/complete", new CompletePasskeyLoginRequest
        {
            InteractionId = options.GetProperty("interactionId").GetString()!,
            CredentialJson = passkey.Assert(options.GetProperty("publicKey"), person.Id)
        });
    }

    /// <summary>Where the browser is sent when the application asks for its person.</summary>
    private static async Task<string> AuthorizeAsync(HttpClient browser, ExternalApp app)
    {
        var answer = await browser.GetAsync($"/oauth/authorize?response_type=code&client_id={app.ClientId}&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
            $"&scope=openid&state=state&nonce=nonce&code_challenge={new string('a', 43)}&code_challenge_method=S256");
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        return answer.Headers.Location!.OriginalString;
    }

    // --- Data ----------------------------------------------------------------------------------

    private Task<ExternalApp> RegisterAsync(string entry = "Open", WebApplicationFactory<Program>? host = null) => RegisterExternalAsync(host ?? On, entry);

    private async Task<ExternalApp> PanelAsync() => new(
        await InDatabaseAsync(On, db => db.ApplicationSystems.Where(item => item.Code == DomainConstants.SystemCodes.Organizations).Select(item => item.Id).SingleAsync()),
        DomainConstants.SystemCodes.Organizations, "", null, On);

    private async Task<Guid> CreateProviderAsync(ExternalApp app, FakeOidcProvider idp)
    {
        using var admin = await AdministratorAsync(On);
        await admin.AddReauthenticationProofAsync(AuthCenterWebApplicationFactory.AdminPassword, "admin.federation.change");
        return (await DataAsync(await admin.PostAsJsonAsync("/api/federation/providers", new UpsertFederationProviderRequest
        {
            ApplicationSystemId = app.Id, Name = $"Idp-{Guid.NewGuid():N}", Protocol = "Oidc", Issuer = idp.Issuer, ClientId = idp.ClientId, ClientSecret = idp.ClientSecret,
            JitProvisioningEnabled = true, AccountLinkingMode = "VerifiedEmail", RequireVerifiedEmail = true
        }))).GetProperty("id").GetGuid();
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
    private static async Task AssertSignedInWithoutAccessAsync(HttpClient browser, Guid userId, ExternalApp app)
    {
        var user = (await DataAsync(await browser.GetAsync("/ui-api/session"))).GetProperty("user");
        Assert.Equal(userId, user.GetProperty("id").GetGuid());
        Assert.Empty(user.GetProperty("roles").EnumerateArray());
        Assert.Empty(user.GetProperty("permissions").EnumerateArray());
        await AssertHasNothingAsync(userId, app);
    }

    private static async Task AssertHasNothingAsync(Guid userId, ExternalApp app)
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

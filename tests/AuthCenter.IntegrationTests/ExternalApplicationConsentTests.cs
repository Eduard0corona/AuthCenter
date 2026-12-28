using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// The first entry to an organization's application: whatever way the person signed in, the access is
/// born when they accept on the hosted page, never before, and while there is room.
/// </summary>
public sealed class ExternalApplicationConsentTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string LimitReached = "APPLICATION_TEST_LIMIT_REACHED";

    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

    // --- Asking and accepting ------------------------------------------------------------------

    [Fact]
    public async Task FirstEntry_AsksEvenWithAnOpenSession()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);

        var interaction = InteractionId(await AuthorizeAsync(browser, app));
        var details = await DetailsAsync(browser, interaction);

        Assert.True(details.GetProperty("requiresConsent").GetBoolean());
        var external = details.GetProperty("external");
        Assert.Equal(await OrganizationOfAsync(app, organization => organization.Name), external.GetProperty("organizationName").GetString());
        Assert.Equal(person.Email, external.GetProperty("email").GetString());
        Assert.True(external.GetProperty("inTesting").GetBoolean());
        Assert.True(external.GetProperty("isFirstEntry").GetBoolean());
        Assert.Equal(JsonValueKind.Null, external.GetProperty("blockedCode").ValueKind);
        await AssertHasNothingAsync(person, app);
    }

    [Fact]
    public async Task Accepting_GrantsAccessRoleAndConsentTogether()
    {
        var app = await RegisterExternalAsync(On);
        var role = await AddRoleAsync(app);
        await ConfigureAsync(app, settings => settings.DefaultRoleId = role);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);
        var (location, verifier) = await AuthorizeWithVerifierAsync(browser, app);

        var code = (await AnswerAsync(await CompleteAsync(browser, InteractionId(location))))["code"];

        var access = await InDatabaseAsync(On, db => db.UserApplicationAccesses.SingleAsync(item => item.UserId == person.Id && item.ApplicationSystemId == app.Id));
        Assert.True(access.IsActive);
        Assert.True(await InDatabaseAsync(On, db => db.UserRoles.AnyAsync(item => item.UserId == person.Id && item.RoleId == role)));
        Assert.Equal(["email", "openid", "profile"], await ConsentedScopesAsync(person, app));
        var joined = await InDatabaseAsync(On, db => db.AuditLogs.SingleAsync(item => item.Action == "APPLICATION_JOINED" && item.UserId == person.Id));
        Assert.Equal(await OrganizationOfAsync(app, organization => organization.Id), joined.OrganizationId);
        Assert.Equal((app.Code, access.Id.ToString()), (joined.ApplicationCode, joined.EntityId));

        var token = new JwtSecurityTokenHandler().ReadJwtToken((await ExchangeAsync(app, code, verifier)).GetProperty("id_token").GetString());
        Assert.Equal(person.Id.ToString(), token.Subject);
        Assert.Equal(person.Email, token.Claims.Single(claim => claim.Type == "email").Value);

        // From now on the open session answers by itself, for no more than what was accepted.
        Assert.NotEmpty(Answer(await AuthorizeAsync(browser, app))["code"].ToString());
        var more = await DetailsAsync(browser, InteractionId(await AuthorizeAsync(browser, app, "openid profile email offline_access")));
        Assert.True(more.GetProperty("requiresConsent").GetBoolean());
        Assert.False(more.GetProperty("external").GetProperty("isFirstEntry").GetBoolean());
    }

    /// <summary>A role that is off, or that is not the application's, is not given by accepting.</summary>
    [Theory]
    [InlineData("inactive")]
    [InlineData("of-another-application")]
    [InlineData("system")]
    public async Task Accepting_OnlyGivesADefaultRoleOfTheApplication(string situation)
    {
        var app = await RegisterExternalAsync(On);
        var role = await AddRoleAsync(situation == "of-another-application" ? await RegisterExternalAsync(On) : app);
        await InDatabaseAsync(On, async db =>
        {
            var stored = await db.Roles.SingleAsync(item => item.Id == role);
            (stored.IsActive, stored.IsSystemRole) = (situation != "inactive", situation == "system");
            return await db.SaveChangesAsync();
        });
        await ConfigureAsync(app, settings => settings.DefaultRoleId = role);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);

        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, app)))))["code"].ToString());

        Assert.Equal(1, await PeopleAsync(app));
        Assert.False(await InDatabaseAsync(On, db => db.UserRoles.AnyAsync(item => item.UserId == person.Id)));
    }

    [Fact]
    public async Task Denying_LeavesNothing()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);

        var answer = await AnswerAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, app)), consent: false));

        Assert.Equal("access_denied", answer["error"]);
        await AssertHasNothingAsync(person, app);
        // It is not a decision against entering later.
        await DetailsAsync(browser, InteractionId(await AuthorizeAsync(browser, app)));
    }

    /// <summary>They accepted in one tab and declined in the other.</summary>
    [Fact]
    public async Task Denying_AfterAcceptingElsewhere_GivesNoCode()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);
        var otherTab = InteractionId(await AuthorizeAsync(browser, app));
        await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, app)));

        Assert.Equal("access_denied", (await AnswerAsync(await CompleteAsync(browser, otherTab, consent: false)))["error"]);
    }

    [Fact]
    public async Task TheAddressShown_IsTheOneTheApplicationWouldGet()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);
        var changed = $"changed-{Guid.NewGuid():N}@example.com";
        await InDatabaseAsync(On, async db =>
        {
            (await db.Users.SingleAsync(item => item.Id == person.Id)).Email = changed;
            return await db.SaveChangesAsync();
        });

        var details = await DetailsAsync(browser, InteractionId(await AuthorizeAsync(browser, app)));

        Assert.Equal(changed, details.GetProperty("external").GetProperty("email").GetString());
    }

    [Fact]
    public async Task LeavingThePageOpen_LeavesNothing_AndAsksAgain()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);

        await DetailsAsync(browser, InteractionId(await AuthorizeAsync(browser, app)));

        await AssertHasNothingAsync(person, app);
        var again = await DetailsAsync(browser, InteractionId(await AuthorizeAsync(browser, app)));
        Assert.True(again.GetProperty("requiresConsent").GetBoolean());
        Assert.True(again.GetProperty("external").GetProperty("isFirstEntry").GetBoolean());
    }

    /// <summary>Two clicks on one page, and another tab, all at once.</summary>
    [RelationalFact]
    public async Task AcceptingTwice_GivesOneAccess()
    {
        var app = await RegisterExternalAsync(hosts.SqlServer);
        var person = await CreatePersonAsync(hosts.SqlServer);
        using var browser = await SignedInAsync(person, app);
        var page = InteractionId(await AuthorizeAsync(browser, app));
        var otherTab = InteractionId(await AuthorizeAsync(browser, app));

        var responses = await Task.WhenAll(new[] { page, page, page, otherTab }.Select(interaction => CompleteAsync(browser, interaction, personId: person.Id)));

        var outcomes = await Task.WhenAll(responses.Select(OutcomeAsync));
        Assert.Equal("code", outcomes[3]);
        Assert.Single(outcomes[..3], "code");
        Assert.All(outcomes, outcome => Assert.Contains(outcome, new[] { "code", "INVALID_INTERACTION" }));
        Assert.Equal(1, await PeopleAsync(app));
        Assert.Equal(1, await InDatabaseAsync(app.Host, db => db.AuditLogs.CountAsync(item => item.Action == "APPLICATION_JOINED" && item.UserId == person.Id)));
    }

    [Fact]
    public async Task AutoConsent_IsIgnoredForExternalApplications()
    {
        var app = await RegisterExternalAsync(On);
        await InDatabaseAsync(On, async db =>
        {
            (await db.OAuthClients.SingleAsync(item => item.ClientId == app.ClientId)).AutoConsent = true;
            return await db.SaveChangesAsync();
        });
        var person = await CreatePersonAsync(On);
        var member = await CreatePersonAsync(On);
        await GiveAccessAsync(member, app);

        // Neither to enter nor, for whoever is in already, to get what they never accepted to give.
        foreach (var anybody in new[] { person, member })
        {
            using var browser = await SignedInElsewhereAsync(anybody);
            var interaction = InteractionId(await AuthorizeAsync(browser, app));
            Assert.True((await DetailsAsync(browser, interaction)).GetProperty("requiresConsent").GetBoolean());
            Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, interaction)))["code"].ToString());
            Assert.Equal(["email", "openid", "profile"], await ConsentedScopesAsync(anybody, app));
        }
    }

    [Fact]
    public async Task SilentRequest_BeforeAccepting_NeedsConsent()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);

        Assert.Equal("consent_required", Answer(await AuthorizeAsync(browser, app, prompt: "none"))["error"]);
        await AssertHasNothingAsync(person, app);

        await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, app)));
        Assert.NotEmpty(Answer(await AuthorizeAsync(browser, app, prompt: "none"))["code"].ToString());
    }

    // --- Who cannot enter ----------------------------------------------------------------------

    [Fact]
    public async Task Person26_IsToldTheLimit()
    {
        var app = await RegisterExternalAsync(On);
        await FillAsync(app, 25);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);
        var interaction = InteractionId(await AuthorizeAsync(browser, app));

        Assert.Equal(LimitReached, (await DetailsAsync(browser, interaction)).GetProperty("external").GetProperty("blockedCode").GetString());
        Assert.Equal(LimitReached, await ErrorCodeAsync(await CompleteAsync(browser, interaction)));
        Assert.Equal(LimitReached, (await DetailsAsync(browser, interaction)).GetProperty("external").GetProperty("blockedCode").GetString());
        await AssertHasNothingAsync(person, app);

        Assert.Equal("access_denied", (await AnswerAsync(await CompleteAsync(browser, interaction, consent: false)))["error"]);
        Assert.Equal(25, await PeopleAsync(app));
    }

    [Fact]
    public async Task ALeftSeat_CanBeTaken()
    {
        var app = await RegisterExternalAsync(On);
        await FillAsync(app, 25);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);
        var interaction = InteractionId(await AuthorizeAsync(browser, app));
        Assert.Equal(LimitReached, await ErrorCodeAsync(await CompleteAsync(browser, interaction)));

        await InDatabaseAsync(On, async db =>
        {
            (await db.UserApplicationAccesses.FirstAsync(item => item.ApplicationSystemId == app.Id && item.IsActive)).IsActive = false;
            return await db.SaveChangesAsync();
        });

        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, interaction)))["code"].ToString());
        Assert.Equal(25, await PeopleAsync(app));
    }

    /// <summary>Neither the limit nor what the organization reads counts an account that no longer exists.</summary>
    [RelationalFact]
    public async Task ADeletedAccount_FreesItsPlace()
    {
        var app = await RegisterExternalAsync(hosts.SqlServer);
        var administrator = await CreatePersonAsync(app.Host);
        var organization = await OrganizationOfAsync(app, item => item.Id);
        await InDatabaseAsync(app.Host, db =>
        {
            db.OrganizationMembers.Add(new OrganizationMember { Id = Guid.NewGuid(), OrganizationId = organization, UserId = administrator.Id, Role = OrganizationMemberRole.Administrator, CreatedAt = DateTime.UtcNow });
            return db.SaveChangesAsync();
        });
        using var panel = await PanelClientAsync(app.Host, administrator);
        await FillAsync(app, 25);
        Assert.Equal((25, 25), await ShownPeopleAsync());
        var person = await CreatePersonAsync(app.Host);
        using var browser = await SignedInAsync(person, app);
        var interaction = InteractionId(await AuthorizeAsync(browser, app));
        Assert.Equal(LimitReached, await ErrorCodeAsync(await CompleteAsync(browser, interaction)));

        await InDatabaseAsync(app.Host, async db =>
        {
            var inside = await db.UserApplicationAccesses.Where(item => item.ApplicationSystemId == app.Id && item.IsActive).Select(item => item.UserId).FirstAsync();
            var deleted = await db.Users.SingleAsync(item => item.Id == inside);
            (deleted.IsActive, deleted.DeletedAt) = (false, DateTime.UtcNow);
            return await db.SaveChangesAsync();
        });

        Assert.Equal((24, 24), await ShownPeopleAsync());
        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, interaction)))["code"].ToString());
        Assert.Equal((25, 25), await ShownPeopleAsync());

        async Task<(int InList, int InDetail)> ShownPeopleAsync()
        {
            var list = await DataAsync(await panel.GetAsync($"/api/organizations/{organization}/applications"));
            var detail = await DataAsync(await panel.GetAsync($"/api/organizations/{organization}/applications/{app.Id}"));
            return (list.GetProperty("applications").EnumerateArray().Single().GetProperty("people").GetInt32(), detail.GetProperty("people").GetInt32());
        }
    }

    [Fact]
    public async Task UnconfirmedEmail_WithAnOpenSession_IsToldToConfirm()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On, emailConfirmed: false);
        using var browser = await SignedInElsewhereAsync(person);
        var interaction = InteractionId(await AuthorizeAsync(browser, app));

        Assert.Equal("EMAIL_NOT_CONFIRMED", (await DetailsAsync(browser, interaction)).GetProperty("external").GetProperty("blockedCode").GetString());
        Assert.Equal("EMAIL_NOT_CONFIRMED", await ErrorCodeAsync(await CompleteAsync(browser, interaction)));
        await AssertHasNothingAsync(person, app);

        await InDatabaseAsync(On, async db =>
        {
            (await db.Users.SingleAsync(item => item.Id == person.Id)).EmailConfirmed = true;
            return await db.SaveChangesAsync();
        });
        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, interaction)))["code"].ToString());
    }

    [Fact]
    public async Task WithdrawnPerson_IsDeniedWithoutAsking()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);
        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, app)))))["code"].ToString());

        await WithdrawAsync(person, app);

        // What they accepted once does not count any more, nor does accepting again.
        Assert.Equal("access_denied", Answer(await AuthorizeAsync(browser, app))["error"]);
        Assert.Equal("access_denied", Answer(await AuthorizeAsync(browser, app, prompt: "none"))["error"]);
        Assert.Equal(0, await PeopleAsync(app));
    }

    /// <summary>The page was open when it happened.</summary>
    [Theory]
    [InlineData("invite-only", "access_denied")]
    [InlineData("other-domain", "access_denied")]
    [InlineData("withdrawn", "access_denied")]
    [InlineData("application-off", "INVALID_CLIENT")]
    [InlineData("organization-suspended", "INVALID_CLIENT")]
    [InlineData("organization-closed", "INVALID_CLIENT")]
    public async Task WhatChangesBeforeAccepting_Counts(string change, string outcome)
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);
        var interaction = InteractionId(await AuthorizeAsync(browser, app));
        await DetailsAsync(browser, interaction);

        await (change switch
        {
            "invite-only" => ConfigureAsync(app, settings => settings.RegistrationMode = ApplicationRegistrationMode.InviteOnly),
            "other-domain" => ConfigureAsync(app, settings => settings.AllowedEmailDomains = "acme.example"),
            "withdrawn" => GiveAccessAsync(person, app, active: false),
            "application-off" => InDatabaseAsync(On, async db =>
            {
                (await db.ApplicationSystems.SingleAsync(item => item.Id == app.Id)).IsActive = false;
                return await db.SaveChangesAsync();
            }),
            _ => ChangeStatusAsync(app, change == "organization-closed" ? OrganizationStatusChange.Closure : OrganizationStatusChange.Suspension)
        });

        var response = await CompleteAsync(browser, interaction);
        Assert.Equal(outcome, await OutcomeAsync(response));
        Assert.Equal(0, await PeopleAsync(app));
        Assert.Empty(await ConsentedScopesAsync(person, app));
    }

    /// <summary>A page that asks would offer what cannot be given: the application gets the refusal instead.</summary>
    [Fact]
    public async Task ClosedWhileSigningIn_IsNotAsked()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);
        var interaction = InteractionId(await AuthorizeAsync(browser, app));
        await ConfigureAsync(app, settings => settings.RegistrationMode = ApplicationRegistrationMode.InviteOnly);

        Assert.False((await DetailsAsync(browser, interaction)).GetProperty("requiresConsent").GetBoolean());
        Assert.Equal("access_denied", (await AnswerAsync(await CompleteAsync(browser, interaction, consent: null)))["error"]);
    }

    // --- Nobody accepts for the person ---------------------------------------------------------

    /// <summary>
    /// An application of AuthCenter's own holds tokens of the people who sign in to it through the
    /// JSON API. With them it could start the request and "accept" it, and the person would not know.
    /// </summary>
    [Fact]
    public async Task ATokenOfThePerson_CannotAcceptForThem()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        var elsewhere = await CreateInternalAsync(On);
        await GiveAccessAsync(person, elsewhere);
        using var holder = BrowserOf(On);
        var tokens = await DataAsync(await holder.PostAsJsonAsync("/api/auth/login", new LoginRequest { Email = person.Email, Password = person.Password, ApplicationCode = elsewhere.Code }));
        holder.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.GetProperty("accessToken").GetString());
        var interaction = InteractionId(await AuthorizeAsync(holder, app));

        Assert.Equal("ACCESS_DENIED", await ErrorCodeAsync(await CompleteAsync(holder, interaction)));
        await AssertHasNothingAsync(person, app);

        // Nor, once they are in, for more of their data.
        await GiveAccessAsync(person, app);
        Assert.Equal("ACCESS_DENIED", await ErrorCodeAsync(await CompleteAsync(holder, interaction)));
        Assert.Empty(await ConsentedScopesAsync(person, app));
    }

    [Fact]
    public async Task ARequestThatDoesNotSayIt_IsNotAnAcceptance()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);
        var interaction = InteractionId(await AuthorizeAsync(browser, app));

        Assert.Equal("CONSENT_REQUIRED", await ErrorCodeAsync(await CompleteAsync(browser, interaction, consent: null)));

        await AssertHasNothingAsync(person, app);
        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, interaction)))["code"].ToString());
    }

    /// <summary>The page asked one person, and another signed in to complete the step-up.</summary>
    [Fact]
    public async Task AnAcceptanceOfSomebodyElse_IsNotTaken()
    {
        var app = await RegisterExternalAsync(On);
        var asked = await CreatePersonAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);
        var interaction = InteractionId(await AuthorizeAsync(browser, app));

        Assert.Equal("CONSENT_REQUIRED", await ErrorCodeAsync(await CompleteAsync(browser, interaction, personId: asked.Id)));
        Assert.Equal("CONSENT_REQUIRED", await ErrorCodeAsync(await CompleteAsync(browser, new() { ["interactionId"] = interaction, ["consent"] = true })));
        await AssertHasNothingAsync(person, app);
        await AssertHasNothingAsync(asked, app);

        // The question is still there for whoever is signed in, and says who that is.
        Assert.Equal(person.Id, (await DetailsAsync(browser, interaction)).GetProperty("external").GetProperty("personId").GetGuid());
        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, interaction, personId: person.Id)))["code"].ToString());
    }

    [Fact]
    public async Task AnAcceptanceOfSomebodyElse_GivesNoMoreOfWhoIsIn()
    {
        var app = await RegisterExternalAsync(On);
        var asked = await CreatePersonAsync(On);
        var member = await CreatePersonAsync(On);
        await GiveAccessAsync(member, app);
        using var browser = await SignedInElsewhereAsync(member);

        Assert.Equal("CONSENT_REQUIRED", await ErrorCodeAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, app)), personId: asked.Id)));

        Assert.Empty(await ConsentedScopesAsync(member, app));
    }

    [Fact]
    public async Task ARequestOfAnotherBrowser_CannotBeAccepted()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);
        using var stranger = BrowserOf(On);
        var interaction = InteractionId(await AuthorizeAsync(stranger, app));

        Assert.Equal("INTERACTION_BINDING_MISMATCH", await ErrorCodeAsync(await browser.GetAsync($"/oauth/interactions/{interaction}")));
        Assert.Equal("INTERACTION_BINDING_MISMATCH", await ErrorCodeAsync(await CompleteAsync(browser, interaction)));
        browser.DefaultRequestHeaders.Remove("X-AuthCenter-CSRF");
        Assert.Equal("INVALID_CSRF_TOKEN", await ErrorCodeAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, app)))));
        await AssertHasNothingAsync(person, app);
    }

    /// <summary>The consent outlives the access when the access is deleted: entering is still asked.</summary>
    [Fact]
    public async Task AnOldConsent_DoesNotEnterByItself()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        await InDatabaseAsync(On, async db =>
        {
            var now = DateTime.UtcNow;
            db.OAuthConsentGrants.Add(new OAuthConsentGrant
            {
                Id = Guid.NewGuid(), UserId = person.Id, OAuthClientId = await db.OAuthClients.Where(item => item.ClientId == app.ClientId).Select(item => item.Id).SingleAsync(),
                ScopesJson = """["email","offline_access","openid","profile"]""", GrantedAt = now, UpdatedAt = now
            });
            return await db.SaveChangesAsync();
        });
        using var browser = await SignedInElsewhereAsync(person);

        Assert.Equal("consent_required", Answer(await AuthorizeAsync(browser, app, prompt: "none"))["error"]);
        var interaction = InteractionId(await AuthorizeAsync(browser, app));
        Assert.True((await DetailsAsync(browser, interaction)).GetProperty("requiresConsent").GetBoolean());
        Assert.Equal(0, await PeopleAsync(app));

        // And what counts from now on is what they accept now.
        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, interaction)))["code"].ToString());
        Assert.Equal(["email", "openid", "profile"], await ConsentedScopesAsync(person, app));
    }

    // --- Second factor -------------------------------------------------------------------------

    [Fact]
    public async Task StepUp_StillRunsBeforeTheAccess()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);
        var secret = await EnableTotpAsync(On, person);
        const string multiFactor = DomainConstants.AuthenticationContextClasses.MultiFactor;
        var interaction = InteractionId(await AuthorizeAsync(browser, app, acr: multiFactor));

        Assert.Equal("STEP_UP_REQUIRED", await ErrorCodeAsync(await CompleteAsync(browser, interaction)));
        await AssertHasNothingAsync(person, app);

        var stepUp = await DataAsync(await browser.PostAsync($"/oauth/interactions/{interaction}/step-up", null));
        var verified = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/mfa", new VerifyMfaRequest
        {
            MfaPendingToken = stepUp.GetProperty("mfaPendingToken").GetString()!, TotpCode = TestTotp.Code(secret)
        }));
        await AssertHasNothingAsync(person, app);
        UseCsrf(browser, verified);

        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, interaction)))["code"].ToString());
        Assert.Equal(1, await PeopleAsync(app));
    }

    [Fact]
    public async Task Declining_NeedsNoSecondFactor()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);
        await EnableTotpAsync(On, person);

        var answer = await AnswerAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, app)), consent: false));

        Assert.Equal("access_denied", answer["error"]);
        await AssertHasNothingAsync(person, app);
    }

    // --- Around it -----------------------------------------------------------------------------

    [Fact]
    public async Task SamlGate_StillDeniesWithoutAccess()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        await using var scope = On.Services.CreateAsyncScope();
        var gate = scope.ServiceProvider.GetRequiredService<ISsoAccessGate>();
        var session = new SsoSessionInfo(person.Id, Guid.NewGuid(), DateTime.UtcNow, [DomainConstants.AuthenticationMethods.Password], AuthenticationAssuranceLevel.Password);

        var saml = await gate.EvaluateAsync(session, app.Id, null, null, null);
        var oauth = await gate.EvaluateAsync(session, app.Id, null, null, null, offersEntry: true);
        var internalApp = await gate.EvaluateAsync(session, (await CreateInternalAsync(On)).Id, null, null, null, offersEntry: true);

        Assert.Equal((SsoAccessOutcome.Denied, null), (saml.Outcome, saml.Entry));
        Assert.Equal((SsoAccessOutcome.Allowed, EntryEligibility.Open), (oauth.Outcome, oauth.Entry));
        Assert.Equal((SsoAccessOutcome.Denied, null), (internalApp.Outcome, internalApp.Entry));
    }

    [Fact]
    public async Task InternalApplication_KeepsItsConsent()
    {
        var app = await CreateInternalClientAsync(On, autoConsent: false);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInElsewhereAsync(person);
        Assert.Equal("access_denied", Answer(await AuthorizeAsync(browser, app))["error"]);

        await GiveAccessAsync(person, app);
        var interaction = InteractionId(await AuthorizeAsync(browser, app));
        var details = await DetailsAsync(browser, interaction);

        Assert.True(details.GetProperty("requiresConsent").GetBoolean());
        Assert.Equal(JsonValueKind.Null, details.GetProperty("external").ValueKind);
        // An explicit null is no answer, as any other value that is not a boolean.
        using var malformed = await browser.PostAsync("/oauth/authorize/complete", new StringContent($$"""{"interactionId":"{{interaction}}","consent":null}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        // Not saying it still counts as accepting here, and nobody has to be named.
        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, interaction, consent: null)))["code"].ToString());
        Assert.Equal(["email", "openid", "profile"], await ConsentedScopesAsync(person, app));
        var again = InteractionId(await AuthorizeAsync(browser, app, prompt: "consent"));
        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, again, personId: Guid.NewGuid())))["code"].ToString());
    }

    [Fact]
    public async Task TheLogin_IsToldWhoseTheApplicationIs()
    {
        var external = await RegisterExternalAsync(On);
        var own = await CreateInternalClientAsync(On);
        using var browser = BrowserOf(On);

        foreach (var (app, isExternal) in new[] { (external, true), (own, false) })
        {
            var context = await DataAsync(await browser.GetAsync($"/oauth/interactions/{InteractionId(await AuthorizeAsync(browser, app))}/context"));
            var options = await DataAsync(await browser.GetAsync($"/ui-api/session/login-options?applicationCode={app.Code}"));
            foreach (var told in new[] { context, options })
                Assert.Equal((isExternal, isExternal), (told.GetProperty("isExternal").GetBoolean(), told.GetProperty("inTesting").GetBoolean()));
        }
    }

    /// <summary>The service decides again by itself, whatever its callers checked.</summary>
    [Fact]
    public async Task Entering_IsDecidedWhereTheAccessIsGranted()
    {
        var closed = await RegisterExternalAsync(On, "InviteOnly");
        var open = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);

        Assert.Equal("ACCESS_DENIED", (await EnterAsync(person, closed)).ErrorCode);
        Assert.True((await EnterAsync(person, open)).IsSuccess);
        Assert.True((await EnterAsync(person, open)).IsSuccess);

        Assert.Equal((0, 1), (await PeopleAsync(closed), await PeopleAsync(open)));
        Assert.Equal(1, await InDatabaseAsync(On, db => db.AuditLogs.CountAsync(item => item.Action == "APPLICATION_JOINED" && item.UserId == person.Id)));
    }

    [RelationalFact]
    public async Task SimultaneousEntries_RespectTheLimit()
    {
        var app = await RegisterExternalAsync(hosts.SqlServer);
        var waiting = new List<(HttpClient Browser, string Interaction, Guid PersonId)>();
        for (var number = 0; number < 40; number++)
        {
            var person = await CreatePersonAsync(hosts.SqlServer);
            var browser = await SignedInAsync(person, app);
            waiting.Add((browser, InteractionId(await AuthorizeAsync(browser, app)), person.Id));
        }

        var outcomes = await Task.WhenAll(waiting.Select(async item => await OutcomeAsync(await CompleteAsync(item.Browser, item.Interaction, personId: item.PersonId))));

        Assert.Equal(25, outcomes.Count(outcome => outcome == "code"));
        Assert.Equal(15, outcomes.Count(outcome => outcome == LimitReached));
        Assert.Equal(25, await PeopleAsync(app));
        waiting.ForEach(item => item.Browser.Dispose());
    }

    // --- Steps ---------------------------------------------------------------------------------

    /// <summary>A browser with the session of another application, as single sign-on finds it.</summary>
    private async Task<HttpClient> SignedInElsewhereAsync(OrganizationPerson person)
    {
        var elsewhere = await CreateInternalAsync(On);
        await GiveAccessAsync(person, elsewhere);
        return await SignedInAsync(person, elsewhere);
    }

    private static async Task<HttpClient> SignedInAsync(OrganizationPerson person, ExternalApp app)
    {
        var browser = BrowserOf(app.Host);
        UseCsrf(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/login",
            new LoginRequest { Email = person.Email, Password = person.Password, ApplicationCode = app.Code })));
        return browser;
    }

    private static void UseCsrf(HttpClient browser, JsonElement session)
    {
        browser.DefaultRequestHeaders.Remove("X-AuthCenter-CSRF");
        browser.DefaultRequestHeaders.Add("X-AuthCenter-CSRF", session.GetProperty("csrfToken").GetString());
    }

    /// <summary>Where the browser is sent when the application asks for its person.</summary>
    private static async Task<string> AuthorizeAsync(HttpClient browser, ExternalApp app, string scope = "openid profile email", string? prompt = null, string? acr = null) =>
        (await AuthorizeWithVerifierAsync(browser, app, scope, prompt, acr)).Location;

    private static async Task<(string Location, string Verifier)> AuthorizeWithVerifierAsync(
        HttpClient browser, ExternalApp app, string scope = "openid profile email", string? prompt = null, string? acr = null)
    {
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var answer = await browser.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code", ["client_id"] = app.ClientId, ["redirect_uri"] = RedirectUri, ["scope"] = scope, ["state"] = "state", ["nonce"] = "nonce",
            ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))), ["code_challenge_method"] = "S256",
            ["prompt"] = prompt, ["acr_values"] = acr
        }));
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        return (answer.Headers.Location!.OriginalString, verifier);
    }

    private static string InteractionId(string location)
    {
        Assert.StartsWith("/login?interaction_id=", location);
        return QueryHelpers.ParseQuery(location[location.IndexOf('?')..])["interaction_id"].ToString();
    }

    /// <summary>What the application receives.</summary>
    private static Dictionary<string, StringValues> Answer(string location)
    {
        Assert.StartsWith(RedirectUri + "?", location);
        return QueryHelpers.ParseQuery(new Uri(location).Query);
    }

    private static async Task<Dictionary<string, StringValues>> AnswerAsync(HttpResponseMessage completed) =>
        Answer((await DataAsync(completed)).GetProperty("redirectUrl").GetString()!);

    private static async Task<JsonElement> DetailsAsync(HttpClient browser, string interaction) =>
        await DataAsync(await browser.GetAsync($"/oauth/interactions/{interaction}"));

    /// <summary>What the page sends: an acceptance names whom it asked, who is whoever is signed in unless told otherwise.</summary>
    private static async Task<HttpResponseMessage> CompleteAsync(HttpClient browser, string interaction, bool? consent = true, Guid? personId = null)
    {
        if (consent == true && personId is null && await browser.GetAsync($"/oauth/interactions/{interaction}") is { IsSuccessStatusCode: true } asked &&
            (await DataAsync(asked)).GetProperty("external") is { ValueKind: JsonValueKind.Object } external)
            personId = external.GetProperty("personId").GetGuid();
        var body = new Dictionary<string, object> { ["interactionId"] = interaction };
        if (consent is { } said)
            body["consent"] = said;
        if (personId is { } person)
            body["personId"] = person;
        return await CompleteAsync(browser, body);
    }

    private static async Task<HttpResponseMessage> CompleteAsync(HttpClient browser, Dictionary<string, object> body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/oauth/authorize/complete") { Content = JsonContent.Create(body) };
        request.Headers.Add("X-AuthCenter-UI", "1");
        return await browser.SendAsync(request);
    }

    /// <summary>"code", the error the application receives, or the code of the refusal.</summary>
    private static async Task<string?> OutcomeAsync(HttpResponseMessage completed)
    {
        Assert.True((int)completed.StatusCode < 500, await completed.Content.ReadAsStringAsync());
        if (!completed.IsSuccessStatusCode)
            return await ErrorCodeAsync(completed);
        var answer = Answer((await DataAsync(completed)).GetProperty("redirectUrl").GetString()!);
        return answer.ContainsKey("code") ? "code" : answer["error"].ToString();
    }

    private static async Task<JsonElement> ExchangeAsync(ExternalApp app, string? code, string verifier)
    {
        using var backend = app.Host.CreateClient();
        var response = await backend.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["client_id"] = app.ClientId, ["client_secret"] = app.Secret!, ["code"] = code!,
            ["redirect_uri"] = RedirectUri, ["code_verifier"] = verifier
        }));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<OperationResult> EnterAsync(OrganizationPerson person, ExternalApp app)
    {
        await using var scope = app.Host.Services.CreateAsyncScope();
        var client = await scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>().OAuthClients.Include(item => item.ApplicationSystem).SingleAsync(item => item.ClientId == app.ClientId);
        return await scope.ServiceProvider.GetRequiredService<ExternalApplicationEntry>().EnterAsync(person.Id, client, ["openid"], CancellationToken.None);
    }

    // --- Data ----------------------------------------------------------------------------------

    private static async Task WithdrawAsync(OrganizationPerson person, ExternalApp app) => await InDatabaseAsync(app.Host, async db =>
    {
        var access = await db.UserApplicationAccesses.SingleAsync(item => item.UserId == person.Id && item.ApplicationSystemId == app.Id);
        (access.IsActive, access.RevokedAt) = (false, DateTime.UtcNow);
        return await db.SaveChangesAsync();
    });

    private static async Task ChangeStatusAsync(ExternalApp app, OrganizationStatusChange change)
    {
        var organization = await OrganizationOfAsync(app, item => item.Id);
        await using var scope = app.Host.Services.CreateAsyncScope();
        Assert.True((await scope.ServiceProvider.GetRequiredService<OrganizationStatusChanges>().ApplyAsync(organization, change, null, "Test", null, CancellationToken.None)).IsSuccess);
    }

    private static Task<T> OrganizationOfAsync<T>(ExternalApp app, Func<Organization, T> select) => InDatabaseAsync(app.Host, async db =>
    {
        var id = await db.ApplicationSystems.Where(item => item.Id == app.Id).Select(item => item.OrganizationId).SingleAsync();
        return select(await db.Organizations.SingleAsync(item => item.Id == id));
    });

    private static Task<int> PeopleAsync(ExternalApp app) =>
        InDatabaseAsync(app.Host, db => db.UserApplicationAccesses.CountAsync(item => item.ApplicationSystemId == app.Id && item.IsActive));

    private static Task<string[]> ConsentedScopesAsync(OrganizationPerson person, ExternalApp app) => InDatabaseAsync(app.Host, async db =>
        JsonSerializer.Deserialize<string[]>(await db.OAuthConsentGrants.Where(item => item.UserId == person.Id && item.OAuthClient.ClientId == app.ClientId)
            .Select(item => item.ScopesJson).SingleOrDefaultAsync() ?? "[]")!);

    /// <summary>Nothing in the application that its organization could see, and no place taken.</summary>
    private static async Task AssertHasNothingAsync(OrganizationPerson person, ExternalApp app)
    {
        Assert.False(await InDatabaseAsync(app.Host, db => db.UserApplicationAccesses.AnyAsync(item => item.UserId == person.Id && item.ApplicationSystemId == app.Id)));
        Assert.False(await InDatabaseAsync(app.Host, db => db.UserRoles.AnyAsync(item => item.UserId == person.Id)));
        Assert.False(await InDatabaseAsync(app.Host, db => db.AuditLogs.AnyAsync(item => item.UserId == person.Id && item.OrganizationId != null)));
        Assert.Empty(await ConsentedScopesAsync(person, app));
    }
}

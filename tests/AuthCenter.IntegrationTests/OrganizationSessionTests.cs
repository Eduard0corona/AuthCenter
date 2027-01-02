using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using AuthCenter.Api.Authorization;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Contracts.Responses.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.InvitationSteps;
using static AuthCenter.IntegrationTests.OrganizationTestClients;
using static AuthCenter.IntegrationTests.OutsidePasswordSessionTests;
using ApiSchemes = AuthCenter.Api.Authorization.AuthenticationSchemes;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// Whoever runs the identity provider of an organization can open a session as any of its people. Such a
/// session opens that organization's applications and nothing else, and leaves nothing in the account.
/// </summary>
public sealed class OrganizationSessionTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string LoginRequired = "LOGIN_REQUIRED";
    private const string SecondFactorRequired = "ORGANIZATION_SECOND_FACTOR_REQUIRED";
    private const string MultiFactor = DomainConstants.AuthenticationContextClasses.MultiFactor;
    private const string PhishingResistant = DomainConstants.AuthenticationContextClasses.PhishingResistant;
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);

    /// <summary>Every route that such a session may call. Adding one here opens it to whoever runs the provider of an organization.</summary>
    private static readonly string[] Listed =
    [
        "OAuth.Authorize", "OAuth.AuthorizationResponsePage", "OAuth.AuthorizePost", "OAuth.BeginStepUp", "OAuth.CompleteAuthorization", "OAuth.ConfirmLogout", "OAuth.EndSession",
        "OAuth.EndSessionPost", "OAuth.GetInteraction", "OAuth.GetInteractionContext", "OAuth.GetPendingDestination", "OAuth.GetPendingLogout", "OAuth.KeepSession",
        "UiSession.AcceptInvitation", "UiSession.CompleteFederation", "UiSession.Current", "UiSession.DescribeInvitation", "UiSession.DiscoverFederation", "UiSession.ForcedChange",
        "UiSession.Join", "UiSession.Login", "UiSession.Logout", "UiSession.MagicLink", "UiSession.PasskeyComplete", "UiSession.PasskeyOptions", "UiSession.Register",
        "UiSession.StartFederation", "UiSession.VerifyMfa"
    ];

    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

    // --- Where it serves ------------------------------------------------------------------------

    [Fact]
    public async Task EveryEndpoint_RefusesAnOrganizationSession_UnlessItIsListed()
    {
        var endpoints = On.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        Assert.Equal(Listed.Order(StringComparer.Ordinal), endpoints.Where(IsMarked).Select(NameOf).Distinct().Order(StringComparer.Ordinal));

        var app = await RegisterExternalAsync(On);
        var (confined, ordinary) = (await CreatePersonAsync(On), await CreatePersonAsync(On));
        using var organizationSession = await SignedInAsync(confined, app);
        await ConfineAsync(confined, await OrganizationIdAsync(app));
        using var normalSession = await SignedInAsync(ordinary, app);
        // What changes anything is stopped here, once it knew who was asking: it must not end the session of the rest.
        normalSession.DefaultRequestHeaders.Remove("X-AuthCenter-CSRF");

        var routes = endpoints.Where(endpoint => !IsMarked(endpoint) && AsksForFirstPartySession(endpoint))
            .SelectMany(endpoint => endpoint.Metadata.GetRequiredMetadata<HttpMethodMetadata>().HttpMethods.Select(method => (Method: method, Path: PathOf(endpoint)))).ToList();
        var wrong = new List<string>();
        foreach (var (method, path) in routes)
        {
            if (await StatusOfAsync(organizationSession, method, path) is var refused and not HttpStatusCode.Unauthorized)
                wrong.Add($"{method} {path} answered {(int)refused} to the session of an organization");
            if (await StatusOfAsync(normalSession, method, path) is HttpStatusCode.Unauthorized)
                wrong.Add($"{method} {path} refused a normal session");
        }

        Assert.True(routes.Count > 200, $"Only {routes.Count} routes were found.");
        Assert.Empty(wrong);
        // It was alive all along.
        Assert.Equal(HttpStatusCode.OK, await StatusOfAsync(organizationSession, "GET", "/ui-api/session"));
    }

    [Fact]
    public async Task OrganizationSession_OpensItsApplication()
    {
        var app = await RegisterExternalAsync(On);
        var (_, browser) = await ConfinedAsync(app);
        using var signedIn = browser;

        // Asked for the first time, like anybody else.
        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, app)))))["code"].ToString());
        Assert.NotEmpty(Answer(await AuthorizeAsync(browser, app, prompt: "none"))["code"].ToString());
    }

    /// <summary>The portal, which it does not open, asks the page for a sign-in of their own instead of going round in circles.</summary>
    [Fact]
    public async Task Session_SaysWhetherAnOrganizationOpenedIt()
    {
        var app = await RegisterExternalAsync(On);
        var (person, browser) = await ConfinedAsync(app);
        using var signedIn = browser;

        var session = await DataAsync(await browser.GetAsync("/ui-api/session"));
        Assert.True(Is(session, "organizationOnly"));
        Assert.Equal([app.Code], session.GetProperty("user").GetProperty("applications").EnumerateArray().Select(code => code.GetString()));

        await LiftAsync(person);
        Assert.False(Is(await DataAsync(await browser.GetAsync("/ui-api/session")), "organizationOnly"));
    }

    [Theory]
    [InlineData("organization")]
    [InlineData("internal")]
    [InlineData("panel")]
    public async Task OrganizationSession_AsksAgainElsewhere(string target)
    {
        var (person, browser) = await ConfinedAsync(await RegisterExternalAsync(On));
        using var signedIn = browser;
        var elsewhere = target switch
        {
            "organization" => await RegisterExternalAsync(On),
            "internal" => await CreateInternalClientAsync(On),
            _ => await PanelApplicationAsync()
        };
        await GiveAccessAsync(person, elsewhere);

        await AssertAsksAgainAsync(browser, elsewhere);
    }

    /// <summary>What another application has of the person is not for whoever opened the session to know.</summary>
    [Fact]
    public async Task OrganizationSession_DoesNotTellWhereElseThePersonIs()
    {
        var (person, browser) = await ConfinedAsync(await RegisterExternalAsync(On));
        using var signedIn = browser;
        var (inside, outside, closed) = (await RegisterExternalAsync(On), await RegisterExternalAsync(On), await CreateInternalClientAsync(On));
        await GiveAccessAsync(person, inside);

        // Without access either: a denial would say so.
        foreach (var app in new[] { inside, outside, closed })
            await AssertAsksAgainAsync(browser, app);
        var answers = new List<(bool, bool, string)>();
        foreach (var app in new[] { inside, outside })
        {
            var details = await DetailsAsync(browser, InteractionId(await AuthorizeAsync(browser, app)));
            var external = details.GetProperty("external");
            answers.Add((Is(details, "requiresConsent"), Is(external, "isFirstEntry"), external.GetProperty("blockedCode").ToString()));
        }
        Assert.Equal(answers[0], answers[1]);
    }

    [Fact]
    public async Task OrganizationSession_AsksAgainElsewhere_BySaml()
    {
        var (person, browser) = await ConfinedAsync(await RegisterExternalAsync(On));
        using var signedIn = browser;
        var app = await CreateInternalAsync(On);
        await GiveAccessAsync(person, app);
        var entityId = await RegisterSamlAsync(app);

        Assert.Equal(NoPassive, await StatusAsync(await browser.GetAsync(SignInRequest(entityId, passive: true))));
        var start = (await browser.GetAsync(SignInRequest(entityId))).Headers.Location!.OriginalString;
        Assert.StartsWith("/login?saml_interaction=", start);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsync($"/saml/idp/interactions/{start["/login?saml_interaction=".Length..]}/complete", null)).StatusCode);

        await LiftAsync(person);
        Assert.EndsWith(":Success", await StatusAsync(await browser.GetAsync(SignInRequest(entityId, passive: true))));
    }

    // --- What it carries ------------------------------------------------------------------------

    [Fact]
    public async Task OrganizationSession_StaysConfined_AfterTotp()
    {
        var app = await RegisterExternalAsync(On);
        var (person, browser) = await ConfinedAsync(app);
        using var signedIn = browser;
        var elsewhere = await CreateInternalClientAsync(On);
        await GiveAccessAsync(person, elsewhere);
        var secret = await EnableTotpAsync(On, person);
        var before = await SessionOfAsync(person);
        var interaction = InteractionId(await AuthorizeAsync(browser, app));

        var stepUp = await DataAsync(await browser.PostAsync($"/oauth/interactions/{interaction}/step-up", null));
        Assert.True(Is(stepUp, "requiresMfa"));
        UseCsrf(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/mfa", new VerifyMfaRequest
        {
            MfaPendingToken = Text(stepUp, "mfaPendingToken"), TotpCode = TestTotp.Code(secret), TrustDevice = true
        })));

        var after = await SessionOfAsync(person);
        Assert.Equal((before.Id, before.OrganizationId, (int)AuthenticationAssuranceLevel.Mfa), (after.Id, after.OrganizationId, after.AssuranceLevel));
        Assert.NotNull(after.OrganizationId);
        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, interaction)))["code"].ToString());
        await AssertAsksAgainAsync(browser, elsewhere);
        // A trusted device would skip the second factor of the person's own sign-ins for a month.
        Assert.False(await InDatabaseAsync(On, db => db.UserTrustedDevices.AnyAsync(device => device.UserId == person.Id)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(MultiFactor)]
    [InlineData(PhishingResistant)]
    public async Task OrganizationSession_WithoutSecondFactor_EnrollsNothing(string? acr)
    {
        var app = await RegisterExternalAsync(On);
        var (person, browser) = await ConfinedAsync(app);
        using var signedIn = browser;
        if (acr is null)
            await ConfigureAsync(app, settings => settings.RequireMfa = true);
        var interaction = InteractionId(await AuthorizeAsync(browser, app, acr: acr));

        await AssertRefusedAsync(await browser.PostAsync($"/oauth/interactions/{interaction}/step-up", null), HttpStatusCode.BadRequest, SecondFactorRequired);

        await AssertEnrolledNothingAsync(person);
    }

    /// <summary>What the answer of the provider ends in, as <see cref="OrganizationSignInTests"/> goes through with a browser.</summary>
    [Fact]
    public async Task SignInByAnOrganization_IsConfinedFromTheStart()
    {
        var app = await RegisterExternalAsync(On);
        var organization = await OrganizationIdAsync(app);
        var person = await CreatePersonAsync(On);

        var before = DateTime.UtcNow;
        Assert.True((await FederatedAsync(person, app.Code, organization)).IsSuccess);

        var session = await SessionOfAsync(person);
        Assert.Equal((organization, "fed"), (session.OrganizationId, session.AuthenticationMethods));
        AssertEndsADayAfter((before, DateTime.UtcNow), session);

        // The second factor comes later, and with it a session of the same organization.
        var secret = await EnableTotpAsync(On, person);
        before = DateTime.UtcNow;
        var pending = await FederatedAsync(person, app.Code, organization);
        var after = DateTime.UtcNow;
        Assert.Equal("MFA_REQUIRED", pending.ErrorCode);
        using var browser = BrowserOf(On);
        await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/mfa", new VerifyMfaRequest { MfaPendingToken = pending.Message, TotpCode = TestTotp.Code(secret) }));
        session = await InDatabaseAsync(On, db => db.RefreshTokens.AsNoTracking().OrderByDescending(item => item.CreatedAt).FirstAsync(item => item.UserId == person.Id));
        Assert.Equal((organization, "fed otp mfa"), (session.OrganizationId, session.AuthenticationMethods));
        // The day began when the provider answered, not when the code was written.
        AssertEndsADayAfter((before, after), session);
    }

    [Fact]
    public async Task SignInByAnOrganization_EnrollsNothing()
    {
        var app = await RegisterExternalAsync(On);
        await ConfigureAsync(app, settings => settings.RequireMfa = true);
        var person = await CreatePersonAsync(On);

        Assert.Equal(SecondFactorRequired, (await FederatedAsync(person, app.Code, await OrganizationIdAsync(app))).ErrorCode);

        await AssertEnrolledNothingAsync(person);
    }

    [Fact]
    public async Task SignInByAnOrganization_OpensNoSessionElsewhere()
    {
        var organization = await OrganizationIdAsync(await RegisterExternalAsync(On));
        var person = await CreatePersonAsync(On);
        var (another, ours) = (await RegisterExternalAsync(On), await CreateInternalAsync(On));
        await GiveAccessAsync(person, another);
        await GiveAccessAsync(person, ours);

        // The panel would offer to join, and the acceptance would be the person's from then on.
        foreach (var code in new[] { another.Code, ours.Code, DomainConstants.SystemCodes.Organizations })
            Assert.Equal("ACCESS_DENIED", (await FederatedAsync(person, code, organization)).ErrorCode);

        Assert.False(await InDatabaseAsync(On, db => db.RefreshTokens.AnyAsync(item => item.UserId == person.Id)));
    }

    /// <summary>Whatever the steps before let through: what writes the session looks for itself.</summary>
    [Fact]
    public async Task SessionOfAnOrganization_IsNeverWrittenElsewhere()
    {
        var app = await RegisterExternalAsync(On);
        var organization = await OrganizationIdAsync(app);
        var person = await CreatePersonAsync(On);
        var (another, ours, panel) = (await RegisterExternalAsync(On), await CreateInternalAsync(On), await PanelApplicationAsync());
        await GiveAccessAsync(person, another);
        await GiveAccessAsync(person, ours);
        await using var scope = On.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<SignInChannel>().IsHostedLogin = true;
        var user = await UserAsync(On, person.Email);
        // They had accepted to join the panel, which this must not turn into access.
        await scope.ServiceProvider.GetRequiredService<IApplicationJoinService>().AcceptInvitedAsync(
            person.Id, await InDatabaseAsync(On, db => db.ApplicationSystems.AsNoTracking().SingleAsync(item => item.Id == panel.Id)));
        Task<OperationResult<AuthResponse>> IssueAsync(ExternalApp target) => scope.ServiceProvider.GetRequiredService<IAuthenticationSessionIssuer>().IssueAsync(
            user, target.Id, target.Code, null, null, authentication: ByOrganization(organization));

        foreach (var target in new[] { another, ours, panel })
            Assert.Equal("ACCESS_DENIED", (await IssueAsync(target)).ErrorCode);

        Assert.False(await InDatabaseAsync(On, db => db.RefreshTokens.AnyAsync(item => item.UserId == person.Id)));
        Assert.False(await HasPanelAsync(On, person.Id));
        Assert.True((await IssueAsync(app)).IsSuccess);
    }

    /// <summary>Another day for whoever forgot the end would be a day that no provider vouched for.</summary>
    [Fact]
    public async Task SessionOfAnOrganization_IsNotWritten_WithoutItsEnd()
    {
        var app = await RegisterExternalAsync(On);
        var organization = await OrganizationIdAsync(app);
        var (person, withSecondFactor) = (await CreatePersonAsync(On), await CreatePersonAsync(On));
        await EnableTotpAsync(On, withSecondFactor);
        var unended = AuthenticationContext.Federated with { OrganizationId = organization };

        foreach (var who in new[] { person, withSecondFactor })
        {
            await using var scope = On.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<SignInChannel>().IsHostedLogin = true;
            await Assert.ThrowsAnyAsync<ArgumentException>(() => scope.ServiceProvider.GetRequiredService<IAuthService>().CompleteFederatedSignInAsync(who.Id, app.Code, unended, null, null));
            Assert.False(await InDatabaseAsync(On, db => db.RefreshTokens.AnyAsync(item => item.UserId == who.Id)));
        }
    }

    [Fact]
    public async Task NormalSignIn_LiftsIt_AndOrganizationSignInPutsIt()
    {
        var app = await RegisterExternalAsync(On);
        var (person, browser) = await ConfinedAsync(app);
        using var signedIn = browser;
        var elsewhere = await CreateInternalClientAsync(On);
        await GiveAccessAsync(person, elsewhere);
        var confined = await SessionOfAsync(person);

        UseCsrf(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(person, app))));

        var lifted = await SessionOfAsync(person);
        Assert.Equal((confined.Id, null), (lifted.Id, lifted.OrganizationId));
        Assert.True(lifted.ExpiresAt > lifted.AuthenticatedAt!.Value + Day);
        Assert.Equal(HttpStatusCode.OK, await StatusOfAsync(browser, "GET", "/api/auth/sessions"));
        Assert.NotEmpty(Answer(await AuthorizeAsync(browser, elsewhere, prompt: "none"))["code"].ToString());

        var answered = await SignInByOrganizationAsync(browser, person, app);

        var back = await SessionOfAsync(person);
        Assert.Equal((confined.Id, confined.OrganizationId), (back.Id, back.OrganizationId));
        AssertEndsADayAfter(answered, back);
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusOfAsync(browser, "GET", "/api/auth/sessions"));
        await AssertAsksAgainAsync(browser, elsewhere);
    }

    [Fact]
    public async Task OrganizationSession_LastsADay()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = BrowserOf(On);
        var answered = await SignInByOrganizationAsync(browser, person, app);
        var session = await SessionOfAsync(person);
        AssertEndsADayAfter(answered, session);

        var tokens = await EnterAndExchangeAsync(browser, app);

        Assert.Equal((session.ExpiresAt, (DateTime?)session.ExpiresAt), await GrantExpiryAsync(person));
        var renewed = JsonDocument.Parse(await (await RefreshAsync(app, tokens)).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal((session.ExpiresAt, (DateTime?)session.ExpiresAt), await GrantExpiryAsync(person));

        await PassAsync(person, TimeSpan.FromHours(25));
        Assert.Equal("invalid_grant", await TokenErrorAsync(await RefreshAsync(app, renewed)));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusOfAsync(browser, "GET", "/ui-api/session"));
    }

    /// <summary>The day is how long it takes to notice that the provider no longer vouches for somebody: only the provider starts another.</summary>
    [Fact]
    public async Task SecondFactor_DoesNotLengthenTheDay_AndAnotherAnswerOfTheProviderDoes()
    {
        var app = await RegisterExternalAsync(On);
        var (person, browser) = await ConfinedAsync(app);
        using var signedIn = browser;
        var secret = await EnableTotpAsync(On, person);
        await PassAsync(person, TimeSpan.FromHours(20));
        var end = (await SessionOfAsync(person)).ExpiresAt;
        var (location, verifier) = await AuthorizeWithVerifierAsync(browser, app, "openid profile email offline_access");
        var interaction = InteractionId(location);

        var stepUp = await DataAsync(await browser.PostAsync($"/oauth/interactions/{interaction}/step-up", null));
        UseCsrf(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/mfa", new VerifyMfaRequest { MfaPendingToken = Text(stepUp, "mfaPendingToken"), TotpCode = TestTotp.Code(secret) })));
        await ExchangeAsync(app, (await AnswerAsync(await CompleteAsync(browser, interaction)))["code"], verifier);

        var session = await SessionOfAsync(person);
        Assert.Equal(((int)AuthenticationAssuranceLevel.Mfa, end), (session.AssuranceLevel, session.ExpiresAt));
        Assert.Equal((end, (DateTime?)end), await GrantExpiryAsync(person));

        var answered = await SignInByOrganizationAsync(browser, person, app, secret);

        var renewed = await SessionOfAsync(person);
        Assert.Equal(session.Id, renewed.Id);
        AssertEndsADayAfter(answered, renewed);
    }

    /// <summary>
    /// Nothing that the organization's provider says reaches this level. A passkey of the person is not added to
    /// what it said: it is a sign-in of their own, whoever had opened the session, so they are confined no more.
    /// </summary>
    [RelationalFact]
    public async Task PasskeyOfThePerson_IsTheirOwnSignIn_AndLiftsIt()
    {
        var host = hosts.SqlServer;
        var app = await RegisterExternalAsync(host);
        var (person, browser) = await ConfinedAsync(app);
        using var signedIn = browser;
        var elsewhere = await InternalAsync(host);
        await GiveAccessAsync(person, elsewhere);
        await AssertAsksAgainAsync(browser, elsewhere);
        using var passkey = new TestPasskey();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.True((await users.AddOrUpdatePasskeyAsync((await users.FindByIdAsync(person.Id.ToString()))!, passkey.ToStoredCredential())).Succeeded);
        }
        var confined = await SessionOfAsync(person, host);
        var interaction = InteractionId(await AuthorizeAsync(browser, app, acr: PhishingResistant));
        await AssertRefusedAsync(await browser.PostAsync($"/oauth/interactions/{interaction}/step-up", null), HttpStatusCode.BadRequest, "PASSKEY_REQUIRED");

        var options = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/passkey/options", new BeginPasskeyLoginRequest { ApplicationCode = app.Code, Email = person.Email }));
        UseCsrf(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/passkey/complete", new CompletePasskeyLoginRequest
        {
            InteractionId = Text(options, "interactionId"), CredentialJson = passkey.Assert(options.GetProperty("publicKey"), person.Id)
        })));

        var lifted = await SessionOfAsync(person, host);
        Assert.Equal((confined.Id, null, (int)AuthenticationAssuranceLevel.PhishingResistant), (lifted.Id, lifted.OrganizationId, lifted.AssuranceLevel));
        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, interaction)))["code"].ToString());
        // Signed in there too, where only their consent is missing.
        Assert.Equal("consent_required", Answer(await AuthorizeAsync(browser, elsewhere, prompt: "none"))["error"]);
    }

    // --- What it leaves -------------------------------------------------------------------------

    [Fact]
    public async Task OrganizationSession_CannotLink_NorAcceptForOthers()
    {
        using var company = await CompanyAsync(On);
        using var another = await CompanyAsync(On);
        var person = await CreatePersonAsync(On);
        var (own, foreign, team) = (await InviteAsync(company, person.Email), await InviteAsync(another, person.Email), await InviteToTeamAsync(company, person.Email));
        using var browser = await SignedInAsync(person, company.App);
        await ConfineAsync(person, company.Organization);

        await AssertRefusedAsync(await browser.PostAsJsonAsync("/ui-api/session/federation/start", new { providerId = Guid.NewGuid(), applicationCode = company.App.Code, link = true }),
            HttpStatusCode.BadRequest, "FEDERATION_LINK_REQUIRES_SESSION");
        foreach (var invitation in new[] { foreign, team })
        {
            Assert.False(Is(await OfferAsync(browser, invitation), "isSignedIn"));
            Assert.Equal(HttpStatusCode.Unauthorized, (await AcceptAsync(browser, invitation)).StatusCode);
        }
        await AssertNotInAsync(another, person.Id);
        Assert.Null(await RoleInTeamAsync(company, person.Id));

        Assert.True(Is(await OfferAsync(browser, own), "isSignedIn"));
        await DataAsync(await AcceptAsync(browser, own));
        await AssertInAsync(company, person.Id);
    }

    /// <summary>Confirming it is saying that the account is of whoever is there, which is not for the organization to say.</summary>
    [Fact]
    public async Task OrganizationSession_ConfirmsNoAddress()
    {
        using var company = await CompanyAsync(On, "Open");
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInAsync(person, company.App);
        await ConfineAsync(person, company.Organization);
        await ConfirmedAsync(false);
        var invitation = await InviteAsync(company, person.Email);

        await AssertRefusedAsync(await AcceptAsync(browser, invitation), HttpStatusCode.Unauthorized, LoginRequired);

        Assert.False((await UserAsync(On, person.Email)).EmailConfirmed);
        Assert.Null((await StoredAsync(company, invitation)).AcceptedAt);

        // Their own session does say it.
        await LiftAsync(person);
        await DataAsync(await AcceptAsync(browser, invitation));
        Assert.True((await UserAsync(On, person.Email)).EmailConfirmed);

        Task ConfirmedAsync(bool confirmed) => InDatabaseAsync(On, async db =>
        {
            (await db.Users.SingleAsync(user => user.Id == person.Id)).EmailConfirmed = confirmed;
            return await db.SaveChangesAsync();
        });
    }

    /// <summary>To find the provider of an address, the directory only answers about whoever is signed in.</summary>
    [Fact]
    public async Task OrganizationSession_DoesNotAskTheDirectoryAboutThePerson()
    {
        var app = await CreateInternalAsync(On);
        var (person, browser) = await ConfinedAsync(await RegisterExternalAsync(On));
        using var signedIn = browser;
        await InDatabaseAsync(On, db =>
        {
            var name = $"Group {Guid.NewGuid():N}";
            var group = new DirectoryGroup { Id = Guid.NewGuid(), Name = name, NormalizedName = name.ToUpperInvariant(), IsActive = true, CreatedAt = DateTime.UtcNow };
            var provider = new FederationProvider { Id = Guid.NewGuid(), ApplicationSystemId = app.Id, Name = name, Protocol = FederationProtocol.Oidc, Issuer = "https://idp.example.test", CreatedAt = DateTime.UtcNow };
            db.AddRange(group, provider, new UserGroupMembership { GroupId = group.Id, UserId = person.Id, CreatedAt = DateTime.UtcNow },
                new FederationRoutingRule { Id = Guid.NewGuid(), FederationProviderId = provider.Id, Priority = 1, DirectoryGroupId = group.Id, IsActive = true });
            return db.SaveChangesAsync();
        });
        async Task<bool> IsFederatedAsync() => Is(await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/federation/discover", new { person.Email, applicationCode = app.Code })), "federated");

        Assert.False(await IsFederatedAsync());
        await LiftAsync(person);
        Assert.True(await IsFederatedAsync());
    }

    // --- Model ----------------------------------------------------------------------------------

    [RelationalFact]
    public async Task AnOrganization_HasOneLiveConnection_AndOneBeingPrepared()
    {
        var app = await RegisterExternalAsync(hosts.SqlServer);
        var organization = await OrganizationIdAsync(app);
        OrganizationSignOnConnection Connection(bool isLive) => new()
        {
            Id = Guid.NewGuid(), OrganizationId = organization, IsLive = isLive, Protocol = FederationProtocol.Oidc, Issuer = "https://idp.example.test", CreatedAt = DateTime.UtcNow
        };
        Assert.True(await InDatabaseAsync(hosts.SqlServer, db => db.ApplicationRegistrationSettings.Where(item => item.ApplicationSystemId == app.Id).Select(item => item.AdmitsOrganizationPeople).SingleAsync()));
        await ConfigureAsync(app, settings => settings.AdmitsOrganizationPeople = false);

        await InDatabaseAsync(hosts.SqlServer, db =>
        {
            db.AddRange(new OrganizationSignOn { OrganizationId = organization, CreatedAt = DateTime.UtcNow }, Connection(true), Connection(false));
            return db.SaveChangesAsync();
        });

        foreach (var isLive in new[] { true, false })
            await Assert.ThrowsAsync<DbUpdateException>(() => InDatabaseAsync(hosts.SqlServer, db => { db.Add(Connection(isLive)); return db.SaveChangesAsync(); }));
        Assert.False(await InDatabaseAsync(hosts.SqlServer, db => db.ApplicationRegistrationSettings.Where(item => item.ApplicationSystemId == app.Id).Select(item => item.AdmitsOrganizationPeople).SingleAsync()));
    }

    // --- Steps ----------------------------------------------------------------------------------

    /// <summary>Somebody whose open session was opened by the organization of the application.</summary>
    private async Task<(OrganizationPerson Person, HttpClient Browser)> ConfinedAsync(ExternalApp app)
    {
        var person = await CreatePersonAsync(app.Host);
        var browser = await SignedInAsync(person, app);
        await ConfineAsync(person, await OrganizationIdAsync(app), app.Host);
        return (person, browser);
    }

    /// <summary>Marks the open session of the person as if the organization's provider had opened it.</summary>
    private Task ConfineAsync(OrganizationPerson person, Guid? organizationId, WebApplicationFactory<Program>? host = null) => InDatabaseAsync(host ?? On, async db =>
    {
        var session = await db.RefreshTokens.SingleAsync(item => item.UserId == person.Id && item.OAuthClientId == null && item.RevokedAt == null);
        session.OrganizationId = organizationId;
        if (organizationId is not null)
            session.ExpiresAt = session.AuthenticatedAt!.Value + Day;
        return await db.SaveChangesAsync();
    });

    private Task LiftAsync(OrganizationPerson person) => ConfineAsync(person, null);

    private static Task<Guid> OrganizationIdAsync(ExternalApp app) => OrganizationOfAsync(app, organization => organization.Id);

    private Task<RefreshToken> SessionOfAsync(OrganizationPerson person, WebApplicationFactory<Program>? host = null) => InDatabaseAsync(host ?? On, db =>
        db.RefreshTokens.AsNoTracking().SingleAsync(item => item.UserId == person.Id && item.OAuthClientId == null && item.RevokedAt == null));

    /// <summary>When the live grant of an application ends, by both of its dates.</summary>
    private Task<(DateTime, DateTime?)> GrantExpiryAsync(OrganizationPerson person) => InDatabaseAsync(On, async db =>
    {
        var grant = await db.RefreshTokens.AsNoTracking().SingleAsync(item => item.UserId == person.Id && item.OAuthClientId != null && item.RevokedAt == null);
        return (grant.ExpiresAt, grant.AbsoluteExpiresAt);
    });

    private Task PassAsync(OrganizationPerson person, TimeSpan time) => InDatabaseAsync(On, async db =>
    {
        foreach (var token in await db.RefreshTokens.Where(item => item.UserId == person.Id).ToListAsync())
            (token.ExpiresAt, token.AbsoluteExpiresAt, token.AuthenticatedAt) = (token.ExpiresAt - time, token.AbsoluteExpiresAt - time, token.AuthenticatedAt - time);
        return await db.SaveChangesAsync();
    });

    /// <summary>What the answer of the organization's provider ends in, without a browser.</summary>
    private async Task<OperationResult<AuthResponse>> FederatedAsync(OrganizationPerson person, string code, Guid organizationId)
    {
        await using var scope = On.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<SignInChannel>().IsHostedLogin = true;
        return await scope.ServiceProvider.GetRequiredService<IAuthService>().CompleteFederatedSignInAsync(
            person.Id, code, ByOrganization(organizationId), null, null);
    }

    /// <summary>What the provider proved, now.</summary>
    private static AuthenticationContext ByOrganization(Guid organizationId) =>
        AuthenticationContext.Federated with { OrganizationId = organizationId, OrganizationSessionEndsAt = DateTime.UtcNow + Day };

    /// <summary>
    /// The same in this browser, which finishes with a second factor of the person. Gives between when and when
    /// the provider answered.
    /// </summary>
    private async Task<(DateTime From, DateTime To)> SignInByOrganizationAsync(HttpClient browser, OrganizationPerson person, ExternalApp app, string? secret = null)
    {
        secret ??= await EnableTotpAsync(On, person);
        var organization = await OrganizationIdAsync(app);
        var before = DateTime.UtcNow;
        var pending = await FederatedAsync(person, app.Code, organization);
        var after = DateTime.UtcNow;
        Assert.Equal("MFA_REQUIRED", pending.ErrorCode);
        UseCsrf(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/mfa", new VerifyMfaRequest { MfaPendingToken = pending.Message, TotpCode = TestTotp.Code(secret) })));
        return (before, after);
    }

    /// <param name="answered">Between when and when the provider answered.</param>
    private static void AssertEndsADayAfter((DateTime From, DateTime To) answered, RefreshToken session) =>
        Assert.InRange(session.ExpiresAt, answered.From + Day, answered.To + Day);

    private static async Task AssertAsksAgainAsync(HttpClient browser, ExternalApp app)
    {
        Assert.Equal("login_required", Answer(await AuthorizeAsync(browser, app, prompt: "none"))["error"]);
        var interaction = InteractionId(await AuthorizeAsync(browser, app));
        Assert.True(Is(await DetailsAsync(browser, interaction), "requiresReauthentication"));
        Assert.Equal(LoginRequired, await ErrorCodeAsync(await CompleteAsync(browser, interaction)));
        Assert.Equal(LoginRequired, await ErrorCodeAsync(await browser.PostAsync($"/oauth/interactions/{interaction}/step-up", null)));
    }

    private async Task AssertEnrolledNothingAsync(OrganizationPerson person) => await InDatabaseAsync(On, async db =>
    {
        Assert.False(await db.UserMfaCredentials.AnyAsync(item => item.UserId == person.Id));
        Assert.DoesNotContain(await db.TransientStates.AsNoTracking().ToListAsync(), state => state.Value?.Contains(person.Id.ToString(), StringComparison.OrdinalIgnoreCase) == true);
        return true;
    });

    /// <summary>The panel, with a client to ask for its people as any application does.</summary>
    private Task<ExternalApp> PanelApplicationAsync() => InDatabaseAsync(On, async db =>
    {
        var panel = await db.ApplicationSystems.Where(item => item.Code == DomainConstants.SystemCodes.Organizations).Select(item => item.Id).SingleAsync();
        var client = new OAuthClient
        {
            Id = Guid.NewGuid(), ApplicationSystemId = panel, ClientId = $"client-{Guid.NewGuid():N}", DisplayName = "Panel", ClientType = OAuthClientType.Public,
            GrantTypesJson = """["authorization_code"]""", AllowedScopesJson = """["openid","profile","email"]""", RedirectUrisJson = $"""["{RedirectUri}"]""",
            LoginUrl = "/login", RequirePkce = true, AutoConsent = true, IsActive = true, CreatedAt = DateTime.UtcNow
        };
        db.OAuthClients.Add(client);
        await db.SaveChangesAsync();
        return new ExternalApp(panel, DomainConstants.SystemCodes.Organizations, client.ClientId, null, On);
    });

    // --- Routes ---------------------------------------------------------------------------------

    private static bool IsMarked(Endpoint endpoint) => endpoint.Metadata.GetMetadata<AllowsOrganizationSessionAttribute>() is not null;

    private static string NameOf(Endpoint endpoint) =>
        endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is { } action ? $"{action.ControllerName}.{action.ActionName}" : endpoint.DisplayName!;

    /// <summary>All but those for the tokens of applications, which carry no session of the browser.</summary>
    private static bool AsksForFirstPartySession(Endpoint endpoint) =>
        endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null &&
        endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>() is { Count: > 0 } demands && demands.All(demand => demand.AuthenticationSchemes != ApiSchemes.OAuthBearer);

    private static string PathOf(RouteEndpoint endpoint) => "/" + Regex.Replace(endpoint.RoutePattern.RawText!.TrimStart('/'), "{([^}]+)}",
        parameter => parameter.Groups[1].Value.Contains(":int", StringComparison.Ordinal) || parameter.Groups[1].Value.Contains(":long", StringComparison.Ordinal) ? "1" : Guid.NewGuid().ToString());

    private static async Task<HttpStatusCode> StatusOfAsync(HttpClient browser, string method, string path)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await browser.SendAsync(request);
        return response.StatusCode;
    }
}

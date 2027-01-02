using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Federation;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.InvitationSteps;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// The people of an organization enter its applications with its identity provider. Whoever runs that provider
/// can say that anybody came: what they get with it ends in those applications, and in the people of its domains.
/// </summary>
public sealed class OrganizationSignInTests(OrganizationSignOnHosts hosts) : IClassFixture<OrganizationSignOnHosts>
{
    private const string Denied = "ACCESS_DENIED";
    private const string NotAllowed = "ORGANIZATION_EMAIL_NOT_ALLOWED";
    private const string Unavailable = "FEDERATION_PROVIDER_NOT_FOUND";
    private const string MultiFactor = DomainConstants.AuthenticationContextClasses.MultiFactor;
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);

    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

    /// <summary>An organization with a verified domain whose provider is on, and an application of it.</summary>
    internal sealed record Employer(ExternalApp App, Guid Organization, string Name, string Domain, Guid Connection, FakeOidcProvider Oidc, FakeSamlProvider? Saml)
    {
        public string Email { get; } = $"ana@{Domain}";
    }

    // --- Who comes in ---------------------------------------------------------------------------

    [Theory]
    [InlineData("Oidc")]
    [InlineData("Saml2")]
    public async Task NewPerson_EntersAfterAccepting(string protocol)
    {
        var acme = await EmployerAsync(protocol: protocol);
        var subject = NewSubject();
        using var browser = BrowserOf(On);
        var (location, verifier) = await AuthorizeWithVerifierAsync(browser, acme.App, "openid profile email offline_access");
        var interaction = InteractionId(location);
        var start = await StartAsync(browser, acme, interaction);
        var before = DateTime.UtcNow;
        var callback = await AnswerAsync(acme, start, new FakeUpstreamUser(subject, acme.Email, "Ana Ruiz"));
        var after = DateTime.UtcNow;

        UseCsrf(browser, await DataAsync(await FinishAsync(browser, callback, interaction)));

        var user = await UserAsync(On, acme.Email);
        Assert.Equal((true, false, false, null), (user.EmailConfirmed, user.IsExternalUser, user.HasLocalPassword, user.PasswordHash));
        Assert.Equal(acme.Saml is null ? "Ana Ruiz" : "SAML User", user.FullName);
        var session = await SessionOfAsync(user.Id);
        Assert.Equal((acme.Organization, "fed", (int)AuthenticationAssuranceLevel.Password), (session.OrganizationId, session.AuthenticationMethods, session.AssuranceLevel));
        // The day began when the provider answered, not when the browser came to collect it.
        Assert.InRange(session.ExpiresAt, before + Day, after + Day);
        var link = await LinkAsync(acme, user.Id);
        Assert.Equal(OrganizationSignOnIdentities.SubjectKey(acme.Saml?.EntityId ?? acme.Oidc.Issuer, subject), link.ProviderUserId);
        Assert.Equal((acme.Email, true), (link.Email, link.IsActive));
        Assert.False(await HasAccessAsync(acme.App, user.Id));

        var tokens = await ExchangeAsync(acme.App, (await ExternalApplicationSteps.AnswerAsync(await CompleteAsync(browser, interaction)))["code"], verifier);

        Assert.True(await HasAccessAsync(acme.App, user.Id));
        Assert.Equal(session.Id, SessionOf(tokens));
        Assert.Equal(session.ExpiresAt, await InDatabaseAsync(On, db => db.RefreshTokens.Where(item => item.UserId == user.Id && item.OAuthClientId != null).Select(item => item.AbsoluteExpiresAt).SingleAsync()));
        // The account is new: nobody had another way in to hear of this one.
        Assert.Empty(await MailsAsync(On, acme.Email));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/auth/sessions")).StatusCode);
    }

    [Fact]
    public async Task ExistingPerson_IsLinked_AndTold()
    {
        var acme = await EmployerAsync();
        var person = await PersonAsync(acme.Email);
        var ana = new FakeUpstreamUser(NewSubject(), acme.Email, "Somebody Else");

        await EnteredAsync(acme, ana);

        Assert.Equal((person.Id, person.FullName, true), await InDatabaseAsync(On, db =>
            db.Users.Where(user => user.Email == acme.Email).Select(user => new ValueTuple<Guid, string, bool>(user.Id, user.FullName, user.HasLocalPassword)).SingleAsync()));
        Assert.Equal(acme.Organization, (await SessionOfAsync(person.Id)).OrganizationId);
        var notice = Assert.Single(await MailsAsync(On, acme.Email));
        Assert.Equal("security-notice", notice.Kind);
        Assert.Contains(acme.Name, notice.Secret);

        await EnteredAsync(acme, ana);

        Assert.Single(await MailsAsync(On, acme.Email));
        Assert.Equal(person.Id, (await LinkAsync(acme, person.Id)).UserId);
    }

    /// <summary>Anybody could have created it with that address, and be waiting for its owner.</summary>
    [Fact]
    public async Task UnconfirmedAccount_IsNotLinked()
    {
        var acme = await EmployerAsync();
        var person = await PersonAsync(acme.Email, confirmed: false);

        await AssertRefusedAsync(acme, new FakeUpstreamUser(NewSubject(), acme.Email), "ACCOUNT_LINKING_REQUIRED");

        Assert.False((await UserAsync(On, acme.Email)).EmailConfirmed);
        await AssertHasNothingAsync(acme, person.Id);
    }

    [Theory]
    [InlineData("Ana@MX.{0}", null, null)]
    [InlineData("ana@{0}", "ana", null)]
    [InlineData(null, "ana@{0}", null)]
    [InlineData("ana@falso{0}", null, NotAllowed)]
    [InlineData("ana@{0}.evil.example", null, NotAllowed)]
    [InlineData("ana@example.com", "ana@{0}", NotAllowed)]
    [InlineData(null, "ana", "ORGANIZATION_EMAIL_MISSING")]
    public async Task Email_Counts(string? email, string? userName, string? refusal)
    {
        var acme = await EmployerAsync();
        string? Of(string? template) => template is null ? null : string.Format(template, template.Contains("MX") ? acme.Domain.ToUpperInvariant() : acme.Domain);
        // What the provider says of having verified it is not what counts.
        var user = new FakeUpstreamUser(NewSubject(), Of(email), EmailVerified: false, PreferredUserName: Of(userName));

        if (refusal is null)
        {
            await EnteredAsync(acme, user);
            Assert.True((await UserAsync(On, (user.Email ?? user.PreferredUserName)!)).EmailConfirmed);
            return;
        }
        await AssertRefusedAsync(acme, user, refusal);
        Assert.False(await InDatabaseAsync(On, db => db.ExternalIdentityProviders.AnyAsync(item => item.Provider == OrganizationSignOnIdentities.ProviderKey(acme.Organization))));
        if (user.Email is not null)
            Assert.False(await InDatabaseAsync(On, db => db.Users.AnyAsync(item => item.Email == user.Email)));
    }

    [Fact]
    public async Task LinkedPerson_WithAnEmailThatNoLongerCounts_IsRefused()
    {
        var acme = await EmployerAsync();
        var subject = NewSubject();
        await EnteredAsync(acme, new FakeUpstreamUser(subject, acme.Email));
        var ana = await UserAsync(On, acme.Email);

        await AssertRefusedAsync(acme, new FakeUpstreamUser(subject, $"ana-{Guid.NewGuid():N}@gmail.example"), NotAllowed);

        // It is what the provider says that counts, and not the address that the person gave their account since.
        var personal = $"ana-{Guid.NewGuid():N}@personal.example";
        await InDatabaseAsync(On, async db =>
        {
            var account = await db.Users.SingleAsync(user => user.Id == ana.Id);
            (account.Email, account.NormalizedEmail, account.UserName, account.NormalizedUserName) = (personal, personal.ToUpperInvariant(), personal, personal.ToUpperInvariant());
            return await db.SaveChangesAsync();
        });
        await EnteredAsync(acme, new FakeUpstreamUser(subject, acme.Email));
        Assert.Equal(acme.Organization, (await SessionOfAsync(ana.Id)).OrganizationId);
        Assert.False(await InDatabaseAsync(On, db => db.Users.AnyAsync(user => user.Email == acme.Email)));
    }

    [Theory]
    [InlineData("Open")]
    [InlineData("InviteOnly")]
    public async Task WithdrawnPerson_DoesNotComeBack(string entry)
    {
        var acme = await EmployerAsync(entry);
        var person = await PersonAsync(acme.Email);
        await GiveAccessAsync(person, acme.App, active: false);

        await AssertRefusedAsync(acme, new FakeUpstreamUser(NewSubject(), acme.Email), Denied);

        Assert.False(await HasAccessAsync(acme.App, person.Id));
        Assert.False(await InDatabaseAsync(On, db => db.RefreshTokens.AnyAsync(item => item.UserId == person.Id)));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    public async Task InviteOnly_FollowsItsSwitch(bool admits, bool isInvited, bool enters)
    {
        foreach (var hasAccount in new[] { true, false })
        {
            var acme = await EmployerAsync("InviteOnly");
            await ConfigureAsync(acme.App, settings => settings.AdmitsOrganizationPeople = admits);
            if (hasAccount)
                await PersonAsync(acme.Email);
            var role = await AddRoleAsync(acme.App);
            if (isInvited)
                await InviteAsync(acme, acme.Email, role);
            var ana = new FakeUpstreamUser(NewSubject(), acme.Email);
            if (!enters)
            {
                await AssertRefusedAsync(acme, ana, Denied);
                Assert.Equal(hasAccount, await InDatabaseAsync(On, db => db.Users.AnyAsync(user => user.Email == acme.Email)));
                continue;
            }

            using var browser = await EnteredAsync(acme, ana);

            Assert.NotEmpty((await ExternalApplicationSteps.AnswerAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, acme.App)))))["code"].ToString());
            var user = await UserAsync(On, acme.Email);
            Assert.True(await HasAccessAsync(acme.App, user.Id));
            // Only whoever was invited comes in as that.
            Assert.Equal(isInvited, await InDatabaseAsync(On, db => db.UserRoles.AnyAsync(held => held.UserId == user.Id && held.RoleId == role)));
            Assert.Equal(isInvited ? 1 : 0, await InDatabaseAsync(On, db => db.OrganizationInvitations.CountAsync(item => item.OrganizationId == acme.Organization && item.AcceptedByUserId == user.Id)));
        }
    }

    /// <summary>The switch only says whether the people of the organization skip the invitation: here nobody needs one.</summary>
    [Fact]
    public async Task OpenApplication_TakesNewPeople_WhateverItsSwitch()
    {
        var acme = await EmployerAsync("Open");
        await ConfigureAsync(acme.App, settings => settings.AdmitsOrganizationPeople = false);

        using var browser = await EnteredAsync(acme, new FakeUpstreamUser(NewSubject(), acme.Email));

        Assert.NotEmpty((await ExternalApplicationSteps.AnswerAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, acme.App)))))["code"].ToString());
        Assert.True(await HasAccessAsync(acme.App, (await UserAsync(On, acme.Email)).Id));
    }

    /// <summary>The application says who enters it; the provider, who they are.</summary>
    [Fact]
    public async Task AllowedDomains_StillCount()
    {
        var acme = await EmployerAsync();
        await ConfigureAsync(acme.App, settings => settings.AllowedEmailDomains = $"mx.{acme.Domain}");

        await AssertRefusedAsync(acme, new FakeUpstreamUser(NewSubject(), acme.Email), Denied);
        Assert.False(await InDatabaseAsync(On, db => db.Users.AnyAsync(user => user.Email == acme.Email)));

        using var browser = await EnteredAsync(acme, new FakeUpstreamUser(NewSubject(), $"ana@mx.{acme.Domain}"));
        Assert.NotEmpty((await ExternalApplicationSteps.AnswerAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, acme.App)))))["code"].ToString());
    }

    [Fact]
    public async Task TestingLimit_StillCounts()
    {
        var acme = await EmployerAsync("InviteOnly");
        await FillAsync(acme.App, 25);

        using var browser = await EnteredAsync(acme, new FakeUpstreamUser(NewSubject(), acme.Email));
        var interaction = InteractionId(await AuthorizeAsync(browser, acme.App));

        Assert.Equal("APPLICATION_TEST_LIMIT_REACHED", Text((await DetailsAsync(browser, interaction)).GetProperty("external"), "blockedCode"));
        Assert.Equal("APPLICATION_TEST_LIMIT_REACHED", await ErrorCodeAsync(await CompleteAsync(browser, interaction)));
        Assert.False(await HasAccessAsync(acme.App, (await UserAsync(On, acme.Email)).Id));
    }

    // --- What it is worth -----------------------------------------------------------------------

    [Fact]
    public async Task SecondFactor_IsWhatTheOrganizationSays()
    {
        var (declares, silent) = (await EmployerAsync("InviteOnly", countsAsSecondFactor: true), await EmployerAsync("InviteOnly"));
        foreach (var acme in new[] { declares, silent })
        {
            var person = await PersonAsync(acme.Email);
            var secret = await EnableTotpAsync(On, person);
            using var browser = BrowserOf(On);
            var (location, verifier) = await AuthorizeWithVerifierAsync(browser, acme.App, acr: MultiFactor);
            var interaction = InteractionId(location);
            // What the answer says of it is not read either way.
            var user = new FakeUpstreamUser(NewSubject(), acme.Email, Amr: acme == silent ? ["mfa"] : null);

            var signedIn = await DataAsync(await FinishAsync(browser, await AnswerAsync(acme, await StartAsync(browser, acme, interaction), user), interaction));

            if (acme == silent)
            {
                Assert.True(Is(signedIn, "requiresMfa"));
                signedIn = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/mfa", new { mfaPendingToken = Text(signedIn, "mfaPendingToken"), totpCode = TestTotp.Code(secret) }));
            }
            UseCsrf(browser, signedIn);
            var session = await SessionOfAsync(person.Id);
            Assert.Equal((acme.Organization, acme == silent ? "fed otp mfa" : "fed mfa", (int)AuthenticationAssuranceLevel.Mfa), (session.OrganizationId, session.AuthenticationMethods, session.AssuranceLevel));
            var tokens = await ExchangeAsync(acme.App, (await ExternalApplicationSteps.AnswerAsync(await CompleteAsync(browser, interaction)))["code"], verifier);
            Assert.Equal(MultiFactor, new JwtSecurityTokenHandler().ReadJwtToken(Text(tokens, "id_token")).Claims.Single(claim => claim.Type == "acr").Value);
        }
    }

    [Fact]
    public async Task SameSubject_OfAnotherIssuer_IsAnotherPerson()
    {
        var acme = await EmployerAsync();
        var subject = NewSubject();
        await EnteredAsync(acme, new FakeUpstreamUser(subject, acme.Email));
        var ana = await UserAsync(On, acme.Email);

        var moved = await ReplaceProviderAsync(acme);
        await EnteredAsync(moved, new FakeUpstreamUser(subject, $"luis@{acme.Domain}"));

        var luis = await UserAsync(On, $"luis@{acme.Domain}");
        Assert.NotEqual(ana.Id, luis.Id);
        Assert.NotEqual((await LinkAsync(acme, ana.Id)).ProviderUserId, (await LinkAsync(acme, luis.Id)).ProviderUserId);

        // Ana comes back with the subject that the new one gives her, to the same account and without news.
        await EnteredAsync(moved, new FakeUpstreamUser(NewSubject(), acme.Email));
        Assert.Equal(2, await InDatabaseAsync(On, db => db.ExternalIdentityProviders.CountAsync(item => item.UserId == ana.Id)));
        Assert.Empty(await MailsAsync(On, acme.Email));
    }

    [Fact]
    public async Task ProviderOfA_NeverOpensB()
    {
        var acme = await EmployerAsync();
        var person = await PersonAsync(acme.Email);
        var (another, ours) = (await RegisterExternalAsync(On), await CreateInternalClientAsync(On));
        await GiveAccessAsync(person, another);
        await GiveAccessAsync(person, ours);

        using var browser = await EnteredAsync(acme, new FakeUpstreamUser(NewSubject(), acme.Email));

        foreach (var elsewhere in new[] { another, ours })
        {
            Assert.Equal("login_required", Answer(await AuthorizeAsync(browser, elsewhere, prompt: "none"))["error"]);
            Assert.Equal("LOGIN_REQUIRED", await ErrorCodeAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, elsewhere)))));
            // Nor is it offered there.
            Assert.False(Is(await DiscoverAsync(browser, elsewhere, acme.Email), "federated"));
            await InvitationSteps.AssertRefusedAsync(await StartAsync(browser, acme.Connection, new { applicationCode = elsewhere.Code }), HttpStatusCode.BadRequest, Unavailable);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/auth/sessions")).StatusCode);
    }

    // --- When something stops being -------------------------------------------------------------

    /// <summary>Whatever moment it happens in. After the answer, what counts is that the provider is still the one.</summary>
    [Theory]
    [InlineData("the domain is lost", "the answer")]
    [InlineData("the organization is suspended", "the answer")]
    [InlineData("it is turned off", "the answer")]
    [InlineData("the provider is replaced", "the answer")]
    [InlineData("the switch is off", "the answer")]
    [InlineData("the organization is suspended", "collecting it")]
    [InlineData("it is turned off", "collecting it")]
    [InlineData("the provider is replaced", "collecting it")]
    public async Task LostDomain_SuspendedOrganization_AndSwitchOff_StopIt(string what, string beforeWhat)
    {
        var acme = await EmployerAsync();
        var ana = new FakeUpstreamUser(NewSubject(), acme.Email);
        using var browser = BrowserOf(On);
        var interaction = InteractionId(await AuthorizeAsync(browser, acme.App));
        var answer = acme.Oidc.SignIn(await StartAsync(browser, acme, interaction), ana);
        var host = what == "the switch is off" ? hosts.SwitchedOff : On;

        if (beforeWhat == "the answer")
            await StopAsync();
        var visits = acme.Oidc.Visits.Count;
        var callback = await VisitAsync(host, answer);
        var isVisited = acme.Oidc.Visits.Count > visits;
        if (beforeWhat != "the answer")
            await StopAsync();
        var finished = await FinishAsync(browser, callback, interaction);

        // The address is only known once the provider says it.
        Assert.Equal(beforeWhat != "the answer" || what == "the domain is lost", isVisited);
        await InvitationSteps.AssertRefusedAsync(finished, HttpStatusCode.Unauthorized, what == "the domain is lost" ? NotAllowed : Unavailable);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/ui-api/session")).StatusCode);
        Assert.Equal(beforeWhat != "the answer", await InDatabaseAsync(On, db => db.Users.AnyAsync(user => user.Email == acme.Email)));

        // Nor does anything start again. Of a suspended organization, there is not even the application.
        using var another = BrowserOf(host);
        var isSuspended = what == "the organization is suspended";
        await InvitationSteps.AssertRefusedAsync(await StartAsync(another, acme.Connection, new { applicationCode = acme.App.Code }), HttpStatusCode.BadRequest, isSuspended ? "INVALID_INTERACTION" : Unavailable);
        if (!isSuspended)
            Assert.Equal(what == "the provider is replaced", Is(await DiscoverAsync(another, acme.App, acme.Email), "federated"));

        Task StopAsync() => what switch
        {
            "the domain is lost" => SetDomainsAsync(acme.App, OrganizationDomainState.Lost, acme.Domain),
            "the organization is suspended" => ChangeStatusAsync(acme.App, OrganizationStatusChange.Suspension),
            "it is turned off" => TurnAsync(acme, on: false),
            "the provider is replaced" => ReplaceProviderAsync(acme),
            _ => Task.CompletedTask
        };
    }

    /// <summary>A session that stays open while the organization turns its provider off opens what it opened, and brings nobody else in.</summary>
    [Fact]
    public async Task ProviderThatIsOff_LetsNobodyInWithoutInvitation()
    {
        var acme = await EmployerAsync("InviteOnly");
        using var browser = await EnteredAsync(acme, new FakeUpstreamUser(NewSubject(), acme.Email));
        var interaction = InteractionId(await AuthorizeAsync(browser, acme.App));
        await TurnAsync(acme, on: false);

        Assert.Equal("access_denied", (await ExternalApplicationSteps.AnswerAsync(await CompleteAsync(browser, interaction)))["error"]);

        Assert.False(await HasAccessAsync(acme.App, (await UserAsync(On, acme.Email)).Id));
    }

    // --- What is offered ------------------------------------------------------------------------

    [Fact]
    public async Task Discovery_SaysNothingOfTheAccounts()
    {
        var acme = await EmployerAsync();
        await PersonAsync(acme.Email);
        using var browser = BrowserOf(On);

        var answers = new List<string>();
        foreach (var email in new[] { acme.Email, $"nobody@{acme.Domain}", $"NOBODY@mx.{acme.Domain}" })
            answers.Add((await DiscoverAsync(browser, acme.App, email)).ToString());

        var offered = JsonDocument.Parse(Assert.Single(answers.Distinct())).RootElement;
        Assert.True(Is(offered, "federated"));
        Assert.Equal((acme.Connection.ToString(), acme.Name), (Text(offered.GetProperty("provider"), "id"), Text(offered.GetProperty("provider"), "name")));
        foreach (var email in new[] { $"ana@falso{acme.Domain}", "ana@example.com" })
            Assert.False(Is(await DiscoverAsync(browser, acme.App, email), "federated"));
    }

    [Fact]
    public async Task Request_MayNameTheProvider_OrTheDomain()
    {
        var (acme, another) = (await EmployerAsync(), await EmployerAsync());
        using var browser = BrowserOf(On);

        var context = await ContextAsync(browser, InteractionId(await RequestAsync(browser, acme.App, "idp", acme.Connection.ToString())));
        Assert.True(Is(context, "federationAvailable"));
        Assert.Equal((acme.Connection.ToString(), acme.Name), (Text(context.GetProperty("identityProvider"), "id"), Text(context.GetProperty("identityProvider"), "name")));
        Assert.Equal("invalid_request", Answer(await RequestAsync(browser, acme.App, "idp", another.Connection.ToString()))["error"]);

        var interaction = InteractionId(await RequestAsync(browser, acme.App, "domain_hint", $"mx.{acme.Domain}"));
        Assert.Equal($"mx.{acme.Domain}", Text(await ContextAsync(browser, interaction), "domainHint"));
        Assert.True(Is(await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/federation/discover", new { domain = $"mx.{acme.Domain}", interactionId = interaction })), "federated"));

        Assert.True(await IsOfferedAsync());
        await SetDomainsAsync(acme.App, OrganizationDomainState.Lost, acme.Domain);
        Assert.False(await IsOfferedAsync());
        Assert.False(Is(await ContextAsync(browser, interaction), "federationAvailable"));
        Assert.Equal("invalid_request", Answer(await RequestAsync(browser, acme.App, "idp", acme.Connection.ToString()))["error"]);

        async Task<bool> IsOfferedAsync() => Is(await DataAsync(await browser.GetAsync($"/ui-api/session/login-options?applicationCode={acme.App.Code}")), "federationAvailable");
    }

    // --- The link -------------------------------------------------------------------------------

    /// <summary>It is the organization's to give, so nobody adds it from the portal; there, it has the name of the organization.</summary>
    [Fact]
    public async Task Portal_ShowsTheLink_AndOffersNone()
    {
        var acme = await EmployerAsync();
        var person = await PersonAsync(acme.Email);
        await EnteredAsync(acme, new FakeUpstreamUser(NewSubject(), acme.Email));
        using var browser = await SignedInAsync(person, acme.App);

        var linked = Assert.Single((await DataAsync(await browser.GetAsync("/api/auth/external-providers"))).EnumerateArray());

        Assert.Equal((acme.Name, true), (Text(linked, "providerName"), Is(linked, "enterprise")));
        Assert.Empty((await DataAsync(await browser.GetAsync("/ui-api/session/federation/linkable"))).EnumerateArray());
        await browser.AddReauthenticationProofAsync(person.Password, "account.link-provider");
        await InvitationSteps.AssertRefusedAsync(await StartAsync(browser, acme.Connection, new { applicationCode = acme.App.Code, link = true }), HttpStatusCode.BadRequest, Unavailable);

        // Unlinked, the provider links it again by the address, and the person hears of it again.
        Assert.True((await browser.DeleteAsync($"/api/auth/external-providers/{Text(linked, "id")}")).IsSuccessStatusCode);
        Assert.Single(await MailsAsync(On, acme.Email));
        await EnteredAsync(acme, new FakeUpstreamUser(NewSubject(), acme.Email));
        Assert.Equal(2, (await MailsAsync(On, acme.Email)).Count);
    }

    /// <summary>The identity keeps its row, which is unique.</summary>
    [Fact]
    public async Task UnlinkedIdentity_IsLinkedAgainOnItsRow()
    {
        var acme = await EmployerAsync();
        var person = await PersonAsync(acme.Email);
        var ana = new FakeUpstreamUser(NewSubject(), acme.Email);
        await EnteredAsync(acme, ana);
        var link = await LinkAsync(acme, person.Id);
        await InDatabaseAsync(On, async db =>
        {
            (await db.ExternalIdentityProviders.SingleAsync(item => item.Id == link.Id)).IsActive = false;
            return await db.SaveChangesAsync();
        });

        await EnteredAsync(acme, ana);

        var again = await LinkAsync(acme, person.Id);
        Assert.Equal((link.Id, true), (again.Id, again.IsActive));
        Assert.Equal(2, (await MailsAsync(On, acme.Email)).Count);
    }

    /// <summary>
    /// The identity is of the account that it was linked to, whatever became of both: with a new account,
    /// whoever the organization withdrew would come back as somebody else. All of it is in their hands.
    /// </summary>
    [Theory]
    [InlineData("Open", true)]
    [InlineData("InviteOnly", true)]
    [InlineData("InviteOnly", false)]
    public async Task WhoeverUnlinkedAndChangedTheirAddress_IsStillThemselves(string entry, bool isWithdrawn) =>
        await CheckIsStillThemselvesAsync(await EmployerAsync(entry), isWithdrawn);

    /// <summary>Only here the pair of provider and subject is unique, and the account is held.</summary>
    [RelationalFact]
    public async Task WhoeverUnlinkedAndChangedTheirAddress_IsStillThemselves_OnSqlServer()
    {
        foreach (var isWithdrawn in new[] { true, false })
            await CheckIsStillThemselvesAsync(await EmployerAsync("InviteOnly", host: hosts.SqlServer), isWithdrawn);
    }

    private async Task CheckIsStillThemselvesAsync(Employer acme, bool isWithdrawn)
    {
        var host = acme.App.Host;
        var person = await PersonAsync(acme.Email, host: host);
        var ana = new FakeUpstreamUser(NewSubject(), acme.Email);
        using (var browser = await EnteredAsync(acme, ana))
            await ExternalApplicationSteps.AnswerAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, acme.App))));
        var link = await LinkAsync(acme, person.Id);
        using var portal = await SignedInAsync(person, acme.App);
        if (isWithdrawn)
            await WithdrawAsync(acme, person);

        Assert.True((await portal.DeleteAsync($"/api/auth/external-providers/{link.Id}")).IsSuccessStatusCode);
        var personal = $"ana-{Guid.NewGuid():N}@personal.example";
        await portal.AddReauthenticationProofAsync(person.Password, "account.change-email");
        Assert.True((await portal.PostAsJsonAsync("/api/auth/email-change/request", new { newEmail = personal })).IsSuccessStatusCode);
        var mail = Assert.Single(await MailsAsync(host, personal));
        Assert.True((await portal.PostAsJsonAsync("/api/auth/email-change/confirm", new { userId = person.Id, newEmail = personal, token = mail.Secret, password = person.Password })).IsSuccessStatusCode);
        Assert.Equal((personal, false), ((await UserAsync(host, personal)).Email, (await LinkAsync(acme, person.Id)).IsActive));

        if (isWithdrawn)
            await AssertRefusedAsync(acme, ana, Denied);
        else
        {
            using var browser = await EnteredAsync(acme, ana);
            Assert.Equal(person.Id, (await DataAsync(await browser.GetAsync("/ui-api/session"))).GetProperty("user").GetProperty("id").GetGuid());
        }

        Assert.False(await InDatabaseAsync(host, db => db.Users.AnyAsync(user => user.Email == acme.Email)));
        var again = Assert.Single(await InDatabaseAsync(host, db => db.ExternalIdentityProviders.AsNoTracking().Where(item => item.ProviderUserId == link.ProviderUserId).ToListAsync()));
        Assert.Equal((link.Id, person.Id, true), (again.Id, again.UserId, again.IsActive));
        Assert.Equal(!isWithdrawn, await HasAccessAsync(acme.App, person.Id));
        // They had taken it away, and are told where they read now.
        Assert.Single(await MailsAsync(host, personal), item => item.Kind == "security-notice" && item.Secret.Contains(acme.Name));
    }

    /// <summary>Its administrator switched it off, and deleted nothing.</summary>
    [Theory]
    [InlineData("linked")]
    [InlineData("unlinked")]
    [InlineData("by address")]
    public async Task InactiveAccount_StaysOut(string how)
    {
        var acme = await EmployerAsync();
        var person = await PersonAsync(acme.Email);
        var ana = new FakeUpstreamUser(NewSubject(), acme.Email);
        if (how != "by address")
            await EnteredAsync(acme, ana);
        await InDatabaseAsync(On, async db =>
        {
            (await db.Users.SingleAsync(user => user.Id == person.Id)).IsActive = false;
            foreach (var link in await db.ExternalIdentityProviders.Where(item => item.UserId == person.Id).ToListAsync())
                link.IsActive = how == "linked";
            return await db.SaveChangesAsync();
        });
        var notices = (await MailsAsync(On, acme.Email)).Count;

        await AssertRefusedAsync(acme, ana, "USER_INACTIVE");

        Assert.Equal(how == "by address" ? [] : [how == "linked"], await InDatabaseAsync(On, db => db.ExternalIdentityProviders.Where(item => item.UserId == person.Id).Select(item => item.IsActive).ToListAsync()));
        Assert.Equal(1, await InDatabaseAsync(On, db => db.Users.CountAsync(user => user.Email == acme.Email)));
        Assert.Equal(notices, (await MailsAsync(On, acme.Email)).Count);
    }

    /// <summary>It opens the applications of the organization, and not the account: what does must not go because of it.</summary>
    [Fact]
    public async Task LinkOfAnOrganization_IsNoOtherWayIn()
    {
        var acme = await EmployerAsync();
        var person = await PersonAsync(acme.Email);
        await EnteredAsync(acme, new FakeUpstreamUser(NewSubject(), acme.Email));
        using var browser = await SignedInAsync(person, acme.App);
        var google = Guid.NewGuid();
        await InDatabaseAsync(On, async db =>
        {
            (await db.Users.SingleAsync(user => user.Id == person.Id)).HasLocalPassword = false;
            db.ExternalIdentityProviders.Add(new ExternalIdentityProvider { Id = google, UserId = person.Id, Provider = "Google", ProviderUserId = NewSubject(), Email = acme.Email, LinkedAt = DateTime.UtcNow });
            return await db.SaveChangesAsync();
        });

        Assert.Equal("CANNOT_UNLINK_LAST_PROVIDER", await ErrorCodeAsync(await browser.DeleteAsync($"/api/auth/external-providers/{google}")));
        Assert.True((await browser.DeleteAsync($"/api/auth/external-providers/{(await LinkAsync(acme, person.Id)).Id}")).IsSuccessStatusCode);
    }

    [Fact]
    public async Task DeletedAccount_StaysDeleted()
    {
        var acme = await EmployerAsync();
        var ana = new FakeUpstreamUser(NewSubject(), acme.Email);
        await EnteredAsync(acme, ana);
        var id = (await UserAsync(On, acme.Email)).Id;
        await using (var scope = On.Services.CreateAsyncScope())
            Assert.True((await scope.ServiceProvider.GetRequiredService<IUserAccessService>().AdminDeleteUserAsync(id)).IsSuccess);

        await AssertRefusedAsync(acme, ana, "USER_INACTIVE");

        Assert.False(await InDatabaseAsync(On, db => db.Users.AnyAsync(user => user.Email == acme.Email)));
    }

    [Fact]
    public async Task NameOfTheProvider_IsCutToWhatFits()
    {
        var acme = await EmployerAsync();

        await EnteredAsync(acme, new FakeUpstreamUser(new string('s', 400), acme.Email, new string('n', 500)));

        var user = await UserAsync(On, acme.Email);
        Assert.Equal(new string('n', 200), user.FullName);
        Assert.Equal(64, (await LinkAsync(acme, user.Id)).ProviderUserId.Length);
    }

    /// <summary>Two tabs: one account, one link, and both go on.</summary>
    [RelationalFact]
    public async Task TwoAnswersAtOnce_AreOneNewPerson()
    {
        var saving = new BeforeSaving();
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(saving))));
        var acme = await EmployerAsync(host: host);
        var ana = new FakeUpstreamUser(NewSubject(), acme.Email);
        using var browser = BrowserOf(host);
        var (one, other) = (InteractionId(await AuthorizeAsync(browser, acme.App)), InteractionId(await AuthorizeAsync(browser, acme.App)));
        var (start, otherStart) = (await StartAsync(browser, acme, one), await StartAsync(browser, acme, other));
        HttpResponseMessage? otherAnswer = null;
        // All of the other one while this one, that found nobody, is about to write the account.
        saving.When = db => db.ChangeTracker.Entries<ApplicationUser>().Any(entry => entry.State == EntityState.Added);
        saving.Next = async () => otherAnswer = await AnswerAsync(acme, otherStart, ana);

        var answer = await AnswerAsync(acme, start, ana);

        await AssertOnePersonAsync(acme, browser, (answer, one), (otherAnswer!, other), notices: 0);
    }

    [RelationalFact]
    public async Task TwoAnswersAtOnce_LinkOnce_AndTellOnce()
    {
        var acme = await EmployerAsync(host: hosts.SqlServer);
        await PersonAsync(acme.Email, host: hosts.SqlServer);
        var ana = new FakeUpstreamUser(NewSubject(), acme.Email);
        using var browser = BrowserOf(hosts.SqlServer);
        var (one, other) = (InteractionId(await AuthorizeAsync(browser, acme.App)), InteractionId(await AuthorizeAsync(browser, acme.App)));
        var (start, otherStart) = (await StartAsync(browser, acme, one), await StartAsync(browser, acme, other));

        var answers = await Task.WhenAll(AnswerAsync(acme, start, ana), AnswerAsync(acme, otherStart, ana));

        await AssertOnePersonAsync(acme, browser, (answers[0], one), (answers[1], other), notices: 1);
    }

    private static async Task AssertOnePersonAsync(Employer acme, HttpClient browser, (HttpResponseMessage Answer, string Interaction) one, (HttpResponseMessage Answer, string Interaction) other, int notices)
    {
        UseCsrf(browser, await DataAsync(await FinishAsync(browser, one.Answer, one.Interaction)));
        await DataAsync(await FinishAsync(browser, other.Answer, other.Interaction));
        var user = await UserAsync(acme.App.Host, acme.Email);
        await LinkAsync(acme, user.Id);
        Assert.Equal(notices, (await MailsAsync(acme.App.Host, acme.Email)).Count);
    }

    // --- The account is theirs ------------------------------------------------------------------

    /// <summary>
    /// What the organization opens does not reach their own data, so they get a way in that is theirs: also
    /// whoever the provider brought here for the first time and never accepted to enter.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Person_GetsAPassword_AndOpensThePortalWithIt(bool isNew, bool enters)
    {
        var acme = await EmployerAsync();
        if (!isNew)
            await WithoutPasswordAsync(await PersonAsync(acme.Email));
        using (var browser = await EnteredAsync(acme, new FakeUpstreamUser(NewSubject(), acme.Email)))
        {
            if (enters)
                await ExternalApplicationSteps.AnswerAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, acme.App))));
            Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/auth/sessions")).StatusCode);
        }
        var person = new OrganizationPerson((await UserAsync(On, acme.Email)).Id, "Ana", acme.Email, TestSecretGenerator.CreatePassword());

        var mail = Assert.Single(await RecoverAsync(acme));
        using var own = BrowserOf(On);
        Assert.True((await own.PostAsJsonAsync("/api/auth/reset-password", new { email = acme.Email, token = mail.Secret, newPassword = person.Password })).IsSuccessStatusCode);
        UseCsrf(own, await DataAsync(await own.PostAsJsonAsync("/ui-api/session/login", Login(person, acme.App))));

        var session = await SessionOfAsync(person.Id);
        Assert.Equal((null, "pwd"), (session.OrganizationId, session.AuthenticationMethods));
        Assert.Equal(acme.Name, Text(Assert.Single((await DataAsync(await own.GetAsync("/api/auth/external-providers"))).EnumerateArray()), "providerName"));
        using var deletion = new HttpRequestMessage(HttpMethod.Delete, "/api/auth/account") { Content = JsonContent.Create(new { password = person.Password, confirmDeletion = true }) };
        await own.AddReauthenticationProofAsync(person.Password, "account.delete");
        var deleted = await own.SendAsync(deletion);
        Assert.True(deleted.IsSuccessStatusCode, await deleted.Content.ReadAsStringAsync());
        Assert.False(await InDatabaseAsync(On, db => db.Users.AnyAsync(user => user.Id == person.Id)));
    }

    /// <summary>Somebody there decides about them, and the password would outlive it.</summary>
    [Fact]
    public async Task Person_WithAnythingInternal_GetsNoPassword()
    {
        var acme = await EmployerAsync();
        await EnteredAsync(acme, new FakeUpstreamUser(NewSubject(), acme.Email));
        var user = await UserAsync(On, acme.Email);
        await GiveAccessAsync(new OrganizationPerson(user.Id, user.FullName, acme.Email, ""), await CreateInternalAsync(On));

        Assert.Empty(await RecoverAsync(acme));
    }

    private async Task<IReadOnlyList<OutboxMail>> RecoverAsync(Employer acme)
    {
        using var anybody = Anybody(On);
        Assert.True((await anybody.PostAsJsonAsync("/api/auth/forgot-password", new { email = acme.Email, applicationCode = acme.App.Code })).IsSuccessStatusCode);
        return [.. (await MailsAsync(On, acme.Email)).Where(mail => mail.Kind == "password-reset")];
    }

    private Task WithoutPasswordAsync(OrganizationPerson person) => InDatabaseAsync(On, async db =>
    {
        var user = await db.Users.SingleAsync(item => item.Id == person.Id);
        (user.HasLocalPassword, user.PasswordHash) = (false, null);
        return await db.SaveChangesAsync();
    });

    // --- Steps ----------------------------------------------------------------------------------

    internal static async Task<JsonElement> DiscoverAsync(HttpClient browser, ExternalApp app, string email) =>
        await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/federation/discover", new { email, applicationCode = app.Code }));

    internal static Task<HttpResponseMessage> StartAsync(HttpClient browser, Guid provider, object target)
    {
        var body = JsonSerializer.SerializeToNode(target)!;
        body["providerId"] = provider;
        return browser.PostAsJsonAsync("/ui-api/session/federation/start", body);
    }

    /// <summary>The person writes the address of their work and is sent to its provider.</summary>
    internal static async Task<string> StartAsync(HttpClient browser, Employer acme, string interactionId)
    {
        var found = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/federation/discover", new { email = acme.Email, interactionId }));
        Assert.True(Is(found, "federated"));
        var provider = found.GetProperty("provider").GetProperty("id").GetGuid();
        Assert.Equal(acme.Connection, provider);
        return Text(await DataAsync(await StartAsync(browser, provider, new { interactionId, loginHint = acme.Email })), "redirectUrl");
    }

    /// <summary>The person signs in there, and the answer arrives as that of any site: without the cookies of the browser.</summary>
    internal static async Task<HttpResponseMessage> AnswerAsync(Employer acme, string start, FakeUpstreamUser user)
    {
        if (acme.Saml is not { } saml)
        {
            Assert.Equal($"{FederationAuthCenterFactory.OidcCallbackUrl}/{acme.Organization}", QueryHelpers.ParseQuery(new Uri(start).Query)["redirect_uri"].ToString());
            return await VisitAsync(acme.App.Host, acme.Oidc.SignIn(start, user));
        }
        var (requestId, relayState, _) = FakeSamlProvider.ReadRequest(start);
        using var anybody = Anybody(acme.App.Host);
        return await anybody.PostAsync("/api/federation/saml/acs", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["SAMLResponse"] = saml.CreateResponse(requestId, user.Subject, user.Email!), ["RelayState"] = relayState
        }));
    }

    private static async Task<HttpResponseMessage> VisitAsync(WebApplicationFactory<Program> host, string url)
    {
        using var anybody = Anybody(host);
        return await anybody.GetAsync(new Uri(url).PathAndQuery);
    }

    internal static HttpClient Anybody(WebApplicationFactory<Program> host) =>
        host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(HttpsAuthCenterFactory.Authority), AllowAutoRedirect = false, HandleCookies = false });

    /// <summary>The browser goes back to the hosted login, which collects the result.</summary>
    internal static async Task<HttpResponseMessage> FinishAsync(HttpClient browser, HttpResponseMessage callback, string interaction)
    {
        Assert.Equal(HttpStatusCode.SeeOther, callback.StatusCode);
        var location = callback.Headers.Location!.OriginalString;
        Assert.StartsWith($"/login?interaction_id={interaction}&federation_result=", location);
        return await browser.PostAsJsonAsync("/ui-api/session/federation/complete", new { handle = location.Split("federation_result=")[1] });
    }

    /// <summary>All of it in a browser of their own.</summary>
    internal static async Task<(HttpClient Browser, HttpResponseMessage Finished)> SignInAsync(Employer acme, FakeUpstreamUser user)
    {
        var browser = BrowserOf(acme.App.Host);
        var interaction = InteractionId(await AuthorizeAsync(browser, acme.App));
        return (browser, await FinishAsync(browser, await AnswerAsync(acme, await StartAsync(browser, acme, interaction), user), interaction));
    }

    /// <summary>The browser of somebody who signed in, and was not asked yet whether they enter.</summary>
    internal static async Task<HttpClient> EnteredAsync(Employer acme, FakeUpstreamUser user)
    {
        var (browser, finished) = await SignInAsync(acme, user);
        UseCsrf(browser, await DataAsync(finished));
        return browser;
    }

    internal static async Task AssertRefusedAsync(Employer acme, FakeUpstreamUser user, string code)
    {
        var (browser, finished) = await SignInAsync(acme, user);
        using var nobody = browser;
        await InvitationSteps.AssertRefusedAsync(finished, HttpStatusCode.Unauthorized, code);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/ui-api/session")).StatusCode);
    }

    private static async Task<string> RequestAsync(HttpClient browser, ExternalApp app, string parameter, string value)
    {
        var answer = await browser.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code", ["client_id"] = app.ClientId, ["redirect_uri"] = RedirectUri, ["scope"] = "openid email", ["state"] = "state", ["nonce"] = "nonce",
            ["code_challenge"] = new string('a', 43), ["code_challenge_method"] = "S256", [parameter] = value
        }));
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        return answer.Headers.Location!.OriginalString;
    }

    private static async Task<JsonElement> ContextAsync(HttpClient browser, string interaction) => await DataAsync(await browser.GetAsync($"/oauth/interactions/{interaction}/context"));

    // --- Data -----------------------------------------------------------------------------------

    internal static string NewSubject() => Guid.NewGuid().ToString("N");

    private Task<Employer> EmployerAsync(string entry = "Open", string protocol = "Oidc", bool countsAsSecondFactor = false, WebApplicationFactory<Program>? host = null) =>
        EmployerAsync(hosts, entry, protocol, countsAsSecondFactor, host);

    internal static async Task<Employer> EmployerAsync(
        OrganizationSignOnHosts hosts, string entry = "Open", string protocol = "Oidc", bool countsAsSecondFactor = false, WebApplicationFactory<Program>? host = null)
    {
        var app = await RegisterExternalAsync(host ?? hosts.SwitchedOn, entry);
        var (organization, name) = await OrganizationOfAsync(app, item => (item.Id, item.Name));
        var domain = $"{Guid.NewGuid():N}.example";
        await SetDomainsAsync(app, OrganizationDomainState.Verified, domain);
        await InDatabaseAsync(app.Host, db =>
        {
            db.OrganizationSignOns.Add(new OrganizationSignOn { OrganizationId = organization, IsActive = true, CountsAsSecondFactor = countsAsSecondFactor, CreatedAt = DateTime.UtcNow });
            return db.SaveChangesAsync();
        });
        return await ReplaceProviderAsync(hosts, new Employer(app, organization, name, domain, Guid.Empty, null!, protocol == "Oidc" ? null : new FakeSamlProvider($"https://saml-{Guid.NewGuid():N}.example/metadata")));
    }

    private Task<Employer> ReplaceProviderAsync(Employer acme) => ReplaceProviderAsync(hosts, acme);

    /// <summary>As activating the one that was being prepared does.</summary>
    internal static async Task<Employer> ReplaceProviderAsync(OrganizationSignOnHosts hosts, Employer acme)
    {
        var (oidc, id) = (hosts.IdentityProviders.CreateOidc(), Guid.NewGuid());
        var secret = acme.App.Host.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector(OidcUpstream.SecretPurpose).Protect(oidc.ClientSecret);
        await InDatabaseAsync(acme.App.Host, async db =>
        {
            db.RemoveRange(await db.OrganizationSignOnConnections.Where(item => item.OrganizationId == acme.Organization).ToListAsync());
            await db.SaveChangesAsync();
            db.OrganizationSignOnConnections.Add(acme.Saml is { } saml
                ? new OrganizationSignOnConnection
                {
                    Id = id, OrganizationId = acme.Organization, IsLive = true, Protocol = FederationProtocol.Saml2, Issuer = saml.EntityId,
                    SamlSingleSignOnUrl = saml.SingleSignOnUrl, SamlSigningCertificatePem = saml.CertificatePem, CreatedAt = DateTime.UtcNow
                }
                : new OrganizationSignOnConnection
                {
                    Id = id, OrganizationId = acme.Organization, IsLive = true, Protocol = FederationProtocol.Oidc, Issuer = oidc.Issuer,
                    ClientId = oidc.ClientId, ProtectedClientSecret = secret, CreatedAt = DateTime.UtcNow
                });
            return await db.SaveChangesAsync();
        });
        return acme with { Connection = id, Oidc = oidc };
    }

    /// <summary>As its administrator takes somebody out of the application from the panel.</summary>
    internal static async Task WithdrawAsync(Employer acme, OrganizationPerson person)
    {
        var administrator = await InDatabaseAsync(acme.App.Host, db => db.OrganizationMembers.Where(item => item.OrganizationId == acme.Organization).Select(item => item.UserId).SingleAsync());
        await using var scope = acme.App.Host.Services.CreateAsyncScope();
        var removed = await scope.ServiceProvider.GetRequiredService<IOrganizationPeopleService>()
            .RemoveAsync(new OrganizationAccess(acme.Organization, administrator, OrganizationMemberRole.Administrator), acme.App.Id, person.Id);
        Assert.True(removed.IsSuccess, removed.ErrorCode);
    }

    internal static Task TurnAsync(Employer acme, bool on) => InDatabaseAsync(acme.App.Host, async db =>
    {
        (await db.OrganizationSignOns.SingleAsync(item => item.OrganizationId == acme.Organization)).IsActive = on;
        return await db.SaveChangesAsync();
    });

    private Task<OrganizationPerson> PersonAsync(string email, bool confirmed = true, WebApplicationFactory<Program>? host = null) => PersonAsync(host ?? On, email, confirmed);

    /// <summary>Somebody who had an account with that address, and a password.</summary>
    internal static async Task<OrganizationPerson> PersonAsync(WebApplicationFactory<Program> host, string email, bool confirmed = true)
    {
        var person = await CreatePersonAsync(host, confirmed) with { Email = email };
        await InDatabaseAsync(host, async db =>
        {
            var user = await db.Users.SingleAsync(item => item.Id == person.Id);
            (user.Email, user.NormalizedEmail, user.UserName, user.NormalizedUserName) = (email, email.ToUpperInvariant(), email, email.ToUpperInvariant());
            return await db.SaveChangesAsync();
        });
        return person;
    }

    private static Task InviteAsync(Employer acme, string email, Guid role) => InDatabaseAsync(acme.App.Host, db =>
    {
        db.OrganizationInvitations.Add(new OrganizationInvitation
        {
            Id = Guid.NewGuid(), OrganizationId = acme.Organization, ApplicationSystemId = acme.App.Id, Email = email, NormalizedEmail = email.ToUpperInvariant(), RoleId = role,
            TokenHash = Guid.NewGuid().ToString("N"), CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(7)
        });
        return db.SaveChangesAsync();
    });

    internal static Task<bool> HasAccessAsync(ExternalApp app, Guid userId) => InDatabaseAsync(app.Host, db =>
        db.UserApplicationAccesses.AnyAsync(access => access.UserId == userId && access.ApplicationSystemId == app.Id && access.IsActive));

    private Task<RefreshToken> SessionOfAsync(Guid userId) => InDatabaseAsync(On, db =>
        db.RefreshTokens.AsNoTracking().Where(item => item.UserId == userId && item.OAuthClientId == null && item.RevokedAt == null).OrderByDescending(item => item.CreatedAt).FirstAsync());

    /// <summary>The one link of the person with the organization.</summary>
    internal static Task<ExternalIdentityProvider> LinkAsync(Employer acme, Guid userId)
    {
        var provider = OrganizationSignOnIdentities.ProviderKey(acme.Organization);
        return InDatabaseAsync(acme.App.Host, db => db.ExternalIdentityProviders.AsNoTracking().SingleAsync(item => item.UserId == userId && item.Provider == provider));
    }

    private static async Task AssertHasNothingAsync(Employer acme, Guid userId) => await InDatabaseAsync(acme.App.Host, async db =>
    {
        Assert.False(await db.ExternalIdentityProviders.AnyAsync(item => item.UserId == userId));
        Assert.False(await db.RefreshTokens.AnyAsync(item => item.UserId == userId));
        Assert.Empty(await MailsAsync(acme.App.Host, acme.Email));
        return true;
    });
}

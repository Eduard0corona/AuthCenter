using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Services.Organizations;
using AuthCenter.Infrastructure.Settings;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.InvitationSteps;
using static AuthCenter.IntegrationTests.OrganizationSignInTests;
using static AuthCenter.IntegrationTests.OrganizationTestClients;
using static AuthCenter.IntegrationTests.OutsidePasswordSessionTests;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// An organization whose people enter its applications only with its identity provider. Whoever left it has no
/// provider any more, and still has an account, a password and the access that nobody took away.
/// </summary>
public sealed class OrganizationSignOnRequiredTests(OrganizationSignOnHosts hosts) : IClassFixture<OrganizationSignOnHosts>
{
    private const string LoginRequired = "LOGIN_REQUIRED";
    private const string ProviderRequired = "ORGANIZATION_PROVIDER_REQUIRED";
    private const string MultiFactor = DomainConstants.AuthenticationContextClasses.MultiFactor;
    private const string PhishingResistant = DomainConstants.AuthenticationContextClasses.PhishingResistant;

    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

    // --- The other ways in ----------------------------------------------------------------------

    [Theory]
    [InlineData("password")]
    [InlineData("link")]
    public Task OtherWaysIn_AreRefused(string method) => CheckOtherWayInAsync(On, method);

    /// <summary>Passkeys need SQL Server.</summary>
    [RelationalFact]
    public Task OtherWaysIn_AreRefused_WithAPasskey() => CheckOtherWayInAsync(hosts.SqlServer, "passkey");

    /// <summary>The sign-in is as good as always: for the portal, and not for the application, which says what it asks for.</summary>
    private async Task CheckOtherWayInAsync(WebApplicationFactory<Program> host, string method)
    {
        var acme = await RequiringAsync(host: host);
        var person = await PersonAsync(host, acme.Email);
        using var browser = BrowserOf(host);
        await AssertRefusedAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(person with { Password = "Wrong-password-1" }, acme.App)), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        var interaction = InteractionId(await AuthorizeAsync(browser, acme.App));

        await SignInNormallyAsync(browser, person, acme.App, method);

        // Somebody who could enter: they do not, and nothing says whether they could.
        await AssertAsksForTheProviderAsync(acme, browser, interaction);
        Assert.Equal("consent_required", Answer(await AuthorizeAsync(browser, acme.App, prompt: "none"))["error"]);
        await AssertNothingWasGivenAsync(acme, person.Id);
        // Nor does somebody who is in.
        await GiveAccessAsync(person, acme.App);
        Assert.Equal("login_required", Answer(await AuthorizeAsync(browser, acme.App, prompt: "none"))["error"]);
        await AssertAsksForTheProviderAsync(acme, browser, interaction);
        Assert.False(await InDatabaseAsync(host, db => db.OAuthAuthorizationCodes.AnyAsync(code => code.UserId == person.Id)));

        await AssertOpensThePortalAsync(browser, acme.Email);

        // The button that the page offers goes on with the same request.
        var provider = (await DetailsAsync(browser, interaction)).GetProperty("requiredProvider").GetProperty("id").GetGuid();
        await SignInWithProviderAsync(acme, browser, interaction, new FakeUpstreamUser(NewSubject(), acme.Email), provider);
        var details = await DetailsAsync(browser, interaction);
        Assert.Equal((false, JsonValueKind.Null), (Is(details, "requiresReauthentication"), details.GetProperty("requiredProvider").ValueKind));
        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, interaction)))["code"].ToString());
        Assert.NotEmpty(Answer(await AuthorizeAsync(browser, acme.App, prompt: "none"))["code"].ToString());
    }

    /// <summary>A second factor makes it no better: what is missing is the provider.</summary>
    [Fact]
    public async Task SecondFactor_DoesNotReplaceTheProvider()
    {
        var acme = await RequiringAsync();
        var person = await InsideAsync(acme);
        var secret = await EnableTotpAsync(On, person);
        using var browser = BrowserOf(On);
        var pending = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(person, acme.App)));
        UseCsrf(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/mfa", new { mfaPendingToken = Text(pending, "mfaPendingToken"), totpCode = TestTotp.Code(secret) })));

        foreach (var acr in new[] { null, MultiFactor, $"{PhishingResistant} {MultiFactor}" })
        {
            Assert.Equal("login_required", Answer(await AuthorizeAsync(browser, acme.App, prompt: "none", acr: acr))["error"]);
            await AssertAsksForTheProviderAsync(acme, browser, InteractionId(await AuthorizeAsync(browser, acme.App, acr: acr)));
        }
    }

    /// <summary>No organization has an application by SAML today. If one did, the same gate would be there.</summary>
    [Fact]
    public async Task OtherWaysIn_AreRefused_BySaml()
    {
        var acme = await RequiringAsync();
        var person = await InsideAsync(acme);
        var entityId = $"https://sp.example.test/{Guid.NewGuid():N}";
        await InDatabaseAsync(On, db =>
        {
            db.SamlServiceProviders.Add(new SamlServiceProvider
            {
                Id = Guid.NewGuid(), ApplicationSystemId = acme.App.Id, Name = entityId, EntityId = entityId, NameIdSalt = "salt",
                AssertionConsumerServiceUrlsJson = """["https://sp.example.test/acs"]""", CreatedAt = DateTime.UtcNow
            });
            return db.SaveChangesAsync();
        });
        using var browser = await SignedInAsync(person, acme.App);

        Assert.Equal(NoPassive, await StatusAsync(await browser.GetAsync(SignInRequest(entityId, passive: true))));
        var start = (await browser.GetAsync(SignInRequest(entityId))).Headers.Location!.OriginalString;
        Assert.StartsWith("/login?saml_interaction=", start);
        foreach (var step in new[] { "complete", "step-up" })
            Assert.Equal(LoginRequired, await ErrorCodeAsync(await browser.PostAsync($"/saml/idp/interactions/{start["/login?saml_interaction=".Length..]}/{step}", null)));

        await RequireAsync(acme, false);
        Assert.EndsWith(":Success", await StatusAsync(await browser.GetAsync(SignInRequest(entityId, passive: true))));
    }

    [Fact]
    public async Task OpenSession_AsksForTheProvider()
    {
        var acme = await EmployerAsync(hosts);
        var person = await InsideAsync(acme);
        using var browser = await SignedInAsync(person, acme.App);
        await AnswerAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, acme.App))));
        Assert.NotEmpty(Answer(await AuthorizeAsync(browser, acme.App, prompt: "none"))["code"].ToString());

        await RequireAsync(acme);

        Assert.Equal("login_required", Answer(await AuthorizeAsync(browser, acme.App, prompt: "none"))["error"]);
        await AssertAsksForTheProviderAsync(acme, browser, InteractionId(await AuthorizeAsync(browser, acme.App)));
        // Somebody who has to sign in again in any case is told where.
        var fresh = InteractionId(await AuthorizeAsync(browser, acme.App, prompt: "login"));
        await AssertAsksForTheProviderAsync(acme, browser, fresh);
    }

    /// <summary>
    /// The provider may be what lets them in, so nobody is turned away before going there. That the organization took
    /// them out is said once the provider has answered, as to anybody.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmployeeWithoutAccess_IsSentToTheProvider(bool isWithdrawn)
    {
        var acme = await RequiringAsync("InviteOnly");
        var person = await PersonAsync(On, acme.Email);
        var ours = await CreateInternalAsync(On);
        await GiveAccessAsync(person, ours);
        if (isWithdrawn)
            await GiveAccessAsync(person, acme.App, active: false);
        using var browser = await SignedInAsync(person, ours);

        // The organization learns no more in silence than it did.
        Assert.Equal("consent_required", Answer(await AuthorizeAsync(browser, acme.App, prompt: "none"))["error"]);
        var interaction = InteractionId(await AuthorizeAsync(browser, acme.App));
        await AssertAsksForTheProviderAsync(acme, browser, interaction);

        var user = new FakeUpstreamUser(NewSubject(), acme.Email);
        if (isWithdrawn)
        {
            await AssertRefusedAsync(acme, user, "ACCESS_DENIED");
            return;
        }
        await SignInWithProviderAsync(acme, browser, interaction, user, acme.Connection);
        Assert.True(Is((await DetailsAsync(browser, interaction)).GetProperty("external"), "isFirstEntry"));
        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, interaction)))["code"].ToString());
    }

    /// <summary>What was given before goes on for as long as it lasts: the organization takes people out from its panel.</summary>
    [Fact]
    public async Task Refresh_OfAnEarlierGrant_GoesOn()
    {
        var acme = await EmployerAsync(hosts);
        using var browser = await SignedInAsync(await InsideAsync(acme), acme.App);
        var tokens = await EnterAndExchangeAsync(browser, acme.App);
        var (location, verifier) = await AuthorizeWithVerifierAsync(browser, acme.App);

        await RequireAsync(acme);

        Assert.True((await RefreshAsync(acme.App, tokens)).IsSuccessStatusCode);
        await ExchangeAsync(acme.App, Answer(location)["code"], verifier);
    }

    // --- Registering and invitations ------------------------------------------------------------

    [Fact]
    public async Task Registration_GoesThroughTheProvider()
    {
        var acme = await RequiringAsync();
        await PersonAsync(On, acme.Email);
        using var browser = BrowserOf(On);

        // The same whether there is an account or not, which the domain alone decides.
        foreach (var email in new[] { acme.Email, $"luis@{acme.Domain}", $"Luis@MX.{acme.Domain.ToUpperInvariant()}" })
            await AssertRefusedAsync(await RegisterAsync(email, acme.App), HttpStatusCode.BadRequest, ProviderRequired);
        Assert.Equal(1, await InDatabaseAsync(On, db => db.Users.CountAsync(user => user.Email!.EndsWith(acme.Domain))));
        Assert.Empty(await MailsAsync(On, acme.Email));

        Assert.True(Is(await DataAsync(await RegisterAsync($"ana@falso{acme.Domain}", acme.App)), "confirmationRequired"));
        // Those of others do not mind, and neither does this one once it is not required.
        Assert.True(Is(await DataAsync(await RegisterAsync($"luis@{acme.Domain}", await RegisterExternalAsync(On))), "confirmationRequired"));
        await RequireAsync(acme, false);
        Assert.True(Is(await DataAsync(await RegisterAsync($"eva@{acme.Domain}", acme.App)), "confirmationRequired"));

        Task<HttpResponseMessage> RegisterAsync(string email, ExternalApp app) => browser.PostAsJsonAsync("/ui-api/session/register", new RegisterRequest
        {
            FullName = "Luis", Email = email, Password = TestSecretGenerator.CreatePassword(), ApplicationCode = app.Code
        });
    }

    [Fact]
    public async Task Invitation_ToAnEmployee_GoesThroughTheProvider()
    {
        var acme = await RequiringAsync("InviteOnly");
        using var company = await CompanyOfAsync(acme);
        var person = await PersonAsync(On, acme.Email);
        var invitation = await InviteAsync(company, acme.Email);
        using var browser = BrowserOf(On);
        await SignInNormallyAsync(browser, person, acme.App, "password");

        await AssertRefusedAsync(await InvitationSteps.AcceptAsync(browser, invitation), HttpStatusCode.Forbidden, ProviderRequired);

        await AssertNotInAsync(company, person.Id);
        Assert.Null((await StoredAsync(company, invitation)).AcceptedAt);

        await SignInWithProviderAsync(acme, browser, InteractionId(await AuthorizeAsync(browser, acme.App)), new FakeUpstreamUser(NewSubject(), acme.Email), acme.Connection);
        await DataAsync(await InvitationSteps.AcceptAsync(browser, invitation));
        await AssertInAsync(company, person.Id);
        Assert.Equal(person.Id, (await StoredAsync(company, invitation)).AcceptedByUserId);
        // Repeating it gives nothing more, whatever the session.
        await SignInNormallyAsync(browser, person, acme.App, "password");
        await DataAsync(await InvitationSteps.AcceptAsync(browser, invitation));
    }

    /// <summary>The panel is not one of the applications: the team opens it as always.</summary>
    [Fact]
    public async Task Invitation_ToSomebodyNew_GoesThroughTheProvider_ButToTheTeam()
    {
        var acme = await RequiringAsync("InviteOnly");
        using var company = await CompanyOfAsync(acme);
        var (invitation, toTeam) = (await InviteAsync(company, acme.Email), await InviteToTeamAsync(company, $"eva@{acme.Domain}"));
        using var browser = BrowserOf(On);

        await AssertRefusedAsync(await InvitationSteps.RegisterAsync(browser, invitation, Newcomer(acme.Email)), HttpStatusCode.Forbidden, ProviderRequired);

        Assert.False(await InDatabaseAsync(On, db => db.Users.AnyAsync(user => user.Email == acme.Email)));
        Assert.Null((await StoredAsync(company, invitation)).AcceptedAt);
        await SignInWithProviderAsync(acme, browser, InteractionId(await AuthorizeAsync(browser, acme.App)), new FakeUpstreamUser(NewSubject(), acme.Email), acme.Connection);
        await DataAsync(await InvitationSteps.AcceptAsync(browser, invitation));
        await AssertInAsync(company, (await UserAsync(On, acme.Email)).Id);

        using var another = BrowserOf(On);
        Assert.True((await InvitationSteps.RegisterAsync(another, toTeam, Newcomer(toTeam.Email))).IsSuccessStatusCode);
    }

    /// <summary>Their session and the link prove the address, without which the provider could not open the account.</summary>
    [Fact]
    public async Task Invitation_ToAnUnconfirmedAccount_ConfirmsIt_AndGoesThroughTheProvider()
    {
        var acme = await RequiringAsync("InviteOnly");
        using var company = await CompanyOfAsync(acme);
        var person = await PersonAsync(On, acme.Email, confirmed: false);
        var ours = await CreateInternalAsync(On);
        await GiveAccessAsync(person, ours);
        var invitation = await InviteAsync(company, acme.Email);
        using var browser = await SignedInAsync(person, ours);

        await AssertRefusedAsync(await InvitationSteps.AcceptAsync(browser, invitation), HttpStatusCode.Forbidden, ProviderRequired);

        Assert.Null((await StoredAsync(company, invitation)).AcceptedAt);
        await SignInWithProviderAsync(acme, browser, InteractionId(await AuthorizeAsync(browser, acme.App)), new FakeUpstreamUser(NewSubject(), acme.Email), acme.Connection);
        await DataAsync(await InvitationSteps.AcceptAsync(browser, invitation));
        await AssertInAsync(company, person.Id);
    }

    // --- Whom it is asked of --------------------------------------------------------------------

    /// <summary>All of it in the hands of somebody who left the company.</summary>
    [Fact]
    public async Task ChangedEmail_IsStillRequired()
    {
        var acme = await RequiringAsync();
        var person = await InsideAsync(acme);
        (await EnteredAsync(acme, new FakeUpstreamUser(NewSubject(), acme.Email))).Dispose();
        using var portal = await SignedInAsync(person, acme.App);

        Assert.True((await portal.DeleteAsync($"/api/auth/external-providers/{(await LinkAsync(acme, person.Id)).Id}")).IsSuccessStatusCode);
        var personal = $"ana-{Guid.NewGuid():N}@gmail.example";
        await ChangeEmailAsync(On, portal, person, personal);

        Assert.False((await LinkAsync(acme, person.Id)).IsActive);
        using var browser = await SignedInAsync(person with { Email = personal }, acme.App);
        Assert.Equal("login_required", Answer(await AuthorizeAsync(browser, acme.App, prompt: "none"))["error"]);
        await AssertAsksForTheProviderAsync(acme, browser, InteractionId(await AuthorizeAsync(browser, acme.App)));
        await AssertOpensThePortalAsync(browser, personal);
    }

    /// <summary>
    /// They never used the provider, so nothing but the access remembers whose people they were. Every way in which an
    /// address changes: the console has none, and of a deleted account nothing is left to enter.
    /// </summary>
    [Theory]
    [InlineData("portal")]
    [InlineData("provisioning")]
    public Task ChangedEmail_OfWhoeverNeverUsedTheProvider_IsStillRequired(string way) => CheckChangedEmailAsync(On, way);

    /// <summary>In the transactions of each.</summary>
    [RelationalFact]
    public async Task ChangedEmail_OfWhoeverNeverUsedTheProvider_IsStillRequired_OnSqlServer()
    {
        foreach (var way in new[] { "portal", "provisioning" })
            await CheckChangedEmailAsync(hosts.SqlServer, way);
    }

    private async Task CheckChangedEmailAsync(WebApplicationFactory<Program> host, string way)
    {
        var acme = await RequiringAsync(host: host);
        var person = await InsideAsync(acme);

        var personal = await ChangeEmailAsync(acme, person, way);

        Assert.False(await InDatabaseAsync(host, db => db.ExternalIdentityProviders.AnyAsync(link => link.UserId == person.Id)));
        await AssertIsRequiredAsync(acme, person with { Email = personal });
        // Nor does changing it again help.
        await AssertIsRequiredAsync(acme, person with { Email = await ChangeEmailAsync(acme, person with { Email = personal }, "portal") });
    }

    /// <summary>They had time: the organization only had a domain, and set up its provider afterwards.</summary>
    [Fact]
    public async Task ChangedEmail_BeforeTheSignOnExisted_IsStillRequired()
    {
        var acme = await EmployerAsync(hosts);
        var person = await InsideAsync(acme);
        await InDatabaseAsync(On, async db =>
        {
            db.RemoveRange(await db.OrganizationSignOnConnections.Where(item => item.OrganizationId == acme.Organization).ToListAsync());
            db.RemoveRange(await db.OrganizationSignOns.Where(item => item.OrganizationId == acme.Organization).ToListAsync());
            return await db.SaveChangesAsync();
        });
        person = person with { Email = await ChangeEmailAsync(acme, person, "portal") };
        using (var browser = await SignedInAsync(person, acme.App))
            await AssertEntersAsync(browser, acme.App);

        acme = await ReplaceProviderAsync(hosts, acme);
        await InDatabaseAsync(On, db =>
        {
            db.OrganizationSignOns.Add(new OrganizationSignOn { OrganizationId = acme.Organization, IsActive = true, IsRequired = true, CreatedAt = DateTime.UtcNow });
            return db.SaveChangesAsync();
        });

        await AssertIsRequiredAsync(acme, person);
    }

    /// <summary>Only the accesses of the organization that the address was of.</summary>
    [Fact]
    public async Task ChangedEmail_ObligesNobodyElsewhere()
    {
        var (acme, beta) = (await RequiringAsync(), await RequiringAsync());
        // Pending, it says nothing of whose the address is.
        await SetDomainsAsync(beta.App, OrganizationDomainState.Pending, acme.Domain);
        var person = await InsideAsync(acme);
        await GiveAccessAsync(person, beta.App);

        person = person with { Email = await ChangeEmailAsync(acme, person, "portal") };

        using var browser = await SignedInAsync(person, beta.App);
        await AssertEntersAsync(browser, beta.App);
        await AssertIsRequiredAsync(acme, person);
        // Nor does changing anything else of the account.
        Assert.Equal([acme.App.Id], await InDatabaseAsync(On, db =>
            db.UserApplicationAccesses.Where(access => access.UserId == person.Id && access.FormerOrganizationDomain != null).Select(access => access.ApplicationSystemId).ToListAsync()));
    }

    /// <summary>As for whoever still has the address: with another domain, the provider would not vouch for them either.</summary>
    [Fact]
    public async Task ChangedEmail_IsLifted_WhenItsDomainIsLost()
    {
        var acme = await RequiringAsync();
        var another = $"{Guid.NewGuid():N}.example";
        await SetDomainsAsync(acme.App, OrganizationDomainState.Verified, another);
        var person = await InsideAsync(acme);
        person = person with { Email = await ChangeEmailAsync(acme, person, "portal") };

        await SetDomainsAsync(acme.App, OrganizationDomainState.Lost, acme.Domain);
        await AssertEntersWithPasswordAsync(acme, person);

        // And it comes back with the domain.
        await SetDomainsAsync(acme.App, OrganizationDomainState.Verified, acme.Domain);
        await AssertIsRequiredAsync(acme, person);
    }

    /// <summary>Another name in the same company: she is in the same place as the colleague who kept theirs.</summary>
    [Fact]
    public async Task ChangedEmail_InsideTheDomain_IsLiftedWithIt()
    {
        var acme = await RequiringAsync();
        await SetDomainsAsync(acme.App, OrganizationDomainState.Verified, $"{Guid.NewGuid():N}.example");
        var ana = await InsideAsync(acme);
        var colleague = await PersonAsync(On, $"luis@{acme.Domain}");
        await GiveAccessAsync(colleague, acme.App);
        ana = ana with { Email = await ChangeEmailAsync(acme, ana, "portal", $"ana.perez@{acme.Domain}") };
        foreach (var person in new[] { ana, colleague })
            await AssertIsRequiredAsync(acme, person);

        await SetDomainsAsync(acme.App, OrganizationDomainState.Lost, acme.Domain);

        foreach (var person in new[] { ana, colleague })
            await AssertEntersWithPasswordAsync(acme, person);
    }

    /// <summary>The last one that was of the organization counts, and one from outside takes nothing away.</summary>
    [Fact]
    public async Task ChangedEmail_AcrossDomains_KeepsTheLast()
    {
        var acme = await RequiringAsync();
        var another = $"{Guid.NewGuid():N}.example";
        await SetDomainsAsync(acme.App, OrganizationDomainState.Verified, another);
        var person = await InsideAsync(acme);
        Assert.Null(await KeptAsync());

        await ChangeAsync($"ana@mx.{another}");
        Assert.Equal(acme.Domain, await KeptAsync());
        await ChangeAsync(null);
        Assert.Equal($"mx.{another}", await KeptAsync());
        await ChangeAsync(null);
        Assert.Equal($"mx.{another}", await KeptAsync());

        await SetDomainsAsync(acme.App, OrganizationDomainState.Lost, acme.Domain);
        await AssertIsRequiredAsync(acme, person);
        await SetDomainsAsync(acme.App, OrganizationDomainState.Verified, acme.Domain);
        await SetDomainsAsync(acme.App, OrganizationDomainState.Lost, another);
        await AssertEntersWithPasswordAsync(acme, person);

        async Task ChangeAsync(string? email) => person = person with { Email = await ChangeEmailAsync(acme, person, "portal", email) };
        Task<string?> KeptAsync() => InDatabaseAsync(On, db => db.UserApplicationAccesses.Where(access => access.UserId == person.Id).Select(access => access.FormerOrganizationDomain).SingleAsync());
    }

    /// <summary>The organization took them out, and later invites them as somebody from outside: they begin again.</summary>
    [Fact]
    public async Task ChangedEmail_OfWhoeverIsInvitedAgain_IsForgotten()
    {
        var acme = await RequiringAsync("InviteOnly");
        var person = await InsideAsync(acme);
        person = person with { Email = await ChangeEmailAsync(acme, person, "portal") };
        await WithdrawAsync(acme, person);
        using var company = await CompanyOfAsync(acme);
        var invitation = await InviteAsync(company, person.Email);
        using var browser = BrowserOf(On);
        await SignInNormallyAsync(browser, person, acme.App, "password");

        await DataAsync(await InvitationSteps.AcceptAsync(browser, invitation));

        await AssertEntersAsync(browser, acme.App);
    }

    /// <summary>The company changes its domain: what counts is the last address that its provider gave them.</summary>
    [Fact]
    public async Task ChangedDomain_IsStillRequired()
    {
        var acme = await RequiringAsync();
        var person = await InsideAsync(acme);
        var subject = NewSubject();
        (await EnteredAsync(acme, new FakeUpstreamUser(subject, acme.Email))).Dispose();
        var domain = $"{Guid.NewGuid():N}.example";
        await SetDomainsAsync(acme.App, OrganizationDomainState.Verified, domain);
        (await EnteredAsync(acme, new FakeUpstreamUser(subject, $"ana@{domain}"))).Dispose();
        await SetDomainsAsync(acme.App, OrganizationDomainState.Lost, acme.Domain);

        using var browser = await SignedInAsync(person, acme.App);

        await AssertAsksForTheProviderAsync(acme, browser, InteractionId(await AuthorizeAsync(browser, acme.App)));
    }

    [Fact]
    public async Task OutsideGuest_EntersNormally()
    {
        var acme = await RequiringAsync("InviteOnly");
        using var company = await CompanyOfAsync(acme);
        // Somebody of another organization that requires its own.
        var beta = await RequiringAsync();
        var guest = await PersonAsync(On, beta.Email);
        (await EnteredAsync(beta, new FakeUpstreamUser(NewSubject(), beta.Email))).Dispose();
        var invitation = await InviteAsync(company, beta.Email);
        using var browser = BrowserOf(On);
        await SignInNormallyAsync(browser, guest, acme.App, "password");

        await DataAsync(await InvitationSteps.AcceptAsync(browser, invitation));

        await AssertEntersAsync(browser, acme.App);
        await AssertAsksForTheProviderAsync(beta, browser, InteractionId(await AuthorizeAsync(browser, beta.App)));
    }

    [Fact]
    public async Task OtherApplications_DoNotMind()
    {
        var acme = await RequiringAsync();
        var person = await InsideAsync(acme);
        foreach (var elsewhere in new[] { await RegisterExternalAsync(On), (await EmployerAsync(hosts)).App, await CreateInternalClientAsync(On) })
        {
            await GiveAccessAsync(person, elsewhere);
            using var browser = BrowserOf(On);
            await SignInNormallyAsync(browser, person, elsewhere, "password");
            await AssertEntersAsync(browser, elsewhere);
            // Neither does that session serve for the one that requires it.
            await AssertAsksForTheProviderAsync(acme, browser, InteractionId(await AuthorizeAsync(browser, acme.App)));
        }
    }

    [Theory]
    [InlineData("it is not required")]
    [InlineData("it is turned off")]
    [InlineData("the domain is lost")]
    [InlineData("the switch is off")]
    public async Task Nobody_IsObliged_When(string what)
    {
        var acme = await RequiringAsync();
        var person = await InsideAsync(acme);
        (await EnteredAsync(acme, new FakeUpstreamUser(NewSubject(), acme.Email))).Dispose();
        var host = what == "the switch is off" ? hosts.SwitchedOff : On;
        await (what switch
        {
            "it is not required" => RequireAsync(acme, false),
            "it is turned off" => TurnAsync(acme, on: false),
            "the domain is lost" => SetDomainsAsync(acme.App, OrganizationDomainState.Lost, acme.Domain),
            _ => Task.CompletedTask
        });

        using var browser = BrowserOf(host);
        await SignInNormallyAsync(browser, person, acme.App, "password");

        await AssertEntersAsync(browser, acme.App);
    }

    [Fact]
    public async Task Rule_FollowsTheOrganization()
    {
        var acme = await RequiringAsync();
        var (person, guest) = (await InsideAsync(acme), await CreatePersonAsync(On));
        var settings = new OrganizationSettings { SignOnEnabled = true };
        Task<bool> IsRequiredAsync(OrganizationPerson who) => InDatabaseAsync(On, db => OrganizationSignOnRules.IsRequiredAsync(db, settings, acme.Organization, who.Id, CancellationToken.None));

        Assert.Equal((true, false), (await IsRequiredAsync(person), await IsRequiredAsync(guest)));
        await ChangeStatusAsync(acme.App, OrganizationStatusChange.Suspension);
        Assert.False(await IsRequiredAsync(person));
    }

    // --- What no session reaches ----------------------------------------------------------------

    /// <summary>The provider never gives this level, and a passkey is not the provider: asking for either would never end.</summary>
    [Fact]
    public async Task PasskeyLevel_IsDenied_NotLooped()
    {
        var acme = await RequiringAsync();
        var person = await InsideAsync(acme);
        var ana = new FakeUpstreamUser(NewSubject(), acme.Email);

        // Once they come back from the provider, in the same request.
        using var browser = BrowserOf(On);
        var interaction = InteractionId(await AuthorizeAsync(browser, acme.App, acr: PhishingResistant));
        await SignInWithProviderAsync(acme, browser, interaction, ana, acme.Connection);
        Assert.Equal("ACCESS_DENIED", await ErrorCodeAsync(await browser.PostAsync($"/oauth/interactions/{interaction}/step-up", null)));
        Assert.Equal("access_denied", (await AnswerAsync(await CompleteAsync(browser, interaction)))["error"]);
        foreach (var prompt in new[] { "none", null })
            Assert.Equal("access_denied", Answer(await AuthorizeAsync(browser, acme.App, prompt: prompt, acr: PhishingResistant))["error"]);

        // With a session of their own, without going there.
        var visits = acme.Oidc.Visits.Count;
        using var normal = BrowserOf(On);
        interaction = InteractionId(await AuthorizeAsync(normal, acme.App, acr: PhishingResistant));
        await SignInNormallyAsync(normal, person, acme.App, "password");
        var details = await DetailsAsync(normal, interaction);
        Assert.Equal((false, false, JsonValueKind.Null), (Is(details, "requiresReauthentication"), Is(details, "requiresConsent"), details.GetProperty("requiredProvider").ValueKind));
        Assert.Equal("access_denied", (await AnswerAsync(await CompleteAsync(normal, interaction, consent: null)))["error"]);
        foreach (var prompt in new[] { "none", null })
            Assert.Equal("access_denied", Answer(await AuthorizeAsync(normal, acme.App, prompt: prompt, acr: PhishingResistant))["error"]);
        Assert.Equal(visits, acme.Oidc.Visits.Count);
    }

    /// <summary>Whoever runs the provider of one organization does not learn whom another one obliges.</summary>
    [Fact]
    public async Task SessionOfAnotherOrganization_IsNotToldOfIt()
    {
        var (acme, beta) = (await RequiringAsync(), await EmployerAsync(hosts));
        var person = await InsideAsync(acme);
        var subject = NewSubject();
        using var browser = await EnteredAsync(beta, new FakeUpstreamUser(subject, beta.Email));
        // The same person, with an address of each.
        await InDatabaseAsync(On, async db =>
        {
            (await db.ExternalIdentityProviders.SingleAsync(link => link.ProviderUserId == OrganizationSignOnIdentities.SubjectKey(beta.Oidc.Issuer, subject))).UserId = person.Id;
            return await db.SaveChangesAsync();
        });
        using var again = await EnteredAsync(beta, new FakeUpstreamUser(subject, beta.Email));

        var details = await DetailsAsync(again, InteractionId(await AuthorizeAsync(again, acme.App)));

        Assert.Equal((true, JsonValueKind.Null), (Is(details, "requiresReauthentication"), details.GetProperty("requiredProvider").ValueKind));
        Assert.Equal(person.Id, details.GetProperty("external").GetProperty("personId").GetGuid());
    }

    // --- When it has to be turned off ------------------------------------------------------------

    /// <summary>The provider fails, and the browser only has the session that it opened this morning.</summary>
    [Fact]
    public async Task AdministratorOfTheOrganization_StillOpensThePanel()
    {
        var acme = await RequiringAsync();
        using var company = await CompanyOfAsync(acme, acme.Email);
        var administrator = company.Administrator;
        await GiveAccessAsync(administrator, acme.App);
        using var browser = await EnteredAsync(acme, new FakeUpstreamUser(NewSubject(), acme.Email));
        var secret = await EnableTotpAsync(On, administrator);
        var (panel, visits) = (PanelOf(On), acme.Oidc.Visits.Count);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/organizations")).StatusCode);

        // The address is of the company, and the sign-in of the panel does not send it to its provider.
        Assert.False(Is(await DiscoverAsync(browser, panel, acme.Email), "federated"));
        var pending = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(administrator, panel)));
        UseCsrf(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/mfa", new { mfaPendingToken = Text(pending, "mfaPendingToken"), totpCode = TestTotp.Code(secret) })));

        Assert.True((await browser.GetAsync($"/api/organizations/{acme.Organization}/sign-on")).IsSuccessStatusCode);
        // That session does not open the application either, until it is turned off.
        Assert.Equal("login_required", Answer(await AuthorizeAsync(browser, acme.App, prompt: "none"))["error"]);
        await browser.AddReauthenticationProofAsync(administrator.Password, "organization.sign-on.change");
        Assert.False(Is(await DataAsync(await browser.PostAsync($"/api/organizations/{acme.Organization}/sign-on/deactivate", null)), "isActive"));
        await AssertEntersAsync(browser, acme.App);
        Assert.Equal(visits, acme.Oidc.Visits.Count);
    }

    [RelationalFact]
    public async Task LostDomain_LiftsIt_AndTheNoticeSaysSo()
    {
        foreach (var signOn in new[] { "required", "active", "off", "covered by another" })
            await CheckLostDomainAsync(signOn);
    }

    private async Task CheckLostDomainAsync(string signOn)
    {
        var host = hosts.SqlServer;
        var acme = await RequiringAsync(host: host);
        using var company = await CompanyOfAsync(acme, $"jefa@{Guid.NewGuid():N}.example");
        var person = await InsideAsync(acme);
        if (signOn == "active")
            await RequireAsync(acme, false);
        if (signOn == "off")
            await TurnAsync(acme, on: false);
        var name = signOn == "covered by another" ? $"mx.{acme.Domain}" : acme.Domain;
        await SetDomainsAsync(acme.App, OrganizationDomainState.Verified, name);
        var now = DateTime.UtcNow;
        await InDatabaseAsync(host, async db =>
        {
            await db.OrganizationDomains.ExecuteUpdateAsync(setters => setters.SetProperty(item => item.NextCheckAt, (DateTime?)null));
            var domain = await db.OrganizationDomains.SingleAsync(item => item.OrganizationId == acme.Organization && item.Name == name);
            (domain.FailedChecks, domain.AnsweredAt, domain.NextCheckAt) = (OrganizationDomains.MissesToLose - 1, now.AddDays(-7), now.AddMinutes(-1));
            return await db.SaveChangesAsync();
        });

        // The record is published nowhere.
        var review = ActivatorUtilities.CreateInstance<OrganizationDomainReview>(host.Services, new TestDomainRecords(), NullLogger<OrganizationDomainReview>.Instance);
        Assert.Equal(1, await review.RunDueAsync(CancellationToken.None));

        var told = Assert.Single(await MailsAsync(host, company.Administrator.Email), mail => mail.ApplicationName == $"El dominio {name} dejó de estar comprobado").Secret;
        Assert.Equal(signOn is "required" or "active", told.Contains($"Las personas con correo de {name} dejan de entrar con el inicio de sesión de la empresa"));
        Assert.Equal(signOn == "required", told.Contains("ya no se les exige"));
        // It would not be true.
        Assert.Equal(signOn is "off" or "covered by another", told.Contains("todo sigue funcionando igual"));
        using var browser = await SignedInAsync(person, acme.App);
        if (signOn == "covered by another")
            await AssertAsksForTheProviderAsync(acme, browser, InteractionId(await AuthorizeAsync(browser, acme.App)));
        else
            await AssertEntersAsync(browser, acme.App);
    }

    // --- Steps ----------------------------------------------------------------------------------

    private async Task<Employer> RequiringAsync(string entry = "Open", WebApplicationFactory<Program>? host = null)
    {
        var acme = await EmployerAsync(hosts, entry, host: host);
        await RequireAsync(acme);
        return acme;
    }

    private static Task RequireAsync(Employer acme, bool isRequired = true) => InDatabaseAsync(acme.App.Host, async db =>
    {
        (await db.OrganizationSignOns.SingleAsync(item => item.OrganizationId == acme.Organization)).IsRequired = isRequired;
        return await db.SaveChangesAsync();
    });

    /// <summary>An employee with an account, a password and access to the application.</summary>
    private static async Task<OrganizationPerson> InsideAsync(Employer acme)
    {
        var person = await PersonAsync(acme.App.Host, acme.Email);
        await GiveAccessAsync(person, acme.App);
        return person;
    }

    /// <summary>The panel of the organization, in the hands of another administrator of whom the password is known.</summary>
    private static async Task<Company> CompanyOfAsync(Employer acme, string? email = null)
    {
        var host = acme.App.Host;
        var administrator = await PersonAsync(host, email ?? $"jefa-{Guid.NewGuid():N}@example.com");
        await InDatabaseAsync(host, db =>
        {
            db.OrganizationMembers.Add(new OrganizationMember
            {
                Id = Guid.NewGuid(), OrganizationId = acme.Organization, UserId = administrator.Id, Role = OrganizationMemberRole.Administrator, CreatedAt = DateTime.UtcNow
            });
            return db.SaveChangesAsync();
        });
        return new Company(acme.App, acme.Organization, administrator, await PanelClientAsync(host, administrator));
    }

    private static async Task SignInNormallyAsync(HttpClient browser, OrganizationPerson person, ExternalApp app, string method)
    {
        switch (method)
        {
            case "password":
                UseCsrf(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(person, app))));
                return;
            case "link":
                await ConfigureAsync(app, settings => settings.AllowMagicLink = true);
                // Asking for it says nothing, and sends it as always.
                Assert.True((await browser.PostAsJsonAsync("/api/auth/magic-link/request", new { person.Email, applicationCode = app.Code })).IsSuccessStatusCode);
                var token = Assert.Single(await MailsAsync(app.Host, person.Email), mail => mail.Kind == "magic-link").Secret;
                UseCsrf(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/magic-link", new { token })));
                return;
            default:
                using (var passkey = new TestPasskey())
                {
                    await using var scope = app.Host.Services.CreateAsyncScope();
                    var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                    Assert.True((await users.AddOrUpdatePasskeyAsync((await users.FindByIdAsync(person.Id.ToString()))!, passkey.ToStoredCredential())).Succeeded);
                    var options = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/passkey/options", new BeginPasskeyLoginRequest { ApplicationCode = app.Code, Email = person.Email }));
                    UseCsrf(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/passkey/complete", new CompletePasskeyLoginRequest
                    {
                        InteractionId = Text(options, "interactionId"), CredentialJson = passkey.Assert(options.GetProperty("publicKey"), person.Id)
                    })));
                }
                return;
        }
    }

    /// <summary>In this browser, for a request that is already there.</summary>
    private static async Task SignInWithProviderAsync(Employer acme, HttpClient browser, string interaction, FakeUpstreamUser user, Guid provider)
    {
        var start = Text(await DataAsync(await StartAsync(browser, provider, new { interactionId = interaction })), "redirectUrl");
        UseCsrf(browser, await DataAsync(await FinishAsync(browser, await AnswerAsync(acme, start, user), interaction)));
    }

    private static async Task<string> ChangeEmailAsync(Employer acme, OrganizationPerson person, string way, string? email = null)
    {
        var (host, personal) = (acme.App.Host, email ?? $"ana-{Guid.NewGuid():N}@gmail.example");
        if (way == "provisioning")
        {
            using var directory = await DirectoryAsync(host, person);
            var renamed = await directory.PatchAsync($"/scim/v2/Users/{person.Id}", new StringContent(JsonSerializer.Serialize(new
            {
                schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:PatchOp" }, Operations = new[] { new { op = "replace", path = "userName", value = personal } }
            }), Encoding.UTF8, "application/scim+json"));
            Assert.True(renamed.IsSuccessStatusCode, await renamed.Content.ReadAsStringAsync());
            return personal;
        }
        using var portal = await SignedInAsync(person, acme.App);
        await ChangeEmailAsync(host, portal, person, personal);
        return personal;
    }

    private static async Task ChangeEmailAsync(WebApplicationFactory<Program> host, HttpClient portal, OrganizationPerson person, string personal)
    {
        await portal.AddReauthenticationProofAsync(person.Password, "account.change-email");
        Assert.True((await portal.PostAsJsonAsync("/api/auth/email-change/request", new { newEmail = personal })).IsSuccessStatusCode);
        var mail = Assert.Single(await MailsAsync(host, personal));
        Assert.True((await portal.PostAsJsonAsync("/api/auth/email-change/confirm", new { userId = person.Id, newEmail = personal, token = mail.Secret, password = person.Password })).IsSuccessStatusCode);
    }

    /// <summary>A directory that provisions AuthCenter itself: no other may change the address of somebody with more applications.</summary>
    private static async Task<HttpClient> DirectoryAsync(WebApplicationFactory<Program> host, OrganizationPerson person)
    {
        var token = $"acp_{Guid.NewGuid():N}";
        await InDatabaseAsync(host, async db =>
        {
            var authCenter = await db.ApplicationSystems.Where(item => item.Code == DomainConstants.SystemCodes.AuthCenter).Select(item => item.Id).SingleAsync();
            db.UserApplicationAccesses.Add(new UserApplicationAccess { Id = Guid.NewGuid(), UserId = person.Id, ApplicationSystemId = authCenter, IsActive = true, CreatedAt = DateTime.UtcNow });
            db.ProvisioningTokens.Add(new ProvisioningToken
            {
                Id = Guid.NewGuid(), ApplicationSystemId = authCenter, Name = token, TokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))),
                ScopesJson = """["scim.users.read","scim.users.write"]""", CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddHours(1)
            });
            return await db.SaveChangesAsync();
        });
        var directory = host.CreateClient();
        directory.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return directory;
    }

    // --- Expectations --------------------------------------------------------------------------

    /// <summary>It counts as no session there, and the page knows which button to show.</summary>
    private static async Task AssertAsksForTheProviderAsync(Employer acme, HttpClient browser, string interaction)
    {
        var details = await DetailsAsync(browser, interaction);
        Assert.Equal((true, false), (Is(details, "requiresReauthentication"), Is(details, "requiresConsent")));
        var provider = details.GetProperty("requiredProvider");
        Assert.Equal((acme.Connection.ToString(), acme.Name, "Oidc"), (Text(provider, "id"), Text(provider, "name"), Text(provider, "protocol")));
        // Whether they could enter is for the provider's sign-in to find out.
        Assert.Equal((false, JsonValueKind.Null), (Is(details.GetProperty("external"), "isFirstEntry"), details.GetProperty("external").GetProperty("blockedCode").ValueKind));
        foreach (var consent in new bool?[] { true, false, null })
            Assert.Equal(LoginRequired, await ErrorCodeAsync(await CompleteAsync(browser, interaction, consent)));
        Assert.Equal(LoginRequired, await ErrorCodeAsync(await browser.PostAsync($"/oauth/interactions/{interaction}/step-up", null)));
    }

    /// <summary>With their password, in a browser of their own.</summary>
    private static async Task AssertIsRequiredAsync(Employer acme, OrganizationPerson person)
    {
        using var browser = await SignedInAsync(person, acme.App);
        Assert.Equal("login_required", Answer(await AuthorizeAsync(browser, acme.App, prompt: "none"))["error"]);
        await AssertAsksForTheProviderAsync(acme, browser, InteractionId(await AuthorizeAsync(browser, acme.App)));
    }

    private static async Task AssertEntersWithPasswordAsync(Employer acme, OrganizationPerson person)
    {
        using var browser = await SignedInAsync(person, acme.App);
        await AssertEntersAsync(browser, acme.App);
    }

    private static async Task AssertNothingWasGivenAsync(Employer acme, Guid userId) => await InDatabaseAsync(acme.App.Host, async db =>
    {
        Assert.False(await db.UserApplicationAccesses.AnyAsync(access => access.UserId == userId && access.ApplicationSystemId == acme.App.Id));
        Assert.False(await db.OAuthConsentGrants.AnyAsync(consent => consent.UserId == userId));
        Assert.False(await db.OAuthAuthorizationCodes.AnyAsync(code => code.UserId == userId));
        return true;
    });

    private static async Task AssertEntersAsync(HttpClient browser, ExternalApp app)
    {
        var location = await AuthorizeAsync(browser, app);
        if (location.StartsWith("/login", StringComparison.Ordinal))
            location = Text(await DataAsync(await CompleteAsync(browser, InteractionId(location))), "redirectUrl");
        Assert.NotEmpty(Answer(location)["code"].ToString());
    }

    private static async Task AssertOpensThePortalAsync(HttpClient browser, string email)
    {
        Assert.Equal(email, Text(await DataAsync(await browser.GetAsync("/api/auth/me")), "email"));
        foreach (var path in new[] { "/api/auth/sessions", "/api/auth/external-providers", "/api/auth/mfa/status", "/oauth/consents" })
            Assert.True((await browser.GetAsync(path)) is { IsSuccessStatusCode: true }, path);
    }
}

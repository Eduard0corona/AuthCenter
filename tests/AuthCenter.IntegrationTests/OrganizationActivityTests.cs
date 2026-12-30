using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Domain.Events;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.InvitationSteps;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// What an organization sees of what happens in it, and of whom. Who may ask for it is
/// <see cref="OrganizationIsolationTests"/>.
/// </summary>
public sealed class OrganizationActivityTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string Gone = "Gone";
    private const string AuthCenterItself = "AuthCenter";

    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

    // --- The closed list -----------------------------------------------------------------------

    /// <summary>A new event of organizations is not shown until somebody decides whether it is, and whom it names.</summary>
    [Fact]
    public void EveryOrganizationEvent_IsShownOrHiddenOnPurpose()
    {
        var classified = OrganizationActivity.Shown.Keys.Concat(OrganizationActivity.Hidden).ToList();

        Assert.Equal([], EventTypes.All.Select(item => item.Type).Where(type => type.StartsWith("ORGANIZATION_", StringComparison.Ordinal)).Except(classified));
        Assert.Equal(classified.Count, classified.Distinct().Count());
        Assert.All(classified, type => Assert.True(EventTypes.IsKnown(type), type));
        Assert.Equal(
            ["APPLICATION_JOINED", "APPLICATION_LEFT", "LOGIN_FAILED", "LOGIN_LOCKED_OUT", "OAUTH_AUTHORIZATION_GRANTED"],
            OrganizationActivity.Shown.Keys.Where(type => !type.StartsWith("ORGANIZATION_", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
    }

    [Fact] public Task Changes_SayWhoMadeThem_AndToWhom() => CheckChangesAsync(On, AuthCenterWebApplicationFactory.AdminEmail, AuthCenterWebApplicationFactory.AdminPassword);
    [RelationalFact] public Task Changes_SayWhoMadeThem_AndToWhom_OnSqlServer() => CheckChangesAsync(hosts.SqlServer, SqlServerWebApplicationFactory.AdminEmail, SqlServerWebApplicationFactory.AdminPassword);

    private static async Task CheckChangesAsync(WebApplicationFactory<Program> root, string adminEmail, string adminPassword)
    {
        await using var host = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<IDomainRecords>(new TestDomainRecords { Otherwise = DomainRecordResult.Found })));
        using var company = await CompanyAsync(host);
        var (ana, person, colleague, guest, appointed) = (company.Administrator, await CreatePersonAsync(host), await CreatePersonAsync(host), await CreatePersonAsync(host), await CreatePersonAsync(host));
        using var console = await ConsoleAsync(host, adminEmail, adminPassword);
        await GiveAccessAsync(person, company.App);
        await InDatabaseAsync(host, async db =>
        {
            db.OrganizationMembers.Add(new OrganizationMember { Id = Guid.NewGuid(), OrganizationId = company.Organization, UserId = colleague.Id, Role = OrganizationMemberRole.Reader, CreatedAt = DateTime.UtcNow });
            return await db.SaveChangesAsync();
        });
        var (application, organization) = (Application(company), $"/api/organizations/{company.Organization}");
        var domain = $"{Guid.NewGuid():N}.example";

        await DataAsync(await company.Client.PutAsJsonAsync($"{application}/access", new { entry = "InviteOnly", allowPassword = true }));
        await DataAsync(await company.Client.PutAsJsonAsync($"{application}/appearance", new { name = "Tienda", primaryColor = "#2563EB", backgroundColor = "#F8FAFC" }));
        await DataAsync(await company.Client.PutAsJsonAsync($"{application}/connection", new { redirectUris = new[] { $"https://{domain}/signin" }, postLogoutRedirectUris = Array.Empty<string>(), allowedOrigins = Array.Empty<string>() }));
        await ProvedAsync("organization.application.rotate-secret", () => company.Client.PostAsync($"{application}/rotate-secret", null));
        await ProvedAsync("organization.application.deactivate", () => company.Client.PostAsync($"{application}/deactivate", null));
        await DoneAsync(company.Client.PostAsync($"{application}/activate", null));
        var domainId = (await DataAsync(await company.Client.PostAsJsonAsync($"{organization}/domains", new { name = domain }))).GetProperty("id").GetGuid();
        await DoneAsync(company.Client.PostAsync($"{organization}/domains/{domainId}/check", null));
        var seen = await DataAsync(await company.Client.GetAsync(application));
        var (connectionVersion, version) = (seen.GetProperty("connectionVersion").GetInt64(), seen.GetProperty("version").GetInt64());
        await ProvedAsync("organization.application.promote", () => company.Client.PostAsJsonAsync($"{application}/promote", new { connectionVersion, version }));
        var (sales, shopping) = (await CreateRoleAsync(company, "Ventas"), await CreateRoleAsync(company, "Compras"));
        await DoneAsync(SetRolesAsync(company, person, sales, shopping));
        await DoneAsync(SetRolesAsync(company, person));
        await DoneAsync(CancelAsync(company, await InviteAsync(company, guest.Email, sales)));
        await DoneAsync(company.Client.DeleteAsync($"{application}/roles/{shopping}"));
        await DoneAsync(RemoveAsync(company, person));
        using (var browser = await SignedInAsync(guest, await InternalAsync(host, guest)))
            await DataAsync(await AcceptAsync(browser, await InviteToTeamAsync(company, guest.Email)));
        await ProvedAsync("organization.member.change", () => company.Client.PutAsJsonAsync($"{organization}/members/{colleague.Id}", new { role = "Administrator" }));
        using (var panel = await PanelClientAsync(host, colleague))
        {
            await panel.AddReauthenticationProofAsync(colleague.Password, "organization.member.change");
            await DoneAsync(panel.PutAsJsonAsync($"{organization}/members/{colleague.Id}", new { role = "Reader" }));
        }
        await ProvedAsync("organization.member.change", () => company.Client.DeleteAsync($"{organization}/members/{colleague.Id}"));
        await AdministerAsync("suspend", new { reason = "Reported" });
        await AdministerAsync("reactivate", new { reason = "Solved" });
        await AdministerAsync("administrators", new { email = appointed.Email, reason = "Asked by phone" });
        await InDatabaseAsync(host, async db =>
        {
            // What the weekly check of the domains records.
            db.AddAudit("ORGANIZATION_DOMAIN_LOST", company.Organization, null, nameof(OrganizationDomain), domainId, new { Name = domain, applications = new[] { "Tienda" } }, DateTime.UtcNow);
            return await db.SaveChangesAsync();
        });

        const string App = "Tienda";
        Assert.Equal(new (string, string?, string?, string?, string?)[]
        {
            ("DomainLost", null, AuthCenterItself, null, domain),
            ("AdministratorAppointed", null, AuthCenterItself, appointed.Email, null),
            ("OrganizationReactivated", null, AuthCenterItself, null, null),
            ("OrganizationSuspended", null, AuthCenterItself, null, null),
            ("MemberRemoved", null, ana.Email, colleague.FullName, null),
            // They did it themselves.
            ("MemberRoleChanged", null, null, colleague.FullName, "Reader"),
            ("MemberRoleChanged", null, ana.Email, colleague.FullName, "Administrator"),
            ("MemberJoined", null, null, guest.Email, "Reader"),
            ("InvitationSent", null, ana.Email, null, "Reader"),
            ("PersonRemoved", App, ana.Email, person.FullName, null),
            ("RoleDeleted", App, ana.Email, null, "Compras"),
            ("InvitationCanceled", App, ana.Email, null, "Ventas"),
            ("InvitationSent", App, ana.Email, null, "Ventas"),
            ("PersonRolesChanged", App, ana.Email, person.FullName, null),
            ("PersonRolesChanged", App, ana.Email, person.FullName, "Compras, Ventas"),
            ("RoleCreated", App, ana.Email, null, "Compras"),
            ("RoleCreated", App, ana.Email, null, "Ventas"),
            ("ApplicationPromoted", App, ana.Email, null, null),
            ("DomainVerified", null, ana.Email, null, domain),
            ("DomainAdded", null, ana.Email, null, domain),
            ("ApplicationActivated", App, ana.Email, null, null),
            ("ApplicationDeactivated", App, ana.Email, null, null),
            ("ApplicationSecretRotated", App, ana.Email, null, null),
            ("ApplicationConnectionChanged", App, ana.Email, null, null),
            ("ApplicationAppearanceChanged", App, ana.Email, null, null),
            ("ApplicationAccessChanged", App, ana.Email, null, null),
            ("ApplicationCreated", App, ana.Email, null, null)
        }, await SeenAsync(company));

        async Task ProvedAsync(string purpose, Func<Task<HttpResponseMessage>> change)
        {
            await company.Client.AddReauthenticationProofAsync(ana.Password, purpose);
            await DoneAsync(change());
        }

        async Task AdministerAsync(string action, object request)
        {
            await console.AddReauthenticationProofAsync(adminPassword, "admin.organization.change");
            await DoneAsync(console.PostAsJsonAsync($"/api/organization-administration/{company.Organization}/{action}", request));
        }
    }

    /// <summary>Whoever creates it and whoever closes it are of the organization; whoever opens it again is not.</summary>
    [Fact]
    public async Task CreatingClosingAndReopening_AreShown()
    {
        var ana = await CreatePersonAsync(On);
        using var panel = await PanelClientAsync(On, ana);
        var id = (await DataAsync(await panel.PostAsJsonAsync("/api/organizations", new { name = $"Acme {Guid.NewGuid():N}", acceptedTermsVersion = "2026-12" }))).GetProperty("id").GetGuid();
        await panel.AddReauthenticationProofAsync(ana.Password, "organization.close");
        await DoneAsync(panel.PostAsync($"/api/organizations/{id}/close", null));
        using var console = await AdministratorAsync(On);
        await console.AddReauthenticationProofAsync(AuthCenterWebApplicationFactory.AdminPassword, "admin.organization.change");
        await DoneAsync(console.PostAsJsonAsync($"/api/organization-administration/{id}/reopen", new { reason = "Asked for" }));

        Assert.Equal(
            [("OrganizationReopened", null, AuthCenterItself, null, null), ("OrganizationClosed", null, ana.Email, null, null), ("OrganizationCreated", null, ana.Email, null, null)],
            Seen(await DataAsync(await panel.GetAsync($"/api/organizations/{id}/activity"))));
    }

    /// <summary>An event that is not in the list is not shown, whatever organization it carries.</summary>
    [Fact]
    public async Task WhatIsNotInTheList_IsNotShown()
    {
        using var company = await CompanyAsync(On);
        await InDatabaseAsync(On, async db =>
        {
            foreach (var type in EventTypes.All.Select(item => item.Type).Append("SOMETHING_NEW").Where(type => !OrganizationActivity.Shown.ContainsKey(type)))
                db.AddAudit(type, company.Organization, company.Administrator.Id, "Something", Guid.NewGuid(), new { secret = "unseen" }, DateTime.UtcNow, company.App.Code);
            return await db.SaveChangesAsync();
        });

        Assert.Equal(["ApplicationCreated"], Kinds(await ActivityAsync(company)));
    }

    // --- Entering ------------------------------------------------------------------------------

    /// <summary>The first time they join and enter; silent requests are not entries that anybody made.</summary>
    [Fact]
    public async Task Entries_AreShown_UnlessSilent()
    {
        using var company = await CompanyAsync(On, "Open");
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInAsync(person, company.App);

        await EnterAndExchangeAsync(browser, company.App);
        Assert.NotEmpty(Answer(await AuthorizeAsync(browser, company.App, prompt: "none"))["code"].ToString());
        Assert.Equal(["PersonEntered", "PersonJoined"], Kinds(await ActivityAsync(company)).Take(2));

        Assert.NotEmpty(Answer(await AuthorizeAsync(browser, company.App))["code"].ToString());

        var (_, name) = await NamesAsync(company);
        Assert.Equal(
            [("PersonEntered", name, null, person.Email, null), ("PersonEntered", name, null, person.Email, null), ("PersonJoined", name, null, person.Email, null)],
            (await SeenAsync(company)).Take(3));
        Assert.Equal(3, await InDatabaseAsync(On, db => db.AuditLogs.CountAsync(audit => audit.UserId == person.Id && audit.Action == "OAUTH_AUTHORIZATION_GRANTED")));
    }

    /// <summary>Whoever was already in and accepts an invitation only gets its role: they do not join twice.</summary>
    [Fact]
    public async Task AcceptingAnInvitation_IsJoiningOnlyForWhoWasNotIn()
    {
        using var company = await CompanyAsync(On);
        var role = await CreateRoleAsync(company, "Ventas");
        var (invited, inside) = (await CreatePersonAsync(On), await CreatePersonAsync(On));
        foreach (var person in new[] { invited, inside })
        {
            var invitation = await InviteAsync(company, person.Email, role);
            if (person == inside)
                await GiveAccessAsync(inside, company.App);
            using var browser = await SignedInAsync(person, await InternalAsync(On, person));
            await DataAsync(await AcceptAsync(browser, invitation));
        }

        var seen = (await SeenAsync(company)).Where(item => item.Kind is "PersonJoined" or "InvitationAccepted").Select(item => (item.Kind, item.Person, item.Detail));

        Assert.Equal([("InvitationAccepted", inside.Email, "Ventas"), ("PersonJoined", invited.Email, "Ventas")], seen);
    }

    /// <summary>A reader who accepts being an administrator was made one by whoever invited them, not by themselves.</summary>
    [Fact]
    public async Task AcceptingAnotherRoleInTheTeam_IsAcceptingAnInvitation()
    {
        using var company = await CompanyAsync(On);
        var reader = await CreatePersonAsync(On);
        var invitation = await InviteToTeamAsync(company, reader.Email, "Administrator");
        await AddMemberAsync(company, reader, OrganizationMemberRole.Reader);
        using var browser = await SignedInAsync(reader, await InternalAsync(On, reader));

        await DataAsync(await AcceptAsync(browser, invitation));

        Assert.Equal([("InvitationAccepted", null, null, reader.Email, "Administrator"), ("InvitationSent", null, company.Administrator.Email, null, "Administrator")], (await SeenAsync(company)).Take(2));
    }

    [Fact] public Task FailedSignIns_OnlyOfWhoIsIn() => CheckFailedAsync(On);
    [RelationalFact] public Task FailedSignIns_OnlyOfWhoIsIn_OnSqlServer() => CheckFailedAsync(hosts.SqlServer);

    private static async Task CheckFailedAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host, "Open");
        using var other = await AnotherApplicationAsync(company);
        var (inside, outside, elsewhere, withdrawn) = (await CreatePersonAsync(host), await CreatePersonAsync(host), await CreatePersonAsync(host), await CreatePersonAsync(host));
        await GiveAccessAsync(inside, company.App);
        await GiveAccessAsync(elsewhere, other.App);
        await GiveAccessAsync(withdrawn, company.App, active: false);
        var nobody = new OrganizationPerson(Guid.Empty, "Nobody", NewEmail(), TestSecretGenerator.CreatePassword());
        using var browser = BrowserOf(host);

        foreach (var person in new[] { nobody, outside, elsewhere, withdrawn, inside })
            await FailAsync(person, "INVALID_CREDENTIALS");
        Assert.Equal([("SignInFailed", false, inside.Email)], await FailuresAsync());

        // Until the account is locked, which is told the same: it may be for what they did somewhere else.
        foreach (var person in new[] { outside, inside })
        {
            for (var attempt = 0; attempt < 3; attempt++)
                await FailAsync(person, "INVALID_CREDENTIALS");
            await FailAsync(person, "ACCOUNT_LOCKED");
            await FailAsync(person, "ACCOUNT_LOCKED");
        }
        var failures = await FailuresAsync();
        Assert.True(failures.Count > 4);
        Assert.Contains(await AuditAsync(company, "LOGIN_LOCKED_OUT"), audit => audit.UserId == inside.Id);

        // Nor when the application takes no passwords, and nobody looks at the one that was sent.
        await ConfigureAsync(company.App, settings => settings.AllowPasswordLogin = false);
        foreach (var person in new[] { nobody, outside, elsewhere, withdrawn, inside })
            await FailAsync(person, "PASSWORD_LOGIN_DISABLED");
        Assert.Equal(failures.Count + 1, (await FailuresAsync()).Count);

        Assert.All(await FailuresAsync(), failure => Assert.Equal(("SignInFailed", false, inside.Email), failure));
        // The console has them all, and whom they were of only if it knew before.
        var stored = await InDatabaseAsync(host, db => db.AuditLogs.AsNoTracking().Where(audit => audit.ApplicationCode == company.App.Code && audit.Action == "LOGIN_FAILED").ToListAsync());
        Assert.All(stored, audit => Assert.Equal(audit.UserId == inside.Id || audit.MetadataJson!.Contains(inside.Id.ToString()), audit.OrganizationId == company.Organization));
        Assert.Single(stored, audit => audit.MetadataJson!.Contains("userId"));
        Assert.Contains(stored, audit => audit.UserId == outside.Id);
        Assert.Equal(6, stored.Count(audit => audit.UserId is null));

        async Task FailAsync(OrganizationPerson person, string code) =>
            Assert.Equal(code, await ErrorCodeAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(person with { Password = "Wrong" + person.Password }, company.App))));

        async Task<List<(string, bool, string?)>> FailuresAsync() => (await ActivityAsync(company)).GetProperty("events").EnumerateArray()
            .Where(item => !Is(item, "succeeded")).Select(item => (Text(item, "kind"), false, Named(item, "person"))).ToList();
    }

    /// <summary>With the right password too: an account that is off, one that is not confirmed, an application that is off, and a second factor that locks.</summary>
    [Fact]
    public async Task EveryReasonToFail_IsShown_WithoutSayingWhich()
    {
        using var company = await CompanyAsync(On, "Open");
        var (off, unconfirmed, locked, person) = (await CreatePersonAsync(On), await CreatePersonAsync(On, emailConfirmed: false), await CreatePersonAsync(On), await CreatePersonAsync(On));
        foreach (var somebody in new[] { off, unconfirmed, locked, person })
            await GiveAccessAsync(somebody, company.App);
        await InDatabaseAsync(On, async db =>
        {
            (await db.Users.SingleAsync(user => user.Id == off.Id)).IsActive = false;
            return await db.SaveChangesAsync();
        });
        using var browser = BrowserOf(On);

        await FailAsync(off, "INVALID_CREDENTIALS");
        await FailAsync(unconfirmed, "EMAIL_NOT_CONFIRMED");
        await EnableTotpAsync(On, locked);
        string? code = null;
        for (var attempt = 0; attempt < 10 && code != "ACCOUNT_LOCKED"; attempt++)
        {
            var pending = Text(await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(locked, company.App))), "mfaPendingToken");
            for (var guess = 0; guess < 3 && code != "ACCOUNT_LOCKED"; guess++)
                code = await ErrorCodeAsync(await browser.PostAsJsonAsync("/ui-api/session/mfa", new VerifyMfaRequest { MfaPendingToken = pending, TotpCode = "000000" }));
        }
        Assert.Equal("ACCOUNT_LOCKED", code);
        await company.Client.AddReauthenticationProofAsync(company.Administrator.Password, "organization.application.deactivate");
        await DoneAsync(company.Client.PostAsync($"{Application(company)}/deactivate", null));
        await FailAsync(person, "APP_NOT_FOUND");

        var events = (await ActivityAsync(company)).GetProperty("events").EnumerateArray().Where(item => Text(item, "kind") == "SignInFailed").ToList();
        Assert.Equal([person.Email, locked.Email, unconfirmed.Email, off.Email], events.Select(item => Named(item, "person")));
        Assert.All(events, item => Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (item.GetProperty("actor").ValueKind, item.GetProperty("detail").ValueKind)));

        async Task FailAsync(OrganizationPerson somebody, string expected) =>
            Assert.Equal(expected, await ErrorCodeAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(somebody, company.App))));
    }

    /// <summary>
    /// Anybody can cause a failure that is nobody's as often as they like: with somebody's address, they must not
    /// raise the risk that the access policies of every application see in them.
    /// </summary>
    [Theory]
    [InlineData("PasswordLoginDisabled")]
    [InlineData("UserNotFound")]
    public async Task FailuresThatNamedNobody_DoNotRaiseTheRisk(string reason)
    {
        using var company = await CompanyAsync(On, "Open");
        var person = await CreatePersonAsync(On);
        await GiveAccessAsync(person, company.App);
        if (reason == "PasswordLoginDisabled")
            await ConfigureAsync(company.App, settings => settings.AllowPasswordLogin = false);
        else
            await SetActiveAsync(false);
        using var browser = BrowserOf(On);

        for (var attempt = 0; attempt < 6; attempt++)
            Assert.False((await browser.PostAsJsonAsync("/ui-api/session/login", Login(person, company.App))).IsSuccessStatusCode);

        // The organization sees them all, and whose they were.
        Assert.Equal(Enumerable.Repeat(("SignInFailed", person.Email), 6), (await SeenAsync(company)).Take(6).Select(item => (item.Kind, item.Person!)));
        Assert.Equal(6, (await AuditAsync(company, "LOGIN_FAILED")).Count(audit => audit.UserId is null && audit.MetadataJson!.Contains(reason)));
        await SetActiveAsync(true);
        await using var scope = On.Services.CreateAsyncScope();
        var signals = await scope.ServiceProvider.GetRequiredService<IAuthenticationRiskService>().AssessAndRecordAsync(person.Id, ApplicationJoinHosts.ClientAddress, "SomeBrowser/1.0");
        Assert.Equal(["FIRST_OBSERVATION"], signals.ReasonCodes);

        Task SetActiveAsync(bool active) => InDatabaseAsync(On, async db =>
        {
            (await db.Users.SingleAsync(user => user.Id == person.Id)).IsActive = active;
            return await db.SaveChangesAsync();
        });
    }

    /// <summary>The credential changed while the session was being written.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SignInWithACredentialThatJustChanged_IsShownOnlyOfWhoIsIn(bool isIn)
    {
        var before = new BeforeSaving { When = db => db.ChangeTracker.Entries<RefreshToken>().Any(entry => entry.State == EntityState.Added) };
        await using var host = On.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(before))));
        using var company = await CompanyAsync(host, "Open");
        var person = await CreatePersonAsync(host);
        if (isIn)
            await GiveAccessAsync(person, company.App);
        before.Next = () => InDatabaseAsync(On, async db =>
        {
            (await db.Users.SingleAsync(user => user.Id == person.Id)).SecurityStamp = Guid.NewGuid().ToString("N");
            return await db.SaveChangesAsync();
        });
        using var browser = BrowserOf(host);

        Assert.Equal("INVALID_CREDENTIALS", await ErrorCodeAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(person, company.App))));

        Assert.Null(before.Next);
        Assert.Equal(isIn ? ["SignInFailed", "ApplicationAccessChanged", "ApplicationCreated"] : ["ApplicationAccessChanged", "ApplicationCreated"], Kinds(await ActivityAsync(company)));
    }

    /// <summary>One look at who is in the application, the same for everybody, so that the time does not tell them apart.</summary>
    [RelationalFact]
    public async Task FailedSignIns_AreLookedUpTheSame_WhoeverItIs()
    {
        var reads = new Reads();
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(reads))));
        using var company = await CompanyAsync(host, "Open");
        var internalApp = await InvitationSteps.InternalAsync(host);
        var (inside, outside) = (await CreatePersonAsync(host), await CreatePersonAsync(host));
        await GiveAccessAsync(inside, company.App);
        await GiveAccessAsync(inside, internalApp);
        var nobody = new OrganizationPerson(Guid.Empty, "Nobody", NewEmail(), TestSecretGenerator.CreatePassword());
        using var browser = BrowserOf(host);

        foreach (var person in new[] { nobody, outside, inside })
            Assert.Equal(1, (await CountAsync(person, company.App)).Accesses);
        // Without passwords it is all that is asked: not even whether there is an account.
        await ConfigureAsync(company.App, settings => settings.AllowPasswordLogin = false);
        foreach (var person in new[] { nobody, outside, inside })
            Assert.Equal((1, 0), await CountAsync(person, company.App));
        // An internal application asks nothing more than before.
        foreach (var person in new[] { nobody, inside })
            Assert.Equal(0, (await CountAsync(person, internalApp)).Accesses);

        async Task<(int Accesses, int Accounts)> CountAsync(OrganizationPerson person, ExternalApp app)
        {
            // Answered once before, so that nothing is asked only the first time.
            for (var time = 0; time < 2; time++)
            {
                reads.Begin();
                Assert.False((await browser.PostAsJsonAsync("/ui-api/session/login", Login(person with { Password = "Wrong" + person.Password }, app))).IsSuccessStatusCode);
            }
            return (reads.Of("UserApplicationAccesses"), reads.Of("AspNetUsers", without: "UserApplicationAccesses"));
        }
    }

    [Fact]
    public async Task WhatInternalApplicationsRecord_CarriesNoOrganization()
    {
        var app = await CreateInternalClientAsync(On);
        var person = await CreatePersonAsync(On);
        await GiveAccessAsync(person, app);
        using var browser = await SignedInAsync(person, app);
        Assert.NotEmpty(Answer(await AuthorizeAsync(browser, app))["code"].ToString());
        foreach (var somebody in new[] { person, person with { Email = NewEmail() } })
            await browser.PostAsJsonAsync("/ui-api/session/login", Login(somebody with { Password = "Wrong" }, app));

        var recorded = await InDatabaseAsync(On, db => db.AuditLogs.AsNoTracking().Where(audit => audit.ApplicationCode == app.Code).ToListAsync());

        Assert.Equal(2, recorded.Count(audit => audit.Action == "LOGIN_FAILED"));
        Assert.Single(recorded, audit => audit.Action == "OAUTH_AUTHORIZATION_GRANTED");
        Assert.All(recorded, audit => Assert.Null(audit.OrganizationId));
    }

    /// <summary>Signing in to AuthCenter for the application is not entering it: the organization does not learn that they were there.</summary>
    [Fact]
    public async Task WhoNeverAccepted_LeavesNoTrace()
    {
        using var company = await CompanyAsync(On, "Open");
        await ConfigureAsync(company.App, settings => settings.AllowMagicLink = true);
        var before = await ActivityAsync(company);
        var (person, invited) = (await CreatePersonAsync(On), await CreatePersonAsync(On));
        await InviteAsync(company, invited.Email);
        var newcomer = Newcomer(NewEmail());

        using (var browser = BrowserOf(On))
        {
            await browser.PostAsJsonAsync("/ui-api/session/login", Login(person with { Password = "Wrong" }, company.App));
            Assert.True((await browser.PostAsJsonAsync("/api/auth/magic-link/request", new MagicLinkRequest { Email = person.Email, ApplicationCode = company.App.Code })).IsSuccessStatusCode);
            Assert.True((await browser.PostAsJsonAsync("/ui-api/session/register",
                new RegisterRequest { FullName = newcomer.FullName, Email = newcomer.Email, Password = newcomer.Password, ApplicationCode = company.App.Code })).IsSuccessStatusCode);
            Assert.Equal("EMAIL_NOT_CONFIRMED", await ErrorCodeAsync(await browser.PostAsJsonAsync("/ui-api/session/login", Login(newcomer, company.App))));
        }
        foreach (var somebody in new[] { person, invited })
        {
            using var browser = await SignedInAsync(somebody, company.App);
            Assert.Equal("consent_required", Answer(await AuthorizeAsync(browser, company.App, prompt: "none"))["error"]);
            Assert.Equal("access_denied", (await AnswerAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, company.App)), consent: false)))["error"]);
        }

        var after = await ActivityAsync(company);
        Assert.Equal(["InvitationSent", .. Kinds(before)], Kinds(after));
        foreach (var trace in new[] { person, invited, newcomer }.SelectMany(somebody => new[] { somebody.Email, somebody.FullName }))
            Assert.DoesNotContain(trace, after.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    // --- Names ---------------------------------------------------------------------------------

    [Fact] public Task WhoLeft_HasNoName() => CheckWhoLeftAsync(On);
    [RelationalFact] public Task WhoLeft_HasNoName_OnSqlServer() => CheckWhoLeftAsync(hosts.SqlServer);

    private static async Task CheckWhoLeftAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host, "Open");
        using var other = await AnotherApplicationAsync(company);
        await DoneAsync(other.Client.PutAsJsonAsync($"{Application(other)}/access", new { entry = "Open", allowPassword = true }));
        var role = await CreateRoleAsync(company, "Ventas");
        // They work there too, and manage the application as any other member.
        var person = await CreatePersonAsync(host);
        await InDatabaseAsync(host, async db =>
        {
            db.OrganizationMembers.Add(new OrganizationMember { Id = Guid.NewGuid(), OrganizationId = company.Organization, UserId = person.Id, Role = OrganizationMemberRole.Administrator, CreatedAt = DateTime.UtcNow });
            return await db.SaveChangesAsync();
        });
        using var theirs = company with { Client = await PanelClientAsync(host, person) };
        using var browser = await SignedInAsync(person, company.App);
        await EnterAndExchangeAsync(browser, company.App);
        await DoneAsync(SetRolesAsync(company, person, role));
        await DoneAsync(SetRolesAsync(theirs, person));
        await CreateRoleAsync(theirs, "Compras");
        Assert.Equal(person.Email, (await SeenAsync(company)).First(item => item.Kind == "PersonEntered").Person);

        await RevokeConsentAsync(browser);
        await EnterAndExchangeAsync(browser, other.App);

        var seen = await SeenAsync(company, $"?applicationId={company.App.Id}");
        Assert.Equal(["PersonLeft", "RoleCreated", "PersonRolesChanged", "PersonRolesChanged", "PersonEntered", "PersonJoined", "RoleCreated"], seen.Select(item => item.Kind).Take(7));
        // As a person of the application, nobody; as a member of the team, themselves.
        Assert.Equal([Gone, null, Gone, Gone, Gone, Gone], seen.Take(6).Select(item => item.Person));
        Assert.Equal([null, person.Email, person.Email, company.Administrator.Email], seen.Take(4).Select(item => item.Actor));
        // In the other one, where they are, it is them: also in the list that has both.
        Assert.Equal([person.Email, person.Email, Gone, null, Gone, Gone, Gone, Gone], (await SeenAsync(company)).Take(8).Select(item => item.Person));

        // They are back, and it is them again.
        await EnterAndExchangeAsync(browser, company.App);
        Assert.DoesNotContain(await SeenAsync(company), item => item.Person == Gone);
    }

    [Fact] public Task WhoWasRemoved_KeepsIt() => CheckWhoWasRemovedAsync(On);
    [RelationalFact] public Task WhoWasRemoved_KeepsIt_OnSqlServer() => CheckWhoWasRemovedAsync(hosts.SqlServer);

    private static async Task CheckWhoWasRemovedAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host, "Open");
        var (person, gone) = (await CreatePersonAsync(host), await CreatePersonAsync(host));
        foreach (var somebody in new[] { gone, person })
        {
            using var browser = await SignedInAsync(somebody, company.App);
            await EnterAndExchangeAsync(browser, company.App);
            if (somebody == gone)
                await RevokeConsentAsync(browser);
            else
                await DoneAsync(RemoveAsync(company, person));
        }

        // What they do with their account afterwards is theirs: the organization is not told their new address.
        var address = NewEmail();
        await ChangeAddressAsync(host, person, address);
        var before = await ActivityAsync(company);
        var seen = Seen(before);
        Assert.Equal([person.FullName, person.FullName, person.FullName, Gone, Gone, Gone], seen.Take(6).Select(item => item.Person));
        AssertNoAddress(before, person.Email, address);
        Assert.Equal(("PersonRemoved", company.Administrator.Email), (seen[0].Kind, seen[0].Actor));

        foreach (var somebody in new[] { person, gone })
            await DeleteAccountAsync(host, somebody);

        var after = await ActivityAsync(company);
        Assert.Equal(Enumerable.Repeat(Gone, 6), Seen(after).Take(6).Select(item => item.Person));
        AssertNoNames(after, person, gone);
    }

    /// <summary>The same for whoever was in the team: what they did keeps their name, and the organization does not go on knowing their address.</summary>
    [Fact]
    public async Task FormerMembers_KeepOnlyTheirName()
    {
        using var company = await CompanyAsync(On);
        var member = await CreatePersonAsync(On);
        await AddMemberAsync(company, member);
        using (var theirs = company with { Client = await PanelClientAsync(On, member) })
            await CreateRoleAsync(theirs, "Ventas");
        Assert.Equal(member.Email, (await SeenAsync(company))[0].Actor);

        await company.Client.AddReauthenticationProofAsync(company.Administrator.Password, "organization.member.change");
        await DoneAsync(company.Client.DeleteAsync($"/api/organizations/{company.Organization}/members/{member.Id}"));
        var address = NewEmail();
        await ChangeAddressAsync(On, member, address);

        var activity = await ActivityAsync(company);
        Assert.Equal([("MemberRemoved", company.Administrator.Email, member.FullName), ("RoleCreated", member.FullName, null)], Seen(activity).Take(2).Select(item => (item.Kind, item.Actor, item.Person)));
        AssertNoAddress(activity, member.Email, address);
    }

    /// <summary>A directory or a provider may give an account its address for a name. Once they are out, it says no more than an address would.</summary>
    [Fact]
    public async Task WhoIsOut_WithAnAddressForAName_IsGone()
    {
        using var company = await CompanyAsync(On, "Open");
        var (person, member) = (await CreatePersonAsync(On), await CreatePersonAsync(On));
        await InDatabaseAsync(On, async db =>
        {
            foreach (var user in await db.Users.Where(item => item.Id == person.Id || item.Id == member.Id).ToListAsync())
                user.FullName = user.Id == person.Id ? user.Email! : $"Ana ({user.Email})";
            return await db.SaveChangesAsync();
        });
        using (var browser = await SignedInAsync(person, company.App))
            await EnterAndExchangeAsync(browser, company.App);
        await AddMemberAsync(company, member);
        using (var theirs = company with { Client = await PanelClientAsync(On, member) })
            await CreateRoleAsync(theirs, "Ventas");
        // While they are in, the organization has their address anyway.
        Assert.Contains(await SeenAsync(company), item => item.Person == person.Email);

        await DoneAsync(RemoveAsync(company, person));
        await company.Client.AddReauthenticationProofAsync(company.Administrator.Password, "organization.member.change");
        await DoneAsync(company.Client.DeleteAsync($"/api/organizations/{company.Organization}/members/{member.Id}"));

        var activity = await ActivityAsync(company);
        AssertNoAddress(activity, person.Email, member.Email);
        Assert.Equal(["MemberRemoved", "PersonRemoved"], Seen(activity).Where(item => item.Person == Gone).Take(2).Select(item => item.Kind));
        Assert.Contains(Seen(activity), item => (item.Kind, item.Actor) == ("RoleCreated", Gone));
    }

    /// <summary>A deleted account leaves the applications of organizations, whoever deleted it, and nothing else is told of it.</summary>
    [Fact] public Task DeletedAccounts_LeaveTheApplications() => CheckDeletedAccountsAsync(On, AuthCenterWebApplicationFactory.AdminEmail, AuthCenterWebApplicationFactory.AdminPassword);
    [RelationalFact] public Task DeletedAccounts_LeaveTheApplications_OnSqlServer() => CheckDeletedAccountsAsync(hosts.SqlServer, SqlServerWebApplicationFactory.AdminEmail, SqlServerWebApplicationFactory.AdminPassword);

    private static async Task CheckDeletedAccountsAsync(WebApplicationFactory<Program> host, string adminEmail, string adminPassword)
    {
        using var company = await CompanyAsync(host);
        using var other = await AnotherApplicationAsync(company);
        using var withdrawnFrom = await CompanyAsync(host);
        using var console = await ConsoleAsync(host, adminEmail, adminPassword);
        foreach (var byThemselves in new[] { true, false })
        {
            var person = await CreatePersonAsync(host);
            var internalApp = await InternalAsync(host, person);
            await GiveAccessAsync(person, company.App);
            await GiveAccessAsync(person, other.App);
            await GiveAccessAsync(person, withdrawnFrom.App, active: false);

            if (byThemselves)
                await DeleteAccountAsync(host, person);
            else
                await DeleteByConsoleAsync(console, adminPassword, person);

            var left = await InDatabaseAsync(host, db => db.AuditLogs.AsNoTracking().Where(audit => audit.UserId == person.Id && audit.Action == "APPLICATION_LEFT").ToListAsync());
            Assert.Equal(new[] { company.App.Code, other.App.Code }.Order(), left.Select(audit => audit.ApplicationCode).Order());
            Assert.All(left, audit => Assert.Equal(company.Organization, audit.OrganizationId));
            Assert.False(await InDatabaseAsync(host, db => db.AuditLogs.AnyAsync(audit => audit.ApplicationCode == internalApp.Code && audit.Action != "LOGIN_SUCCESS")));
            foreach (var application in new[] { company, other })
            {
                var activity = await ActivityAsync(application, $"?applicationId={application.App.Id}");
                Assert.Equal(("PersonLeft", null, Gone), Seen(activity).Select(item => (item.Kind, item.Actor, item.Person)).First());
                AssertNoNames(activity, person);
            }
        }
        Assert.DoesNotContain("PersonLeft", Kinds(await ActivityAsync(withdrawnFrom)));
    }

    /// <summary>They leave in another tab, or the organization withdraws them, just as the account is being deleted: it is told once.</summary>
    [RelationalFact] public Task DeletingTheAccountWhileLeaving_IsToldOnce() => CheckDeletingWhileAsync((_, browser, consent, _) => browser.DeleteAsync($"/oauth/consents/{consent}"));
    [RelationalFact] public Task DeletingTheAccountWhileWithdrawn_IsToldOnce() => CheckDeletingWhileAsync((company, _, _, person) => RemoveAsync(company, person));

    private async Task CheckDeletingWhileAsync(Func<Company, HttpClient, Guid, OrganizationPerson, Task<HttpResponseMessage>> leave)
    {
        var before = new BeforeCommit { When = db => db.ChangeTracker.Entries<ApplicationUser>().Any(entry => entry.Entity.DeletedAt is not null) };
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(before))));
        using var company = await CompanyAsync(host, "Open");
        var person = await CreatePersonAsync(host);
        using var browser = await SignedInAsync(person, company.App);
        await EnterAndExchangeAsync(browser, company.App);
        var consent = Assert.Single((await DataAsync(await browser.GetAsync("/oauth/consents"))).EnumerateArray()).GetProperty("id").GetGuid();
        using var panel = await PanelClientAsync(host, person);
        Task<HttpResponseMessage>? leaving = null;
        before.Next = async session =>
        {
            leaving = leave(company, browser, consent, person);
            await BeforeCommit.UntilItWaitsAsync(host, session, leaving);
        };

        await DoneAsync(SendDeletionAsync(panel, person));

        Assert.Null(before.Next);
        await leaving!;
        var told = await InDatabaseAsync(host, db => db.AuditLogs.AsNoTracking().Where(audit => audit.OrganizationId == company.Organization &&
            (audit.Action == "APPLICATION_LEFT" || audit.Action == "ORGANIZATION_PERSON_REMOVED")).Select(audit => audit.Action).ToListAsync());
        Assert.Equal(["APPLICATION_LEFT"], told);
    }

    /// <summary>Whoever deletes their account leaves the team by it; if AuthCenter deletes it, its administrator is not named.</summary>
    [Fact] public Task DeletedMembers_HaveNoName() => CheckDeletedMembersAsync(On, AuthCenterWebApplicationFactory.AdminEmail, AuthCenterWebApplicationFactory.AdminPassword);

    [RelationalFact] public Task DeletedMembers_HaveNoName_OnSqlServer() => CheckDeletedMembersAsync(hosts.SqlServer, SqlServerWebApplicationFactory.AdminEmail, SqlServerWebApplicationFactory.AdminPassword);

    private static async Task CheckDeletedMembersAsync(WebApplicationFactory<Program> host, string adminEmail, string adminPassword)
    {
        using var company = await CompanyAsync(host);
        var (byThemselves, byAuthCenter, former) = (await CreatePersonAsync(host), await CreatePersonAsync(host), await CreatePersonAsync(host));
        await InDatabaseAsync(host, async db =>
        {
            foreach (var member in new[] { byThemselves, byAuthCenter, former })
                db.OrganizationMembers.Add(new OrganizationMember { Id = Guid.NewGuid(), OrganizationId = company.Organization, UserId = member.Id, Role = OrganizationMemberRole.Administrator, CreatedAt = DateTime.UtcNow });
            return await db.SaveChangesAsync();
        });
        using (var theirs = company with { Client = await PanelClientAsync(host, byThemselves) })
            await CreateRoleAsync(theirs, "Ventas");
        await company.Client.AddReauthenticationProofAsync(company.Administrator.Password, "organization.member.change");
        await DoneAsync(company.Client.DeleteAsync($"/api/organizations/{company.Organization}/members/{former.Id}"));

        await DeleteAccountAsync(host, byThemselves);
        using (var console = await ConsoleAsync(host, adminEmail, adminPassword))
        {
            // The second one, once they were out: it was the team that took them out.
            foreach (var person in new[] { byAuthCenter, former })
                await DeleteByConsoleAsync(console, adminPassword, person);
        }

        var activity = await ActivityAsync(company);
        Assert.Equal(
            [("MemberRemoved", AuthCenterItself, Gone), ("MemberRemoved", null, Gone), ("MemberRemoved", company.Administrator.Email, Gone), ("RoleCreated", Gone, null)],
            Seen(activity).Take(4).Select(item => (item.Kind, item.Actor, item.Person)));
        AssertNoNames(activity, byThemselves, byAuthCenter, former);
        Assert.DoesNotContain(adminEmail, activity.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    // --- Fields --------------------------------------------------------------------------------

    [Fact]
    public async Task Json_HasNoOtherData()
    {
        using var company = await CompanyAsync(On, "Open");
        using var other = await AnotherApplicationAsync(company);
        var internalApp = await InvitationSteps.InternalAsync(On);
        var person = await CreatePersonAsync(On);
        await EnableTotpAsync(On, person);
        await GiveAccessAsync(person, internalApp);
        var pending = await InviteAsync(company, NewEmail());
        var canceled = await InviteAsync(company, NewEmail());
        await DoneAsync(CancelAsync(company, canceled));
        await GiveAccessAsync(person, company.App);
        using (var browser = BrowserOf(On))
        {
            browser.DefaultRequestHeaders.UserAgent.ParseAdd("SomeBrowser/1.0");
            await browser.PostAsJsonAsync("/ui-api/session/login", Login(person with { Password = "Wrong" }, internalApp));
            await browser.PostAsJsonAsync("/ui-api/session/login", Login(person with { Password = "Wrong" }, company.App));
        }

        var activity = await ActivityAsync(company);

        Assert.Equal(["before", "events"], Names(activity));
        var events = activity.GetProperty("events").EnumerateArray().ToList();
        Assert.Equal(["SignInFailed", "InvitationCanceled", "InvitationSent", "InvitationSent", "ApplicationCreated", "ApplicationAccessChanged", "ApplicationCreated"], Kinds(activity));
        Assert.All(events, item =>
        {
            Assert.Equal(["actor", "applicationName", "at", "detail", "id", "kind", "person", "succeeded"], Names(item));
            AssertIsNow(item.GetProperty("at").GetDateTime());
            foreach (var somebody in new[] { item.GetProperty("actor"), item.GetProperty("person") }.Where(somebody => somebody.ValueKind != JsonValueKind.Null))
                Assert.Equal(["email", "kind", "name"], Names(somebody));
        });
        var json = activity.GetRawText();
        var stored = await InDatabaseAsync(On, db => db.AuditLogs.AsNoTracking().Where(audit => audit.OrganizationId == company.Organization).ToListAsync());
        Assert.Contains(stored, audit => audit.IpAddress == ApplicationJoinHosts.ClientAddress && audit.UserAgent == "SomeBrowser/1.0");
        foreach (var hidden in new[] { ApplicationJoinHosts.ClientAddress, "SomeBrowser", "InvalidPassword", "mfa", "totp", internalApp.Code, company.App.Code, company.App.ClientId, pending.Email, canceled.Email,
            person.Id.ToString(), company.Administrator.Id.ToString(), "metadata" })
            Assert.DoesNotContain(hidden, json, StringComparison.OrdinalIgnoreCase);
    }

    // --- Filter and pages ----------------------------------------------------------------------

    [Fact] public Task Filter_FindsEverythingOfTheApplication() => CheckFilterAsync(On);
    [RelationalFact] public Task Filter_FindsEverythingOfTheApplication_OnSqlServer() => CheckFilterAsync(hosts.SqlServer);

    private static async Task CheckFilterAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host, "Open");
        using var other = await AnotherApplicationAsync(company);
        await CreateRoleAsync(company, "Ventas");
        await InviteToTeamAsync(company, NewEmail());
        Assert.All(await AuditAsync(company, "ORGANIZATION_APPLICATION_CREATED"), audit => Assert.NotNull(audit.ApplicationCode));
        // As they were recorded until now.
        await InDatabaseAsync(host, async db =>
        {
            foreach (var audit in await db.AuditLogs.Where(audit => audit.OrganizationId == company.Organization && audit.Action == "ORGANIZATION_APPLICATION_CREATED").ToListAsync())
                audit.ApplicationCode = null;
            return await db.SaveChangesAsync();
        });
        var (_, name) = await NamesAsync(company);

        Assert.Equal(["InvitationSent", "RoleCreated", "ApplicationCreated", "ApplicationAccessChanged", "ApplicationCreated"], Kinds(await ActivityAsync(company)));
        var ofOne = await SeenAsync(company, $"?applicationId={company.App.Id}");
        Assert.Equal([("RoleCreated", name), ("ApplicationAccessChanged", name), ("ApplicationCreated", name)], ofOne.Select(item => (item.Kind, item.Application)));
        Assert.Equal(["ApplicationCreated"], Kinds(await ActivityAsync(company, $"?applicationId={other.App.Id}")));
        await AssertRefusedAsync(await company.Client.GetAsync($"{Activity(company)}?applicationId={Guid.NewGuid()}"), HttpStatusCode.NotFound, "APPLICATION_NOT_FOUND");
    }

    [Fact] public Task Pages_AreStable() => CheckPagesAsync(On);
    [RelationalFact] public Task Pages_AreStable_OnSqlServer() => CheckPagesAsync(hosts.SqlServer);

    private static async Task CheckPagesAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host);
        var instant = DateTime.UtcNow;
        var added = await AddEventsAsync(company, 120, instant);

        var seen = new List<Guid>();
        string? before = null;
        foreach (var expected in new[] { 50, 50, 21 })
        {
            var page = await ActivityAsync(company, before is null ? "" : $"?before={before}");
            seen.AddRange(Ids(page));
            Assert.Equal(expected, page.GetProperty("events").GetArrayLength());
            before = page.GetProperty("before").GetString();
            // Neither what happens meanwhile nor at the same instant moves the pages.
            if (seen.Count == 50)
                await AddEventsAsync(company, 60, instant.AddSeconds(5));
        }
        Assert.Null(before);
        Assert.Equal(121, seen.Distinct().Count());
        Assert.Equal(added.Order(), seen.Take(120).Order());
        Assert.Equal(seen[50..100], Ids(await ActivityAsync(company, $"?applicationId={company.App.Id}&before={CursorAt(instant, seen[49])}")));

        // A last page that is full does not promise another.
        await AddEventsAsync(company, 29, instant.AddDays(-1));
        Assert.Null((await ActivityAsync(company, $"?before={CursorAt(instant, seen[99])}")).GetProperty("before").GetString());

        foreach (var madeUp in new[] { "x", "%00", "null", new string('A', 31), new string('A', 33), new string('A', 5000), new string('_', 32), $"{Guid.NewGuid()}" })
        {
            var page = await ActivityAsync(company, $"?before={madeUp}");
            Assert.Equal((0, JsonValueKind.Null), (page.GetProperty("events").GetArrayLength(), page.GetProperty("before").ValueKind));
        }
        Assert.Equal(50, (await ActivityAsync(company, "?before=")).GetProperty("events").GetArrayLength());
    }

    /// <summary>The events that carry the code of the application and the older ones that do not are one list.</summary>
    [Fact] public Task FilteredPages_GoThroughBothKinds() => CheckFilteredPagesAsync(On);
    [RelationalFact] public Task FilteredPages_GoThroughBothKinds_OnSqlServer() => CheckFilteredPagesAsync(hosts.SqlServer);

    private static async Task CheckFilteredPagesAsync(WebApplicationFactory<Program> host)
    {
        using var company = await CompanyAsync(host);
        var now = DateTime.UtcNow.AddHours(1);
        await InDatabaseAsync(host, async db =>
        {
            // Four at each instant, two of each kind.
            for (var number = 0; number < 140; number++)
                db.AddAudit("ORGANIZATION_APPLICATION_UPDATED", company.Organization, company.Administrator.Id, nameof(ApplicationSystem), company.App.Id, new { }, now.AddSeconds(number / 4), number % 2 == 0 ? company.App.Code : null);
            return await db.SaveChangesAsync();
        });

        var (all, filtered) = (await ReadAllAsync("?"), await ReadAllAsync($"?applicationId={company.App.Id}&"));

        Assert.Equal(141, filtered.Count);
        // Nothing records it any more, but what was recorded is still told.
        Assert.Contains("ApplicationUpdated", Kinds(await ActivityAsync(company)));
        Assert.Equal(all, filtered);

        async Task<List<Guid>> ReadAllAsync(string query)
        {
            var seen = new List<Guid>();
            for (string? before = ""; before is not null;)
            {
                var page = await ActivityAsync(company, $"{query}before={before}");
                seen.AddRange(Ids(page));
                before = page.GetProperty("before").GetString();
            }
            return seen;
        }
    }

    [Fact]
    public async Task Reading_HasALimitPerPerson()
    {
        using var host = On.WithWebHostBuilder(builder => builder.UseSetting("RateLimiting:Enabled", "true"));
        using var company = await CompanyAsync(host);
        var colleague = await CreatePersonAsync(host);
        await AddMemberAsync(company, colleague, OrganizationMemberRole.Reader);
        using var theirs = await PanelClientAsync(host, colleague);
        for (var request = 0; request < 30; request++)
            await ActivityAsync(company);

        await AssertRefusedAsync(await company.Client.GetAsync(Activity(company)), HttpStatusCode.TooManyRequests, "RATE_LIMIT_EXCEEDED");
        await DataAsync(await theirs.GetAsync(Activity(company)));
    }

    /// <summary>However many events, people and applications a page has.</summary>
    [RelationalFact]
    public async Task List_AsksTheDatabaseTheSame_ForOneEventAndForFifty()
    {
        var reads = new Reads();
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(reads))));
        using var company = await CompanyAsync(host);
        var person = await CreatePersonAsync(host);
        await GiveAccessAsync(person, company.App);
        await AddEventsAsync(company, 1, DateTime.UtcNow, "OAUTH_AUTHORIZATION_GRANTED", person.Id);
        var one = await CountAsync();

        foreach (var _ in Enumerable.Range(0, 49))
        {
            var another = await CreatePersonAsync(host);
            await GiveAccessAsync(another, company.App);
            await AddEventsAsync(company, 1, DateTime.UtcNow, "OAUTH_AUTHORIZATION_GRANTED", another.Id);
        }

        Assert.Equal(one, await CountAsync());

        async Task<(int, int, int, int)> CountAsync()
        {
            reads.Begin();
            await ActivityAsync(company);
            return (reads.Of("AuditLogs"), reads.Of("UserApplicationAccesses"), reads.Of("AspNetUsers"), reads.Of("OrganizationMembers"));
        }
    }

    // --- Requests ------------------------------------------------------------------------------

    private static string Activity(Company company) => $"/api/organizations/{company.Organization}/activity";
    private static string Application(Company company) => $"/api/organizations/{company.Organization}/applications/{company.App.Id}";

    private static async Task<JsonElement> ActivityAsync(Company company, string query = "") => await DataAsync(await company.Client.GetAsync(Activity(company) + query));
    private static async Task<List<(string Kind, string? Application, string? Actor, string? Person, string? Detail)>> SeenAsync(Company company, string query = "") => Seen(await ActivityAsync(company, query));

    /// <summary>Each event with whoever it names by their address, by their name if that is all, or by what is said instead.</summary>
    private static List<(string Kind, string? Application, string? Actor, string? Person, string? Detail)> Seen(JsonElement activity) => activity.GetProperty("events").EnumerateArray()
        .Select(item => (Text(item, "kind"), item.GetProperty("applicationName").GetString(), Named(item, "actor"), Named(item, "person"), item.GetProperty("detail").GetString())).ToList();

    private static IEnumerable<string> Kinds(JsonElement activity) => activity.GetProperty("events").EnumerateArray().Select(item => Text(item, "kind"));
    private static List<Guid> Ids(JsonElement activity) => activity.GetProperty("events").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ToList();
    private static IEnumerable<string> Names(JsonElement item) => item.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal);

    private static string? Named(JsonElement item, string who)
    {
        if (item.GetProperty(who) is not { ValueKind: JsonValueKind.Object } somebody)
            return null;
        var (kind, name, email) = (Text(somebody, "kind"), somebody.GetProperty("name").GetString(), somebody.GetProperty("email").GetString());
        Assert.Equal(kind == "Person", name is not null);
        Assert.False(kind != "Person" && email is not null);
        // Whoever is out has a name and no address.
        return email ?? name ?? kind;
    }

    private static void AssertNoNames(JsonElement activity, params OrganizationPerson[] people)
    {
        foreach (var hidden in people.SelectMany(person => new[] { person.Email, person.FullName, person.Id.ToString("N"), "Deleted User", "deleted.invalid" }))
            Assert.DoesNotContain(hidden, activity.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertNoAddress(JsonElement activity, params string[] addresses)
    {
        foreach (var address in addresses)
            Assert.DoesNotContain(address, activity.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task DoneAsync(Task<HttpResponseMessage> change)
    {
        var response = await change;
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private static Task<HttpResponseMessage> RemoveAsync(Company company, OrganizationPerson person) => company.Client.DeleteAsync($"{Application(company)}/people/{person.Id}");
    /// <summary>With the roles that the person has now as those that were shown.</summary>
    private static async Task<HttpResponseMessage> SetRolesAsync(Company company, OrganizationPerson person, params Guid[] roleIds)
    {
        var expectedRoleIds = await InDatabaseAsync(company.Host, db => db.UserRoles
            .Where(held => held.UserId == person.Id && db.Roles.Any(role => role.Id == held.RoleId && role.ApplicationSystemId == company.App.Id)).Select(held => held.RoleId).ToArrayAsync());
        return await company.Client.PutAsJsonAsync($"{Application(company)}/people/{person.Id}/roles", new { roleIds, expectedRoleIds });
    }
    private static async Task<Guid> CreateRoleAsync(Company company, string name) => (await DataAsync(await company.Client.PostAsJsonAsync($"{Application(company)}/roles", new { name }))).GetProperty("id").GetGuid();

    private static async Task DeleteAccountAsync(WebApplicationFactory<Program> host, OrganizationPerson person)
    {
        using var client = await PanelClientAsync(host, person);
        await DoneAsync(SendDeletionAsync(client, person));
    }

    private static Task<HttpResponseMessage> SendDeletionAsync(HttpClient client, OrganizationPerson person) =>
        client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/auth/account") { Content = JsonContent.Create(new { password = person.Password, confirmDeletion = true }) });

    private static async Task<HttpClient> ConsoleAsync(WebApplicationFactory<Program> host, string email, string password)
    {
        var admin = await InDatabaseAsync(host, db => db.Users.AsNoTracking().SingleAsync(user => user.Email == email));
        return await PanelClientAsync(host, new OrganizationPerson(admin.Id, admin.FullName, email, password), DomainConstants.SystemCodes.AuthCenter);
    }

    private static async Task DeleteByConsoleAsync(HttpClient console, string adminPassword, OrganizationPerson person)
    {
        await console.AddReauthenticationProofAsync(adminPassword, "admin.user.delete");
        await DoneAsync(console.DeleteAsync($"/api/users/{person.Id}"));
    }

    // --- Data ----------------------------------------------------------------------------------

    /// <summary>An application of AuthCenter's own that this person has, to sign in without going near the organization's.</summary>
    private static async Task<ExternalApp> InternalAsync(WebApplicationFactory<Program> host, OrganizationPerson person)
    {
        var app = await InvitationSteps.InternalAsync(host);
        await GiveAccessAsync(person, app);
        return app;
    }

    private static Task AddMemberAsync(Company company, OrganizationPerson person, OrganizationMemberRole role = OrganizationMemberRole.Administrator) => InDatabaseAsync(company.Host, db =>
    {
        db.OrganizationMembers.Add(new OrganizationMember { Id = Guid.NewGuid(), OrganizationId = company.Organization, UserId = person.Id, Role = role, CreatedAt = DateTime.UtcNow });
        return db.SaveChangesAsync();
    });

    /// <summary>As they do from their portal.</summary>
    private static Task ChangeAddressAsync(WebApplicationFactory<Program> host, OrganizationPerson person, string address) => InDatabaseAsync(host, async db =>
    {
        var user = await db.Users.SingleAsync(item => item.Id == person.Id);
        (user.Email, user.NormalizedEmail, user.UserName, user.NormalizedUserName) = (address, address.ToUpperInvariant(), address, address.ToUpperInvariant());
        return await db.SaveChangesAsync();
    });

    /// <summary>Another application of the same organization, where people only enter invited.</summary>
    private static async Task<Company> AnotherApplicationAsync(Company company)
    {
        var client = await PanelClientAsync(company.Host, company.Administrator);
        var (application, secret) = await RegisterApplicationAsync(client, company.Organization);
        var id = application.GetProperty("id").GetGuid();
        var code = await InDatabaseAsync(company.Host, db => db.ApplicationSystems.Where(item => item.Id == id).Select(item => item.Code).SingleAsync());
        return company with { App = new ExternalApp(id, code, Text(application, "clientId"), secret, company.Host), Client = client };
    }

    private static Task<List<Guid>> AddEventsAsync(Company company, int count, DateTime at, string action = "ORGANIZATION_ROLE_CREATED", Guid? userId = null) => InDatabaseAsync(company.Host, async db =>
    {
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids)
            db.AddAudit(action, company.Organization, userId ?? company.Administrator.Id, nameof(ApplicationRole), Guid.NewGuid(), new { role = "Ventas" }, at, company.App.Code, id);
        await db.SaveChangesAsync();
        return ids;
    });

    private static string CursorAt(DateTime at, Guid id) => new OrganizationActivity.Position(at, id).ToString();

    /// <summary>What is read, to count it by table: AuthCenter does its own things meanwhile with others.</summary>
    private sealed class Reads : DbCommandInterceptor
    {
        private ConcurrentQueue<string> _commands = new();

        public void Begin() => _commands = new();

        /// <param name="without">Leaves out the commands that read this table too.</param>
        public int Of(string table, string? without = null) => _commands.Count(command => IsOf(command, table) && (without is null || !IsOf(command, without)));

        private static bool IsOf(string command, string table) => command.Contains($"FROM [{table}]", StringComparison.Ordinal);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _commands.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>AuthCenter with self-service on and a DNS of the tests.</summary>
public sealed class OrganizationProductionHosts : IDisposable
{
    private readonly HttpsAuthCenterFactory _root = new();
    private readonly SqlServerWebApplicationFactory _sqlServerRoot = new(ApplicationJoinHosts.SelfService.ToDictionary(item => item.Key, item => item.Value!));
    private readonly Lazy<WebApplicationFactory<Program>> _sqlServer;

    public OrganizationProductionHosts()
    {
        InMemory = _root.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(ApplicationJoinHosts.SelfService));
            UseRecords(builder);
        });
        _sqlServer = new(() => _sqlServerRoot.WithWebHostBuilder(UseRecords));

        void UseRecords(IWebHostBuilder builder) => builder.ConfigureTestServices(services => services.AddSingleton<IDomainRecords>(Records));
    }

    public TestDomainRecords Records { get; } = new();
    public WebApplicationFactory<Program> InMemory { get; }
    public WebApplicationFactory<Program> SqlServer => _sqlServer.Value;

    public void Dispose()
    {
        if (_sqlServer.IsValueCreated)
            _sqlServerRoot.Dispose();
        _root.Dispose();
    }
}

/// <summary>How an application goes from testing to production, and what it may do there. Who may reach which one is <see cref="OrganizationIsolationTests"/>.</summary>
public sealed class OrganizationProductionTests(OrganizationProductionHosts hosts) : IClassFixture<OrganizationProductionHosts>
{
    private const string Promote = "organization.application.promote";
    private const string Deactivate = "organization.application.deactivate";
    private const string Promoted = "ORGANIZATION_APPLICATION_PROMOTED";
    private const string LimitReached = "APPLICATION_TEST_LIMIT_REACHED";
    private const string Conflict = "CONCURRENCY_CONFLICT";
    private const string NotVerified = "ADDRESS_NOT_IN_VERIFIED_DOMAIN";
    private const string Address = "https://app.example.test";

    private WebApplicationFactory<Program> Factory => hosts.InMemory;

    /// <summary>An organization, whoever administers it and their session in the panel.</summary>
    private sealed record Panel(WebApplicationFactory<Program> Factory, HttpClient Client, OrganizationPerson Administrator, Guid Organization) : IDisposable
    {
        public string Route => $"/api/organizations/{Organization}";
        public void Dispose() => Client.Dispose();
    }

    // --- Going to production -------------------------------------------------------------------

    [Fact]
    public async Task Promote_WithEveryAddressCovered_LiftsTheLimit()
    {
        using var panel = await PanelAsync();
        var app = await RegisterAsync(panel);
        await VerifiedAsync(panel, "example.test");
        await FillAsync(app, 25);
        var person = await CreatePersonAsync(Factory);
        using var browser = await SignedInAsync(person, app);
        var interaction = InteractionId(await AuthorizeAsync(browser, app));
        Assert.Equal(LimitReached, await ErrorCodeAsync(await CompleteAsync(browser, interaction)));
        Assert.All(await ShownInTestingAsync(), Assert.True);

        var promoted = await PromotedAsync(panel, app);

        Assert.InRange(promoted.GetProperty("productionAt").GetDateTime(), DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);
        Assert.Empty(promoted.GetProperty("productionProblems").EnumerateArray());
        // The request that was refused, and all that was already open, goes on.
        Assert.All(await ShownInTestingAsync(), Assert.False);
        Assert.Equal(JsonValueKind.Null, (await DetailsAsync(browser, interaction)).GetProperty("external").GetProperty("blockedCode").ValueKind);
        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, interaction)))["code"].ToString());
        Assert.Equal(26, (await ReadAsync(panel, app)).GetProperty("people").GetInt32());

        async Task<bool[]> ShownInTestingAsync()
        {
            var list = await DataAsync(await panel.Client.GetAsync($"{panel.Route}/applications"));
            JsonElement[] shown =
            [
                await ReadAsync(panel, app),
                Assert.Single(list.GetProperty("applications").EnumerateArray()),
                await DataAsync(await browser.GetAsync($"/ui-api/session/login-options?applicationCode={app.Code}")),
                await DataAsync(await browser.GetAsync($"/oauth/interactions/{interaction}/context")),
                (await DetailsAsync(browser, interaction)).GetProperty("external")
            ];
            return [.. shown.Select(item => item.GetProperty("inTesting").GetBoolean())];
        }
    }

    [Fact]
    public async Task Promote_SaysWhichAddressesAreMissing()
    {
        using var panel = await PanelAsync();
        var app = await RegisterAsync(panel);
        await VerifiedAsync(panel, "acme.example");
        // Neither one that was only added nor one that was lost counts.
        await AddedAsync(panel, "pending.example");
        await SetLostAsync(panel, await VerifiedAsync(panel, "lost.example"));
        await ConnectedAsync(panel, app, new
        {
            redirectUris = new[] { "https://acme.example/callback", "http://localhost:5000/callback", "https://falsoacme.example/callback" },
            postLogoutRedirectUris = new[] { "https://www.acme.example:8443/", "http://localhost:5000/callback" },
            allowedOrigins = new[] { "https://acme.example.malo.net" },
            backchannelLogoutUri = "https://pending.example/logout"
        });
        await InDatabaseAsync(Factory, async db =>
        {
            var branding = await db.ApplicationBrandingSettings.SingleAsync(item => item.ApplicationSystemId == app.Id);
            (branding.LogoUrl, branding.PrivacyUrl) = ("https://lost.example/logo.png", "https://acme.example/privacy");
            return await db.SaveChangesAsync();
        });
        var before = await StoredAsync(panel, app);
        string[] missing = ["http://localhost:5000/callback", "https://falsoacme.example/callback", "https://acme.example.malo.net", "https://pending.example/logout", "https://lost.example/logo.png"];

        var refused = await PromoteAsync(panel, app);

        await AssertRefusedAsync(refused, HttpStatusCode.Conflict, "APPLICATION_NOT_READY", missing);
        Assert.Equal(before, await StoredAsync(panel, app));
        Assert.DoesNotContain(Promoted, await AuditedAsync(panel));
        Assert.Empty(await MailsAsync(panel));
        var read = await ReadAsync(panel, app);
        Assert.Equal((true, JsonValueKind.Null), (read.GetProperty("inTesting").GetBoolean(), read.GetProperty("productionAt").ValueKind));
        Assert.Equal(missing.Select(address => (address, address.StartsWith("http:") ? "NotHttps" : "DomainNotVerified")), ProblemsOf(read));
    }

    /// <summary>Until it is lost it counts as any other: a miss may be a failure of the DNS.</summary>
    [Fact]
    public async Task Promote_WithADomainThatHasMisses_IsAllowed()
    {
        using var panel = await PanelAsync();
        var app = await RegisterAsync(panel);
        var domain = await VerifiedAsync(panel, "example.test");
        await InDatabaseAsync(Factory, async db =>
        {
            (await db.OrganizationDomains.SingleAsync(item => item.Id == Id(domain))).FailedChecks = 2;
            return await db.SaveChangesAsync();
        });

        var promoted = await PromotedAsync(panel, app);

        Assert.False(promoted.GetProperty("inTesting").GetBoolean());
        Assert.Empty(ProblemsOf(promoted));
    }

    [Fact]
    public async Task Promote_NeedsProofAndWhatWasSeen()
    {
        using var panel = await PanelAsync();
        var app = await RegisterAsync(panel);
        await VerifiedAsync(panel, "example.test");
        var seen = await SeenAsync(panel, app);

        await AssertRefusedAsync(await panel.Client.PostAsJsonAsync(PromoteRoute(panel, app), seen), HttpStatusCode.Forbidden, "REAUTHENTICATION_REQUIRED");
        await panel.Client.AddReauthenticationProofAsync(panel.Administrator.Password, Deactivate);
        await AssertRefusedAsync(await panel.Client.PostAsJsonAsync(PromoteRoute(panel, app), seen), HttpStatusCode.Forbidden, "REAUTHENTICATION_REQUIRED");
        foreach (var incomplete in new object[] { new { }, new { seen.ConnectionVersion }, new { seen.Version } })
            await AssertRefusedAsync(await PromoteAsync(panel, app, incomplete), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        // Good for production too, but not what was seen.
        await ConnectedAsync(panel, app, Connection([$"{Address}/other"]));
        await AssertRefusedAsync(await PromoteAsync(panel, app, seen), HttpStatusCode.Conflict, Conflict);
        // Also how it looks, and how people sign in, which leave the connection as it was.
        seen = await SeenAsync(panel, app);
        await DataAsync(await ChangeAppearanceAsync(panel, app, new { logoUrl = $"{Address}/logo.png" }));
        await AssertRefusedAsync(await PromoteAsync(panel, app, (await SeenAsync(panel, app)) with { Version = seen.Version }), HttpStatusCode.Conflict, Conflict);
        seen = await SeenAsync(panel, app);
        await DataAsync(await panel.Client.PutAsJsonAsync($"{panel.Route}/applications/{app.Id}/access", new { entry = "InviteOnly", allowPassword = true }));
        Assert.Equal(seen.ConnectionVersion, (await SeenAsync(panel, app)).ConnectionVersion);
        await AssertRefusedAsync(await PromoteAsync(panel, app, seen), HttpStatusCode.Conflict, Conflict);

        Assert.True((await ReadAsync(panel, app)).GetProperty("inTesting").GetBoolean());
        await PromotedAsync(panel, app);
    }

    [Fact]
    public async Task Promote_NeedsAnActiveApplication()
    {
        using var panel = await PanelAsync();
        var app = await RegisterAsync(panel);
        await VerifiedAsync(panel, "example.test");
        await DeactivatedAsync(panel, app);

        await AssertRefusedAsync(await PromoteAsync(panel, app), HttpStatusCode.Conflict, "APPLICATION_INACTIVE");
        Assert.True((await ReadAsync(panel, app)).GetProperty("inTesting").GetBoolean());

        await DataAsync(await panel.Client.PostAsync($"{panel.Route}/applications/{app.Id}/activate", null));
        await PromotedAsync(panel, app);
    }

    /// <summary>A request that arrived, but whose answer did not, is repeated without failing.</summary>
    [Fact]
    public async Task Promote_Twice_IsTheSame()
    {
        using var panel = await PanelAsync();
        var app = await RegisterAsync(panel);
        var domain = await VerifiedAsync(panel, "example.test");
        var seen = await SeenAsync(panel, app);
        var first = await PromotedAsync(panel, app);

        Assert.Equal(first.GetRawText(), (await DataAsync(await PromoteAsync(panel, app, seen))).GetRawText());
        // Whatever happened since then: its connection changed, its domain was lost or it was turned off.
        await ConnectedAsync(panel, app, Connection([$"{Address}/other"]));
        await SetLostAsync(panel, domain);
        await DeactivatedAsync(panel, app);
        var again = await DataAsync(await PromoteAsync(panel, app, seen));

        Assert.Equal((first.GetProperty("productionAt").GetDateTime(), false), (again.GetProperty("productionAt").GetDateTime(), again.GetProperty("isActive").GetBoolean()));
        Assert.Single(await AuditedAsync(panel), Promoted);
        Assert.Single(await MailsAsync(panel));
    }

    [Fact]
    public async Task Promote_TellsTheAdministrator()
    {
        using var panel = await PanelAsync();
        var app = await RegisterAsync(panel);
        await VerifiedAsync(panel, "example.test");
        await VerifiedAsync(panel, "app.example.test");
        await VerifiedAsync(panel, "acme.example");
        await VerifiedAsync(panel, "unused.example");
        await ConnectedAsync(panel, app, Connection([$"{Address}/callback", $"{Address}/other", "https://www.acme.example/callback"]));

        await PromotedAsync(panel, app);

        var (organization, application) = await NamesAsync(panel, app);
        var mail = Assert.Single(await MailsAsync(panel));
        Assert.Equal((ApplicationJoinHosts.AdministratorEmail, $"{application} pasó a producción", EmailLanguage.Spanish), (mail.ToEmail, mail.ApplicationName, mail.Language));
        Assert.Equal($"La empresa «{organization}» pasó a producción su aplicación «{application}». Dominios comprobados: app.example.test, acme.example.", mail.Secret);
        Assert.Equal($"{HttpsAuthCenterFactory.Authority}/admin-v2/organizations/{panel.Organization}", mail.ActionUrl);

        var audit = await InDatabaseAsync(Factory, db => db.AuditLogs.AsNoTracking().SingleAsync(item => item.OrganizationId == panel.Organization && item.Action == Promoted));
        Assert.Equal((panel.Administrator.Id, nameof(ApplicationSystem), app.Id.ToString()), (audit.UserId!.Value, audit.EntityName, audit.EntityId));
        var metadata = JsonDocument.Parse(audit.MetadataJson!).RootElement;
        Assert.Equal(application, metadata.GetProperty("Name").GetString());
        Assert.Equal(["app.example.test", "acme.example"], metadata.GetProperty("domains").EnumerateArray().Select(item => item.GetString()));
    }

    [Fact]
    public async Task Promote_IsNotUndoneByAFailedEmail()
    {
        await using var host = Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Replace(ServiceDescriptor.Scoped<IEmailService>(_ => DispatchProxy.Create<IEmailService, OrganizationAdministrationTests.Unavailable>()))));
        using var panel = await PanelAsync(host);
        var app = await RegisterAsync(panel);
        await VerifiedAsync(panel, "example.test");

        await PromotedAsync(panel, app);

        Assert.False((await ReadAsync(panel, app)).GetProperty("inTesting").GetBoolean());
        Assert.Single(await AuditedAsync(panel), Promoted);
    }

    /// <summary>A message that cannot be saved must not go with whatever the request saves next.</summary>
    [Fact]
    public async Task Promote_AFailedEmail_LeavesNothingToSave()
    {
        await using var host = Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Replace(ServiceDescriptor.Scoped(provider =>
            {
                var email = DispatchProxy.Create<IEmailService, OrganizationAdministrationTests.FirstCannotBeSaved>();
                ((OrganizationAdministrationTests.FirstCannotBeSaved)(object)email).Database = provider.GetRequiredService<AuthCenterDbContext>();
                return email;
            }))));
        using var panel = await PanelAsync(host);
        var app = await RegisterAsync(panel);
        await VerifiedAsync(panel, "example.test");
        await using var scope = host.Services.CreateAsyncScope();

        var promoted = await scope.ServiceProvider.GetRequiredService<IOrganizationApplicationService>().PromoteAsync(
            new OrganizationAccess(panel.Organization, panel.Administrator.Id, OrganizationMemberRole.Administrator), app.Id, new PromoteApplicationRequest { ConnectionVersion = 0, Version = 0 });

        Assert.True(promoted.IsSuccess, promoted.ErrorCode);
        Assert.False(scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>().ChangeTracker.HasChanges());
    }

    /// <summary>With self-service off nobody has to be named, and the organizations that exist go on.</summary>
    [Fact]
    public async Task Promote_WithNobodyToTell_StillWorks()
    {
        await using var host = Factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Organizations:Enabled"] = "false", ["Organizations:AdministratorEmail"] = "" })));
        using var panel = await PanelAsync(host);
        var app = await RegisterAsync(panel);
        await VerifiedAsync(panel, "example.test");

        await PromotedAsync(panel, app);

        Assert.Empty(await MailsAsync(panel));
    }

    // --- In production -------------------------------------------------------------------------

    [Fact]
    public async Task InProduction_NewAddressesNeedAVerifiedDomain()
    {
        using var panel = await PanelAsync();
        var app = await RegisterAsync(panel, "Browser");
        var domain = await VerifiedAsync(panel, "example.test");
        await PromotedAsync(panel, app);
        var before = await StoredAsync(panel, app);

        var refused = await ConnectAsync(panel, app, new
        {
            redirectUris = new[] { $"{Address}/callback", "http://localhost:5173/callback" },
            postLogoutRedirectUris = new[] { "https://other.example/" },
            allowedOrigins = new[] { "http://localhost:5173", "https://other.example" },
            backchannelLogoutUri = "https://example.test.malo.net/logout"
        });

        await AssertRefusedAsync(refused, HttpStatusCode.BadRequest, NotVerified,
            "http://localhost:5173/callback", "https://other.example/", "http://localhost:5173", "https://other.example", "https://example.test.malo.net/logout");
        Assert.Equal(before, await StoredAsync(panel, app));
        await ConnectedAsync(panel, app, new
        {
            redirectUris = new[] { $"{Address}/callback", "https://EXAMPLE.test:8443/callback" }, postLogoutRedirectUris = new[] { $"{Address}/" },
            allowedOrigins = new[] { Address, "https://www.example.test" }, backchannelLogoutUri = "https://example.test/logout"
        });

        await SetLostAsync(panel, domain);
        Assert.Equal(
            new[] { $"{Address}/callback", "https://EXAMPLE.test:8443/callback", $"{Address}/", Address, "https://www.example.test", "https://example.test/logout" }.Select(address => (address, "DomainNotVerified")),
            ProblemsOf(await ReadAsync(panel, app)));

        // What was there, in another order, and without some of it.
        await ConnectedAsync(panel, app, new
        {
            redirectUris = new[] { "https://EXAMPLE.test:8443/callback", $"{Address}/callback" }, postLogoutRedirectUris = new[] { $"{Address}/" },
            allowedOrigins = new[] { "https://www.example.test" }, backchannelLogoutUri = "https://example.test/logout"
        });
        await AssertRefusedAsync(await ConnectAsync(panel, app, Connection([$"{Address}/callback", $"{Address}/new"])), HttpStatusCode.BadRequest, NotVerified, $"{Address}/new");
        // Taken away before, it is a new one.
        await AssertRefusedAsync(await ConnectAsync(panel, app, Connection([$"{Address}/callback"], origins: [Address])), HttpStatusCode.BadRequest, NotVerified, Address);
        await ConnectedAsync(panel, app, Connection([$"{Address}/callback"]));

        await VerifiedAsync(panel, domain);
        await ConnectedAsync(panel, app, Connection([$"{Address}/callback", $"{Address}/new"]));
    }

    /// <summary>
    /// Each list lets an address do something different, so being in one does not let it into another
    /// while its domain is lost; with the domain verified nobody notices.
    /// </summary>
    [Fact]
    public async Task InProduction_AnAddressThatMovesToAnotherList_IsNewThere()
    {
        using var panel = await PanelAsync();
        var app = await RegisterAsync(panel);
        var domain = await VerifiedAsync(panel, "example.test");
        await PromotedAsync(panel, app);
        await ConnectedAsync(panel, app, new { redirectUris = new[] { $"{Address}/a", $"{Address}/b" }, postLogoutRedirectUris = Array.Empty<string>(), allowedOrigins = Array.Empty<string>() });
        await SetLostAsync(panel, domain);
        var moved = new { redirectUris = new[] { $"{Address}/a" }, postLogoutRedirectUris = new[] { $"{Address}/b" }, allowedOrigins = Array.Empty<string>() };

        await AssertRefusedAsync(await ConnectAsync(panel, app, moved), HttpStatusCode.BadRequest, NotVerified, $"{Address}/b");

        await VerifiedAsync(panel, domain);
        await ConnectedAsync(panel, app, moved);
    }

    [Fact]
    public async Task InProduction_AStaleConnection_IsAConflict_BeforeItsAddressesAreLookedAt()
    {
        using var panel = await PanelAsync();
        var app = await RegisterAsync(panel);
        await VerifiedAsync(panel, "example.test");
        await PromotedAsync(panel, app);

        var refused = await ConnectAsync(panel, app, new { redirectUris = new[] { "http://localhost/callback" }, version = 7 });

        await AssertRefusedAsync(refused, HttpStatusCode.Conflict, Conflict);
    }

    [Fact]
    public async Task Appearance_InProduction_NeedsAVerifiedDomain()
    {
        using var panel = await PanelAsync();
        var app = await RegisterAsync(panel);
        var domain = await VerifiedAsync(panel, "example.test");
        // In testing any address will do, and going to production asks about it.
        await DataAsync(await ChangeAsync(new { logoUrl = "https://other.example/logo.png" }));
        await AssertRefusedAsync(await PromoteAsync(panel, app), HttpStatusCode.Conflict, "APPLICATION_NOT_READY", "https://other.example/logo.png");
        await DataAsync(await ChangeAsync(new { logoUrl = $"{Address}/logo.png", supportUrl = $"{Address}/help" }));
        await PromotedAsync(panel, app);

        await AssertRefusedAsync(await ChangeAsync(new { logoUrl = "https://other.example/logo.png", supportUrl = $"{Address}/help", privacyUrl = $"{Address}/privacy", termsUrl = "https://example.test.malo.net/" }),
            HttpStatusCode.BadRequest, NotVerified, "https://other.example/logo.png", "https://example.test.malo.net/");
        Assert.Equal($"{Address}/logo.png", (await ReadAsync(panel, app)).GetProperty("appearance").GetProperty("logoUrl").GetString());

        // With the domain lost, what was there stays and the rest can still be changed.
        await SetLostAsync(panel, domain);
        var changed = await DataAsync(await ChangeAsync(new { primaryColor = "#0B5D3B", logoUrl = $"{Address}/logo.png", supportUrl = $"{Address}/help" }));
        Assert.Equal("#0B5D3B", changed.GetProperty("appearance").GetProperty("primaryColor").GetString());
        // In another field it is a new one.
        await AssertRefusedAsync(await ChangeAsync(new { logoUrl = $"{Address}/logo.png", termsUrl = $"{Address}/help" }), HttpStatusCode.BadRequest, NotVerified, $"{Address}/help");
        await DataAsync(await ChangeAsync(new { supportUrl = $"{Address}/help" }));
        await AssertRefusedAsync(await ChangeAsync(new { logoUrl = $"{Address}/logo.png", supportUrl = $"{Address}/help" }), HttpStatusCode.BadRequest, NotVerified, $"{Address}/logo.png");

        Task<HttpResponseMessage> ChangeAsync(object change) => ChangeAppearanceAsync(panel, app, change);
    }

    [Fact] public Task Logo_IsNotShownInTesting() => CheckLogoAsync(Factory);
    [RelationalFact] public Task Logo_IsNotShownInTesting_OnSqlServer() => CheckLogoAsync(hosts.SqlServer);

    private async Task CheckLogoAsync(WebApplicationFactory<Program> factory)
    {
        const string Logo = $"{Address}/marca-de-acme.png";
        using var panel = await PanelAsync(factory);
        var app = await RegisterAsync(panel);
        await VerifiedAsync(panel, "example.test");
        await DataAsync(await ChangeAppearanceAsync(panel, app, new { logoUrl = Logo, supportUrl = $"{Address}/help" }));
        var person = await CreatePersonAsync(factory);
        using var browser = await SignedInAsync(person, app);
        var interaction = InteractionId(await AuthorizeAsync(browser, app));
        await DataAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, app))));

        var (shown, others) = await SeenAsync();
        Assert.Equal((null, null), shown);
        Assert.DoesNotContain(others, answer => answer.Contains(Logo));
        Assert.Equal(Logo, (await ReadAsync(panel, app)).GetProperty("appearance").GetProperty("logoUrl").GetString());
        // Nor is it hidden from whoever reviews the application in the console.
        await using (var scope = factory.Services.CreateAsyncScope())
            Assert.Equal(Logo, (await scope.ServiceProvider.GetRequiredService<IApplicationService>().GetByIdAsync(app.Id))!.Branding!.LogoUrl);

        await PromotedAsync(panel, app);

        (shown, _) = await SeenAsync();
        Assert.Equal((Logo, Logo), shown);

        async Task<((string? Public, string? Portal) Shown, string[] Others)> SeenAsync()
        {
            var branding = await DataAsync(await browser.GetAsync($"/api/applications/branding/{app.Code}"));
            var listed = Assert.Single((await DataAsync(await browser.GetAsync("/api/auth/applications"))).EnumerateArray());
            // What is there besides the logo is shown from the first day.
            Assert.All(new[] { branding, listed }, item => Assert.Equal($"{Address}/help", item.GetProperty("supportUrl").GetString()));
            return (
                (branding.GetProperty("logoUrl").GetString(), listed.GetProperty("logoUrl").GetString()),
                [
                    await browser.GetStringAsync($"/ui-api/session/login-options?applicationCode={app.Code}"),
                    await browser.GetStringAsync($"/oauth/interactions/{interaction}/context"),
                    await browser.GetStringAsync($"/oauth/interactions/{interaction}"),
                    await browser.GetStringAsync("/oauth/consents")
                ]);
        }
    }

    [Fact]
    public async Task SuspendingAndReactivating_KeepsProduction()
    {
        using var panel = await PanelAsync();
        var app = await RegisterAsync(panel);
        await VerifiedAsync(panel, "example.test");
        var at = (await PromotedAsync(panel, app)).GetProperty("productionAt").GetDateTime();
        await FillAsync(app, 25);

        await ChangeStatusAsync(app, OrganizationStatusChange.Suspension);
        Assert.Equal((at, false), await StageAsync());
        await ChangeStatusAsync(app, OrganizationStatusChange.Reactivation);
        Assert.Equal((at, true), await StageAsync());
        await DeactivatedAsync(panel, app);
        await DataAsync(await panel.Client.PostAsync($"{panel.Route}/applications/{app.Id}/activate", null));
        Assert.Equal((at, true), await StageAsync());

        using var browser = await SignedInAsync(await CreatePersonAsync(Factory), app);
        Assert.NotEmpty((await AnswerAsync(await CompleteAsync(browser, InteractionId(await AuthorizeAsync(browser, app)))))["code"].ToString());

        async Task<(DateTime, bool)> StageAsync()
        {
            var read = await ReadAsync(panel, app);
            return (read.GetProperty("productionAt").GetDateTime(), read.GetProperty("isActive").GetBoolean());
        }
    }

    // --- Removing a domain ---------------------------------------------------------------------

    [Fact]
    public async Task Domain_ThatAnApplicationNeeds_CannotBeRemoved()
    {
        using var panel = await PanelAsync();
        var app = await RegisterAsync(panel);
        await RegisterAsync(panel);
        var domain = await VerifiedAsync(panel, "example.test");
        var unused = await VerifiedAsync(panel, "unused.example");
        await PromotedAsync(panel, app);

        await AssertInUseAsync(panel, domain, app);
        // Lost, it is the one to recover; and an application that is off can be turned on.
        await SetLostAsync(panel, domain);
        await AssertInUseAsync(panel, domain, app);
        await DeactivatedAsync(panel, app);
        await AssertInUseAsync(panel, domain, app);
        await RemovedAsync(panel, unused);

        // Its addresses go to another one.
        await VerifiedAsync(panel, "acme.example");
        await ConnectedAsync(panel, app, Connection(["https://acme.example/callback"]));
        await RemovedAsync(panel, domain);
    }

    [Fact]
    public async Task Domain_ThatOnlyApplicationsInTestingUse_CanBeRemoved()
    {
        using var panel = await PanelAsync();
        var app = await RegisterAsync(panel);

        await RemovedAsync(panel, await VerifiedAsync(panel, "example.test"));

        // The return, the sign-out and the notice.
        Assert.Equal(["DomainNotVerified", "DomainNotVerified", "DomainNotVerified"], ProblemsOf(await ReadAsync(panel, app)).Select(problem => problem.Reason));
    }

    [Fact]
    public async Task Domain_ThatAnotherVerifiedOneCovers_CanBeRemoved()
    {
        using var panel = await PanelAsync();
        var app = await RegisterAsync(panel);
        var above = await VerifiedAsync(panel, "example.test");
        var exact = await VerifiedAsync(panel, "app.example.test");
        await PromotedAsync(panel, app);

        await RemovedAsync(panel, above);
        await AssertInUseAsync(panel, exact, app);

        // One that is not verified covers nothing, and was never needed.
        above = await AddedAsync(panel, "example.test");
        await AssertInUseAsync(panel, exact, app);
        await SetLostAsync(panel, exact);
        await RemovedAsync(panel, above);

        // With both lost, the application would keep one that proves nothing.
        above = await VerifiedAsync(panel, await AddedAsync(panel, "example.test"));
        await SetLostAsync(panel, above);
        await AssertInUseAsync(panel, exact, app);
        await AssertInUseAsync(panel, above, app);
        await VerifiedAsync(panel, above);
        await RemovedAsync(panel, exact);
        Assert.Empty(ProblemsOf(await ReadAsync(panel, app)));
    }

    // --- At the same time ----------------------------------------------------------------------

    [RelationalFact]
    public async Task PromotingWhileTheDomainIsRemoved_NeverLeavesItWithoutOne()
    {
        const int Rounds = 20;
        using var panel = await PanelAsync(hosts.SqlServer);
        var outcomes = new List<(string? Promotion, string? Removal)>();
        for (var round = 0; round < Rounds; round++)
        {
            var name = $"{Guid.NewGuid():N}.example";
            var app = await RegisterAsync(panel, url: $"https://{name}");
            var domain = await VerifiedAsync(panel, name);
            await panel.Client.AddReauthenticationProofAsync(panel.Administrator.Password, Promote);

            Func<Task<HttpResponseMessage>> promote = () => panel.Client.PostAsJsonAsync(PromoteRoute(panel, app), new { connectionVersion = 0, version = 0 });
            Func<Task<HttpResponseMessage>> remove = () => RemoveAsync(panel, domain);
            var promotesFirst = round % 2 == 0;
            var first = (promotesFirst ? promote : remove)();
            // More of a head start each time, and all of it in the last two, so that each order happens on any computer.
            await Task.WhenAny(first, Task.Delay(round < Rounds - 2 ? TimeSpan.FromMilliseconds(round / 2 * 10) : Timeout.InfiniteTimeSpan));
            var second = (promotesFirst ? remove : promote)();
            var (promotion, removal) = promotesFirst ? (await first, await second) : (await second, await first);

            var outcome = (await ErrorCodeAsync(promotion), await ErrorCodeAsync(removal));
            Assert.Contains(outcome, new (string?, string?)[] { (null, "DOMAIN_IN_USE"), ("APPLICATION_NOT_READY", null) });
            outcomes.Add(outcome);
            // Off, so that it does not take the place of the next one.
            await DeactivatedAsync(panel, app);
        }
        Assert.Equal(2, outcomes.Distinct().Count());
        Assert.Equal(outcomes.Count(outcome => outcome.Promotion is null), (await MailsAsync(panel)).Count);
    }

    [RelationalFact]
    public async Task TwoPromotionsAtOnce_AreOne()
    {
        using var panel = await PanelAsync(hosts.SqlServer);
        var app = await RegisterAsync(panel);
        await VerifiedAsync(panel, "example.test");
        var requests = new List<HttpRequestMessage>();
        for (var number = 0; number < 5; number++)
        {
            await panel.Client.AddReauthenticationProofAsync(panel.Administrator.Password, Promote);
            var request = new HttpRequestMessage(HttpMethod.Post, PromoteRoute(panel, app)) { Content = JsonContent.Create(new { connectionVersion = 0, version = 0 }) };
            request.Headers.Add("X-AuthCenter-Reauthentication", panel.Client.DefaultRequestHeaders.GetValues("X-AuthCenter-Reauthentication"));
            requests.Add(request);
        }
        panel.Client.DefaultRequestHeaders.Remove("X-AuthCenter-Reauthentication");

        var promoted = await Task.WhenAll(requests.Select(async request => await DataAsync(await panel.Client.SendAsync(request))));

        Assert.Single(promoted.Select(item => item.GetProperty("productionAt").GetDateTime()).Distinct());
        Assert.Single(await AuditedAsync(panel), Promoted);
        Assert.Single(await MailsAsync(panel));
    }

    /// <summary>Whatever else happens to the application at that moment, what is in production was all of it covered, and seen.</summary>
    [RelationalFact]
    public async Task PromotingWhileItChanges_IsBeforeOrAfter()
    {
        for (var round = 0; round < 5; round++)
        {
            foreach (var change in new[] { "connection", "appearance", "deactivation", "suspension" })
            {
                using var panel = await PanelAsync(hosts.SqlServer);
                // One of its own: nobody else can verify it once the organization is suspended.
                var name = $"{Guid.NewGuid():N}.example";
                var app = await RegisterAsync(panel, url: $"https://{name}");
                await VerifiedAsync(panel, name);
                using var other = await PanelClientAsync(panel.Factory, panel.Administrator);
                await other.AddReauthenticationProofAsync(panel.Administrator.Password, Deactivate);
                await panel.Client.AddReauthenticationProofAsync(panel.Administrator.Password, Promote);

                var promoting = panel.Client.PostAsJsonAsync(PromoteRoute(panel, app), new { connectionVersion = 0, version = 0 });
                var changing = change switch
                {
                    "connection" => ErrorOfAsync(other.PutAsJsonAsync($"{panel.Route}/applications/{app.Id}/connection", Connection(["http://localhost/callback"]))),
                    "appearance" => ErrorOfAsync(ChangeAppearanceAsync(panel with { Client = other }, app, new { logoUrl = "https://cdn.other.example/logo.png" })),
                    "deactivation" => ErrorOfAsync(other.PostAsync($"{panel.Route}/applications/{app.Id}/deactivate", null)),
                    _ => SuspendAsync()
                };
                var promotion = await ErrorOfAsync(promoting);
                var changed = await changing;

                (string?, string?)[] expected = change switch
                {
                    "connection" or "appearance" => [(null, NotVerified), (Conflict, null)],
                    "deactivation" => [(null, null), ("APPLICATION_INACTIVE", null)],
                    _ => [(null, null), ("ORGANIZATION_SUSPENDED", null)]
                };
                Assert.Contains((promotion, changed), expected);
                var stored = await InDatabaseAsync(panel.Factory, db => db.ApplicationSystems.AsNoTracking().SingleAsync(item => item.Id == app.Id));
                Assert.Equal((promotion is null, change is "connection" or "appearance"), (stored.ProductionAt is not null, stored.IsActive));

                async Task<string?> SuspendAsync()
                {
                    await ChangeStatusAsync(app, OrganizationStatusChange.Suspension);
                    return null;
                }
            }
        }

        static async Task<string?> ErrorOfAsync(Task<HttpResponseMessage> response) => await ErrorCodeAsync(await response);
    }

    /// <summary>Everybody who asks while it is promoted enters or is told the limit; nobody fails, and whoever asks again enters.</summary>
    [RelationalFact]
    public async Task EnteringWhileItIsPromoted_NeverFails()
    {
        using var panel = await PanelAsync(hosts.SqlServer);
        var app = await RegisterAsync(panel);
        await VerifiedAsync(panel, "example.test");
        await FillAsync(app, 24);
        var waiting = new List<(HttpClient Browser, string Interaction, Guid PersonId)>();
        for (var number = 0; number < 10; number++)
        {
            var person = await CreatePersonAsync(panel.Factory);
            var browser = await SignedInAsync(person, app);
            waiting.Add((browser, InteractionId(await AuthorizeAsync(browser, app)), person.Id));
        }
        await panel.Client.AddReauthenticationProofAsync(panel.Administrator.Password, Promote);

        var entering = waiting.Select(EnterAsync).ToList();
        var promotion = await panel.Client.PostAsJsonAsync(PromoteRoute(panel, app), new { connectionVersion = 0, version = 0 });
        var outcomes = await Task.WhenAll(entering);

        await DataAsync(promotion);
        Assert.All(outcomes, outcome => Assert.True(outcome is null or LimitReached, outcome));
        Assert.InRange(outcomes.Count(outcome => outcome is null), 1, 10);
        foreach (var (item, _) in waiting.Zip(outcomes).Where(item => item.Second is not null))
            Assert.Null(await EnterAsync(item));
        Assert.Equal(34, (await ReadAsync(panel, app)).GetProperty("people").GetInt32());
        waiting.ForEach(item => item.Browser.Dispose());

        static async Task<string?> EnterAsync((HttpClient Browser, string Interaction, Guid PersonId) item)
        {
            var completed = await CompleteAsync(item.Browser, item.Interaction, personId: item.PersonId);
            if (!completed.IsSuccessStatusCode)
                return await ErrorCodeAsync(completed) ?? $"{(int)completed.StatusCode}";
            return (await AnswerAsync(completed)).ContainsKey("code") ? null : "no code";
        }
    }

    /// <summary>The change is repeated and finds itself made: it is still the one that has to tell.</summary>
    [RelationalFact]
    public async Task ACommitWhoseAnswerIsLost_StillTellsTheAdministrator()
    {
        var lost = new LostCommit();
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(lost))));
        using var panel = await PanelAsync(host);
        var app = await RegisterAsync(panel);
        await VerifiedAsync(panel, "example.test");
        lost.Next = db => db.ChangeTracker.Entries<ApplicationSystem>().Any(entry => entry.Entity.ProductionAt is not null);

        await PromotedAsync(panel, app);

        Assert.Null(lost.Next);
        Assert.Single(await AuditedAsync(panel), Promoted);
        Assert.Single(await MailsAsync(panel));
    }

    // --- Requests ------------------------------------------------------------------------------

    private Task<Panel> PanelAsync() => PanelAsync(Factory);

    private static async Task<Panel> PanelAsync(WebApplicationFactory<Program> factory)
    {
        var administrator = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, administrator);
        return new Panel(factory, await PanelClientAsync(factory, administrator), administrator, organization);
    }

    /// <summary>An application in testing, open to whoever has an account.</summary>
    private static async Task<ExternalApp> RegisterAsync(Panel panel, string type = "Web", string url = Address)
    {
        var (application, secret) = await RegisterApplicationAsync(panel.Client, panel.Organization, type: type, url: url);
        var id = Id(application);
        return await InDatabaseAsync(panel.Factory, async db =>
        {
            // Straight to the database, so that the connection stays as it was registered.
            (await db.ApplicationRegistrationSettings.SingleAsync(item => item.ApplicationSystemId == id)).RegistrationMode = ApplicationRegistrationMode.Open;
            await db.SaveChangesAsync();
            var code = await db.ApplicationSystems.Where(item => item.Id == id).Select(item => item.Code).SingleAsync();
            return new ExternalApp(id, code, application.GetProperty("clientId").GetString()!, secret, panel.Factory);
        });
    }

    private static async Task<JsonElement> ReadAsync(Panel panel, ExternalApp app) => await DataAsync(await panel.Client.GetAsync($"{panel.Route}/applications/{app.Id}"));

    private static string PromoteRoute(Panel panel, ExternalApp app) => $"{panel.Route}/applications/{app.Id}/promote";

    /// <summary>What goes to production: the connection, how people sign in and how it looks.</summary>
    private sealed record Seen(long ConnectionVersion, long Version);

    private static async Task<Seen> SeenAsync(Panel panel, ExternalApp app)
    {
        var application = await ReadAsync(panel, app);
        return new Seen(application.GetProperty("connectionVersion").GetInt64(), application.GetProperty("version").GetInt64());
    }

    /// <summary>Asks for it with proof and, unless told otherwise, as the application is.</summary>
    private static async Task<HttpResponseMessage> PromoteAsync(Panel panel, ExternalApp app, object? body = null)
    {
        body ??= await SeenAsync(panel, app);
        await panel.Client.AddReauthenticationProofAsync(panel.Administrator.Password, Promote);
        return await panel.Client.PostAsJsonAsync(PromoteRoute(panel, app), body);
    }

    private static async Task<JsonElement> PromotedAsync(Panel panel, ExternalApp app) => await DataAsync(await PromoteAsync(panel, app));

    private static async Task DeactivatedAsync(Panel panel, ExternalApp app)
    {
        await panel.Client.AddReauthenticationProofAsync(panel.Administrator.Password, Deactivate);
        await DataAsync(await panel.Client.PostAsync($"{panel.Route}/applications/{app.Id}/deactivate", null));
    }

    private static object Connection(string[] redirects, string[]? origins = null) => new { redirectUris = redirects, allowedOrigins = origins ?? [] };

    private static Task<HttpResponseMessage> ConnectAsync(Panel panel, ExternalApp app, object connection) =>
        panel.Client.PutAsJsonAsync($"{panel.Route}/applications/{app.Id}/connection", connection);

    private static async Task ConnectedAsync(Panel panel, ExternalApp app, object connection) => await DataAsync(await ConnectAsync(panel, app, connection));

    /// <summary>With the name and the colours that it is created with, unless told otherwise.</summary>
    private static Task<HttpResponseMessage> ChangeAppearanceAsync(Panel panel, ExternalApp app, object change)
    {
        var appearance = new Dictionary<string, object?> { ["name"] = "Tienda", ["primaryColor"] = "#2563EB", ["backgroundColor"] = "#F8FAFC" };
        foreach (var property in JsonSerializer.SerializeToElement(change).EnumerateObject())
            appearance[property.Name] = property.Value;
        return panel.Client.PutAsJsonAsync($"{panel.Route}/applications/{app.Id}/appearance", appearance);
    }

    private static async Task<JsonElement> AddedAsync(Panel panel, string name) => await DataAsync(await panel.Client.PostAsJsonAsync($"{panel.Route}/domains", new { name }));

    private async Task<JsonElement> VerifiedAsync(Panel panel, string name) => await VerifiedAsync(panel, await AddedAsync(panel, name));

    /// <summary>Publishes the record and checks it.</summary>
    private async Task<JsonElement> VerifiedAsync(Panel panel, JsonElement domain)
    {
        hosts.Records.Publish(domain.GetProperty("recordName").GetString()!, domain.GetProperty("recordValue").GetString()!);
        return await DataAsync(await panel.Client.PostAsync($"{panel.Route}/domains/{Id(domain)}/check", null));
    }

    private static Task SetLostAsync(Panel panel, JsonElement domain) => InDatabaseAsync(panel.Factory, async db =>
    {
        (await db.OrganizationDomains.SingleAsync(item => item.Id == Id(domain))).LostAt = DateTime.UtcNow;
        return await db.SaveChangesAsync();
    });

    private static Task<HttpResponseMessage> RemoveAsync(Panel panel, JsonElement domain) => panel.Client.DeleteAsync($"{panel.Route}/domains/{Id(domain)}");

    private static async Task RemovedAsync(Panel panel, JsonElement domain)
    {
        var response = await RemoveAsync(panel, domain);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    // --- Expectations and data -----------------------------------------------------------------

    /// <param name="addresses">Those that the details name, one line each.</param>
    private static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string code, params string[] addresses)
    {
        Assert.Equal(code, await ErrorCodeAsync(response));
        Assert.Equal(status, response.StatusCode);
        if (addresses.Length > 0)
        {
            Assert.Equal(addresses.Select(address => $"'{address}' must use HTTPS in a verified domain of the organization."),
                (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("details").EnumerateArray().Select(line => line.GetString()));
        }
    }

    private static async Task AssertInUseAsync(Panel panel, JsonElement domain, ExternalApp app)
    {
        var response = await RemoveAsync(panel, domain);
        await AssertRefusedAsync(response, HttpStatusCode.Conflict, "DOMAIN_IN_USE");
        Assert.Contains((await NamesAsync(panel, app)).Application, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());
        Assert.True(await InDatabaseAsync(panel.Factory, db => db.OrganizationDomains.AnyAsync(item => item.Id == Id(domain))));
    }

    private static Guid Id(JsonElement item) => item.GetProperty("id").GetGuid();

    private static IEnumerable<(string Address, string Reason)> ProblemsOf(JsonElement application) =>
        application.GetProperty("productionProblems").EnumerateArray().Select(item => (item.GetProperty("address").GetString()!, item.GetProperty("reason").GetString()!));

    private static Task<(string Organization, string Application)> NamesAsync(Panel panel, ExternalApp app) => InDatabaseAsync(panel.Factory, async db => (
        await db.Organizations.Where(item => item.Id == panel.Organization).Select(item => item.Name).SingleAsync(),
        await db.ApplicationSystems.Where(item => item.Id == app.Id).Select(item => item.Name).SingleAsync()));

    /// <summary>The application and its client, as they are stored.</summary>
    private static Task<string> StoredAsync(Panel panel, ExternalApp app) => InDatabaseAsync(panel.Factory, async db => JsonSerializer.Serialize(new
    {
        Application = await db.ApplicationSystems.AsNoTracking().SingleAsync(item => item.Id == app.Id),
        Client = await db.OAuthClients.AsNoTracking().SingleAsync(item => item.ApplicationSystemId == app.Id)
    }));

    private static Task<List<string>> AuditedAsync(Panel panel) => InDatabaseAsync(panel.Factory, db =>
        db.AuditLogs.Where(item => item.OrganizationId == panel.Organization).Select(item => item.Action).ToListAsync());

    /// <summary>What waits to be sent about the organization.</summary>
    private static async Task<IReadOnlyList<OutboxMail>> MailsAsync(Panel panel)
    {
        await using var scope = panel.Factory.Services.CreateAsyncScope();
        return (await OutboxMail.ReadAsync(scope.ServiceProvider)).Where(mail => mail.ActionUrl?.Contains(panel.Organization.ToString()) == true).ToList();
    }
}

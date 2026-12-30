using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AuthCenter.Application.Interfaces;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>What an organization does with its applications. Who may reach which one is <see cref="OrganizationIsolationTests"/>.</summary>
public sealed class OrganizationApplicationTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string RotateSecret = "organization.application.rotate-secret";
    private const string Deactivate = "organization.application.deactivate";
    private const string Address = "https://tienda.acme.example";

    private WebApplicationFactory<Program> Factory => hosts.SwitchedOn;

    /// <summary>An organization, whoever administers it and their session in the panel.</summary>
    private sealed record Panel(HttpClient Client, OrganizationPerson Administrator, Guid Organization) : IDisposable
    {
        public string Route => $"/api/organizations/{Organization}/applications";
        public void Dispose() => Client.Dispose();
    }

    // --- Registering ---------------------------------------------------------------------------

    [Fact]
    public async Task Create_Web_GivesAConfidentialClient_WithItsSecretOnce()
    {
        using var panel = await PanelAsync();

        var response = await CreateAsync(panel, "  Tienda Peñafiel ", url: "https://Tienda.Acme.example/");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await DataAsync(response);
        var secret = created.GetProperty("clientSecret").GetString()!;
        var application = created.GetProperty("application");
        var id = Id(application);
        Assert.EndsWith($"{panel.Route}/{id}", response.Headers.Location!.AbsolutePath);
        Assert.Equal(("Tienda Peñafiel", "Web", true, true, 0), (Text(application, "name"), Text(application, "type"), application.GetProperty("isActive").GetBoolean(),
            application.GetProperty("inTesting").GetBoolean(), application.GetProperty("people").GetInt32()));
        Assert.Equal((HttpsAuthCenterFactory.Authority, 25), (Text(application, "authority"), application.GetProperty("maxPeopleInTesting").GetInt32()));
        Assert.Equal(["openid", "profile", "email", "offline_access"], Texts(application, "scopes"));
        Assert.Equal([$"{Address}/signin-authcenter"], Texts(application, "redirectUris"));
        Assert.Equal([$"{Address}/signout-callback-authcenter"], Texts(application, "postLogoutRedirectUris"));
        Assert.Empty(Texts(application, "allowedOrigins"));
        Assert.Equal($"{Address}/auth/backchannel-logout", Text(application, "backchannelLogoutUri"));

        var client = await ClientAsync(id);
        Assert.Equal((OAuthClientType.Confidential, true, 900, false, "/login", true),
            (client.ClientType, client.RequirePkce, client.AccessTokenLifetimeSeconds, client.AutoConsent, client.LoginUrl, client.IsActive));
        Assert.Equal(["authorization_code", "refresh_token"], JsonSerializer.Deserialize<string[]>(client.GrantTypesJson)!);
        Assert.Equal(Text(application, "clientId"), client.ClientId);
        Assert.True(await AuthenticatesAsync(client.ClientId, secret));

        var read = await panel.Client.GetStringAsync($"{panel.Route}/{id}") + await panel.Client.GetStringAsync(panel.Route);
        Assert.Contains(client.ClientId, read);
        AssertHasNoSecret(read, secret, client.HashedClientSecret!);

        // The sign-in page is AuthCenter's own, in whatever domain it was reached.
        using var browser = Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var authorize = await browser.GetAsync($"/oauth/authorize?response_type=code&client_id={client.ClientId}&redirect_uri={Uri.EscapeDataString($"{Address}/signin-authcenter")}" +
            $"&scope=openid%20offline_access&state=state&nonce=nonce&code_challenge={new string('a', 43)}&code_challenge_method=S256");
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        Assert.StartsWith("/login?interaction_id=", authorize.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Create_Browser_GivesAPublicClient_WithoutSecretNorRefresh()
    {
        using var panel = await PanelAsync();
        var origin = $"https://{Guid.NewGuid():N}.example.test";
        // Asked for before, so that the answer in memory has to be renewed.
        Assert.False(await IsOriginAllowedAsync(origin));

        var (application, secret) = await RegisterApplicationAsync(panel.Client, panel.Organization, type: "Browser", url: $"{origin}/tienda/");

        Assert.Null(secret);
        Assert.Equal("Browser", Text(application, "type"));
        Assert.Equal(["openid", "profile", "email"], Texts(application, "scopes"));
        Assert.Equal([$"{origin}/tienda/callback"], Texts(application, "redirectUris"));
        Assert.Equal([$"{origin}/tienda/"], Texts(application, "postLogoutRedirectUris"));
        Assert.Equal([origin], Texts(application, "allowedOrigins"));
        Assert.Null(Text(application, "backchannelLogoutUri"));
        var client = await ClientAsync(Id(application));
        Assert.Equal((OAuthClientType.Public, null, "[\"authorization_code\"]", true), (client.ClientType, client.HashedClientSecret, client.GrantTypesJson, client.RequirePkce));
        Assert.True(await IsOriginAllowedAsync(origin));

        await DataAsync(await panel.Client.PutAsJsonAsync($"{panel.Route}/{client.ApplicationSystemId}/connection", Connection(origins: ["https://otra.acme.example"])));
        Assert.False(await IsOriginAllowedAsync(origin));
    }

    [Fact]
    public async Task Create_GeneratesCodeAndClientId()
    {
        using var one = await PanelAsync();
        using var other = await PanelAsync();

        var first = await StoredAsync(Id((await RegisterApplicationAsync(one.Client, one.Organization, "Tienda")).Application));
        var second = await StoredAsync(Id((await RegisterApplicationAsync(other.Client, other.Organization, "Tienda")).Application));

        foreach (var (application, client) in new[] { first, second })
        {
            Assert.Equal("Tienda", application.Name);
            Assert.Matches(new Regex("^X[A-Z2-7]{20}$"), application.Code);
            Assert.Matches(new Regex("^app-[a-z2-7]{24}$"), client.ClientId);
        }
        Assert.NotEqual(first.Application.Code, second.Application.Code);
        Assert.NotEqual(first.Client.ClientId, second.Client.ClientId);
    }

    [Fact]
    public async Task Create_StartsInviteOnly_WithConfirmedEmailAndPassword()
    {
        using var panel = await PanelAsync();

        var (application, _) = await RegisterApplicationAsync(panel.Client, panel.Organization, "Tienda");

        Assert.Equal("InviteOnly", Text(application.GetProperty("access"), "entry"));
        var stored = (await StoredAsync(Id(application))).Application;
        Assert.Equal((panel.Organization, "Tienda"), (stored.OrganizationId, stored.BrandingSettings!.DisplayName));
        var settings = stored.RegistrationSettings!;
        Assert.Equal((ApplicationRegistrationMode.InviteOnly, true, true), (settings.RegistrationMode, settings.RequireEmailConfirmation, settings.AllowPasswordLogin));
        Assert.Equal((false, false, false, false, false, false),
            (settings.AllowGoogleLogin, settings.AllowMicrosoftLogin, settings.AllowGitHubLogin, settings.AllowAppleLogin, settings.AllowMagicLink, settings.RequireMfa));
        Assert.Equal((null, null), (settings.DefaultRoleId, settings.AllowedEmailDomains));
    }

    [Fact]
    public async Task Create_Twice_WithTheSameKey_ReturnsTheSameSecret()
    {
        using var panel = await PanelAsync();
        var key = Guid.NewGuid().ToString();

        var first = await DataAsync(await CreateAsync(panel, "Doble clic", key: key));
        var second = await CreateAsync(panel, "Doble clic", key: key);

        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        var repeated = await DataAsync(second);
        Assert.Equal(Id(first.GetProperty("application")), Id(repeated.GetProperty("application")));
        Assert.False(string.IsNullOrEmpty(Text(first, "clientSecret")));
        Assert.Equal(Text(first, "clientSecret"), Text(repeated, "clientSecret"));
        Assert.Equal(1, await CountAsync(Factory, panel));
    }

    [Theory]
    [InlineData("AuthCenter", "Web", Address)]
    [InlineData("acme.com", "Web", Address)]
    [InlineData("", "Web", Address)]
    [InlineData("Tienda", "Mobile", Address)]
    [InlineData("Tienda", "0", Address)]
    [InlineData("Tienda", "Web", "http://acme.example")]
    [InlineData("Tienda", "Web", "ftp://acme.example")]
    [InlineData("Tienda", "Web", "https://user@acme.example")]
    [InlineData("Tienda", "Web", "https://acme.example/#top")]
    [InlineData("Tienda", "Web", "https://ñ-.com")]
    [InlineData("Tienda", "Browser", "https://xn--ñ.com")]
    [InlineData("Tienda", "Browser", "https://a\u200db.com")]
    [InlineData("Tienda", "Web", "https://_ñ.example")]
    [InlineData("Tienda", "Browser", "https://-ñ.example")]
    [InlineData("Tienda", "Web", @"https:\\acme.example")]
    [InlineData("Tienda", "Web", " https://acme.example")]
    [InlineData("Tienda", "Web", "https://acme.example/\n")]
    [InlineData("Tienda", "Web", "https://acme.example/a\tb")]
    [InlineData("Tienda", "Browser", "acme.example")]
    [InlineData("Tienda", "Browser", "")]
    public async Task Create_WithAForbiddenNameOrAddress(string name, string type, string url)
    {
        using var panel = await PanelAsync();

        await AssertRefusedAsync(await CreateAsync(panel, name, type, url), HttpStatusCode.BadRequest, "VALIDATION_FAILED");

        Assert.Equal(0, await CountAsync(Factory, panel));
    }

    /// <summary>What is proposed from the address has to fit where it is stored, however it is written there.</summary>
    [Fact]
    public async Task Create_WithALongAddress()
    {
        using var panel = await PanelAsync();

        await AssertRefusedAsync(await CreateAsync(panel, "Tienda", url: $"{Address}/{new string('a', 200)}"), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        await AssertRefusedAsync(await CreateAsync(panel, "Tienda", url: $"{Address}/{new string('ñ', 40)}"), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(panel, "Tienda", url: $"{Address}/{new string('a', 150)}")).StatusCode);
    }

    [Fact]
    public async Task Create_BeyondTheLimit()
    {
        using var panel = await PanelAsync();
        var first = Id((await RegisterApplicationAsync(panel.Client, panel.Organization)).Application);
        // A suspended organization registers nothing, however few it has.
        await SetStatusAsync(Factory, panel.Organization, OrganizationStatus.Suspended);
        Assert.False(await CanCreateAsync(panel));
        await SetStatusAsync(Factory, panel.Organization, OrganizationStatus.Active);
        for (var number = 2; number <= 10; number++)
        {
            Assert.True(await CanCreateAsync(panel));
            await RegisterApplicationAsync(panel.Client, panel.Organization);
        }

        Assert.False(await CanCreateAsync(panel));
        await AssertRefusedAsync(await CreateAsync(panel, "La once"), HttpStatusCode.Conflict, "APPLICATION_LIMIT_REACHED");
        Assert.Equal(10, await CountAsync(Factory, panel));

        // One that is off does not count, until it is turned on again.
        await DataAsync(await WithProofAsync(panel, Deactivate, $"{panel.Route}/{first}/deactivate"));
        Assert.True(await CanCreateAsync(panel));
        await RegisterApplicationAsync(panel.Client, panel.Organization);
        await AssertRefusedAsync(await panel.Client.PostAsync($"{panel.Route}/{first}/activate", null), HttpStatusCode.Conflict, "APPLICATION_LIMIT_REACHED");
        Assert.False((await StoredAsync(first)).Application.IsActive);
    }

    [Fact]
    public async Task Create_CountsThoseThatAreOff()
    {
        using var host = WithAtMost(Factory, 3);
        using var panel = await PanelAsync(host);
        var ids = new List<Guid>();
        for (var number = 1; number <= 3; number++)
            ids.Add(Id((await RegisterApplicationAsync(panel.Client, panel.Organization)).Application));
        foreach (var id in ids.Take(2))
            await DataAsync(await WithProofAsync(panel, Deactivate, $"{panel.Route}/{id}/deactivate"));

        var list = await DataAsync(await panel.Client.GetAsync(panel.Route));
        Assert.Equal((false, 3), (list.GetProperty("canCreate").GetBoolean(), list.GetProperty("maxApplicationsIncludingInactive").GetInt32()));
        await AssertRefusedAsync(await CreateAsync(panel, "La cuarta"), HttpStatusCode.Conflict, "APPLICATION_TOTAL_LIMIT_REACHED");
        Assert.Equal(3, await CountAsync(host, panel));

        // Turning one on again adds none.
        await DataAsync(await panel.Client.PostAsync($"{panel.Route}/{ids[0]}/activate", null));
        Assert.True((await StoredAsync(ids[0])).Application.IsActive);
    }

    [Fact]
    public async Task Create_IsLimitedPerAddress()
    {
        using var limited = Factory.WithWebHostBuilder(builder => builder.UseSetting("RateLimiting:Enabled", "true"));
        using var panel = new Panel(limited.CreateClient(), null!, Guid.NewGuid());

        for (var attempt = 0; attempt < 20; attempt++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await CreateAsync(panel, "Tienda")).StatusCode);

        await AssertRefusedAsync(await CreateAsync(panel, "Tienda"), HttpStatusCode.TooManyRequests, "RATE_LIMIT_EXCEEDED");
    }

    [Fact]
    public async Task Changes_AreLimitedPerPerson_WhateverTheChange()
    {
        using var limited = Factory.WithWebHostBuilder(builder => builder.UseSetting("RateLimiting:Enabled", "true"));
        using var busy = await PanelClientAsync(limited, await CreatePersonAsync(limited));
        using var colleague = await PanelClientAsync(limited, await CreatePersonAsync(limited));
        var application = $"/api/organizations/{Guid.NewGuid()}/applications/{Guid.NewGuid()}";
        (HttpMethod Method, string Path)[] changes =
            [(HttpMethod.Put, "/connection"), (HttpMethod.Put, "/access"), (HttpMethod.Put, "/appearance"), (HttpMethod.Post, "/rotate-secret"), (HttpMethod.Post, "/activate"), (HttpMethod.Post, "/deactivate")];

        for (var attempt = 0; attempt < 60; attempt++)
            await AssertRefusedAsync(await ChangeAsync(busy, changes[attempt % changes.Length]), HttpStatusCode.NotFound, "ORGANIZATION_NOT_FOUND");

        foreach (var change in changes)
            await AssertRefusedAsync(await ChangeAsync(busy, change), HttpStatusCode.TooManyRequests, "RATE_LIMIT_EXCEEDED");
        // Reading goes on, and so does whoever shares their address.
        await AssertRefusedAsync(await busy.GetAsync(application), HttpStatusCode.NotFound, "ORGANIZATION_NOT_FOUND");
        await AssertRefusedAsync(await ChangeAsync(colleague, changes[0]), HttpStatusCode.NotFound, "ORGANIZATION_NOT_FOUND");

        Task<HttpResponseMessage> ChangeAsync(HttpClient client, (HttpMethod Method, string Path) change) =>
            client.SendAsync(new HttpRequestMessage(change.Method, application + change.Path) { Content = JsonContent.Create(new { }) });
    }

    // --- How people sign in --------------------------------------------------------------------

    [Fact]
    public async Task Access_IsReplaced_AndSaysWhatItWas()
    {
        using var panel = await PanelAsync();
        var (application, _) = await RegisterApplicationAsync(panel.Client, panel.Organization);
        var (id, version) = (Id(application), application.GetProperty("version").GetInt64());
        var role = await RoleAsync(panel, id, "Ventas");
        Assert.Equal("""{"entry":"InviteOnly","allowPassword":true,"allowEmailLink":false,"requireMfa":false,"emailDomains":[],"defaultRoleId":null}""", application.GetProperty("access").GetRawText());
        Assert.Equal(ApplicationRegistrationMode.InviteOnly, await SignInModeAsync(id));

        var changed = await DataAsync(await ChangeAsync(Access("Open", password: false, link: true, mfa: true, ["Acme.example", "peñafiel.example", "acme.example."], role, version)));

        Assert.Equal(ApplicationRegistrationMode.Open, await SignInModeAsync(id));
        Assert.Equal($$"""{"entry":"Open","allowPassword":false,"allowEmailLink":true,"requireMfa":true,"emailDomains":["acme.example","xn--peafiel-5za.example"],"defaultRoleId":"{{role}}"}""", changed.GetProperty("access").GetRawText());
        Assert.Equal(version + 1, changed.GetProperty("version").GetInt64());
        var stored = (await StoredAsync(id)).Application.RegistrationSettings!;
        Assert.Equal((false, true, true, "acme.example,xn--peafiel-5za.example", role),
            (stored.AllowPasswordLogin, stored.AllowMagicLink, stored.RequireMfa, stored.AllowedEmailDomains, stored.DefaultRoleId!.Value));
        var audit = (await AuditAsync(Factory, panel)).Last();
        Assert.Equal("ORGANIZATION_APPLICATION_ACCESS_CHANGED", audit.Action);
        var (from, to) = FromTo(audit);
        Assert.Equal(("InviteOnly", true, 0, null), (Text(from, "Entry"), from.GetProperty("AllowPassword").GetBoolean(), from.GetProperty("EmailDomains").GetArrayLength(), Text(from, "DefaultRole")));
        Assert.Equal(("Open", false, 2, "Ventas"), (Text(to, "Entry"), to.GetProperty("AllowPassword").GetBoolean(), to.GetProperty("EmailDomains").GetArrayLength(), Text(to, "DefaultRole")));

        // Whoever loaded it before, from this form or from the other one, overwrites nothing.
        await AssertRefusedAsync(await ChangeAsync(Access(version: version)), HttpStatusCode.Conflict, "CONCURRENCY_CONFLICT");
        await AssertRefusedAsync(await panel.Client.PutAsJsonAsync($"{panel.Route}/{id}/appearance", Appearance(version: version)), HttpStatusCode.Conflict, "CONCURRENCY_CONFLICT");

        changed = await DataAsync(await ChangeAsync(Access(version: version + 1)));
        Assert.Equal(application.GetProperty("access").GetRawText(), changed.GetProperty("access").GetRawText());
        Assert.Equal((null, null), ((await StoredAsync(id)).Application.RegistrationSettings!.AllowedEmailDomains, (await StoredAsync(id)).Application.RegistrationSettings!.DefaultRoleId));

        Task<HttpResponseMessage> ChangeAsync(object access) => panel.Client.PutAsJsonAsync($"{panel.Route}/{id}/access", access);
    }

    [Fact]
    public async Task Access_NeedsAWayIn()
    {
        using var panel = await PanelAsync();
        var id = Id((await RegisterApplicationAsync(panel.Client, panel.Organization)).Application);
        var before = JsonSerializer.Serialize(await DataAsync(await panel.Client.GetAsync($"{panel.Route}/{id}")));
        string[] twentyOne = [.. Enumerable.Range(1, 21).Select(number => $"a{number}.example")];
        string[] tooLong = [.. Enumerable.Range(1, 20).Select(number => $"a{number}.{new string('a', 50)}.example")];

        foreach (var (reason, access) in new Dictionary<string, object>
        {
            ["neither the password nor the link"] = Access(password: false),
            ["nobody enters"] = Access("Closed"),
            ["a number"] = Access("1"),
            ["with approval"] = Access("ApprovalRequired"),
            ["an address"] = Access(domains: ["ana@acme.example"]),
            ["two in one"] = Access(domains: ["acme.example,other.example"]),
            ["an empty one"] = Access(domains: [""]),
            ["a missing one"] = Access(domains: [null!]),
            ["one label"] = Access(domains: ["localhost"]),
            ["no list"] = new { entry = "Open", allowPassword = true, emailDomains = (string[]?)null },
            ["more than 20"] = Access(domains: twentyOne),
            ["more than fits"] = Access(domains: tooLong)
        })
        {
            var refused = await panel.Client.PutAsJsonAsync($"{panel.Route}/{id}/access", access);
            Assert.True(refused.StatusCode == HttpStatusCode.BadRequest, $"{reason}: {(int)refused.StatusCode}");
        }
        Assert.Equal(before, JsonSerializer.Serialize(await DataAsync(await panel.Client.GetAsync($"{panel.Route}/{id}"))));
        Assert.Equal(20, (await DataAsync(await panel.Client.PutAsJsonAsync($"{panel.Route}/{id}/access", Access(domains: twentyOne[..20])))).GetProperty("access").GetProperty("emailDomains").GetArrayLength());
    }

    [Fact]
    public async Task DefaultRole_OfAnotherApplication_IsRefused()
    {
        using var panel = await PanelAsync();
        using var another = await PanelAsync();
        var id = Id((await RegisterApplicationAsync(panel.Client, panel.Organization)).Application);
        var sibling = Id((await RegisterApplicationAsync(panel.Client, panel.Organization)).Application);
        var foreign = Id((await RegisterApplicationAsync(another.Client, another.Organization)).Application);
        var administrators = await InDatabaseAsync(Factory, db => db.Roles.Where(role => role.IsSystemRole).Select(role => role.Id).FirstAsync());

        foreach (var role in new[] { await RoleAsync(panel, sibling, "Ventas"), await RoleAsync(another, foreign, "Ventas"), administrators, Guid.NewGuid() })
            await AssertRefusedAsync(await ChooseAsync(role), HttpStatusCode.NotFound, "ROLE_NOT_FOUND");

        var stored = (await StoredAsync(id)).Application;
        Assert.Equal((null, 0L), (stored.RegistrationSettings!.DefaultRoleId, stored.Version));
        var own = await RoleAsync(panel, id, "Ventas");
        await DataAsync(await ChooseAsync(own));
        await AssertRefusedAsync(await panel.Client.DeleteAsync($"{panel.Route}/{id}/roles/{own}"), HttpStatusCode.Conflict, "ROLE_IN_USE");

        Task<HttpResponseMessage> ChooseAsync(Guid role) => panel.Client.PutAsJsonAsync($"{panel.Route}/{id}/access", Access(role: role));
    }

    // --- How it looks --------------------------------------------------------------------------

    [Fact]
    public async Task Appearance_IsReplaced_WhereverItIsShown()
    {
        using var panel = await PanelAsync();
        var (application, _) = await RegisterApplicationAsync(panel.Client, panel.Organization, "Tienda");
        var (id, version) = (Id(application), application.GetProperty("version").GetInt64());
        Assert.Equal("""{"name":"Tienda","primaryColor":"#2563EB","backgroundColor":"#F8FAFC","logoUrl":null,"supportUrl":null,"privacyUrl":null,"termsUrl":null}""", application.GetProperty("appearance").GetRawText());

        var changed = await DataAsync(await ChangeAsync(Appearance("  Tienda nueva ", "#0b5d3b", "#fffdf5", "https://cdn.other.example/logo.png", "https://peñafiel.example/Ayuda?a=1", "https://acme.example/legal#privacidad", " ", version)));

        Assert.Equal(("Tienda nueva", version + 1), (Text(changed, "name"), changed.GetProperty("version").GetInt64()));
        var shown = changed.GetProperty("appearance");
        Assert.Equal(["Tienda nueva", "#0B5D3B", "#FFFDF5", "https://cdn.other.example/logo.png", "https://xn--peafiel-5za.example/Ayuda?a=1", "https://acme.example/legal#privacidad", null],
            shown.EnumerateObject().Select(property => property.Value.GetString()));
        var stored = await StoredAsync(id);
        Assert.Equal(("Tienda nueva", "Tienda nueva", "Tienda nueva"), (stored.Application.Name, stored.Application.BrandingSettings!.DisplayName, stored.Client.DisplayName));
        using var anybody = Factory.CreateClient();
        var branding = await DataAsync(await anybody.GetAsync($"/api/applications/branding/{stored.Application.Code}"));
        Assert.Equal(("Tienda nueva", "#0B5D3B", "https://acme.example/legal#privacidad"), (Text(branding, "displayName"), Text(branding, "primaryColor"), Text(branding, "privacyUrl")));
        var audit = (await AuditAsync(Factory, panel)).Last();
        Assert.Equal("ORGANIZATION_APPLICATION_APPEARANCE_CHANGED", audit.Action);
        var (from, to) = FromTo(audit);
        Assert.Equal(("Tienda", "#2563EB", null), (Text(from, "Name"), Text(from, "PrimaryColor"), Text(from, "LogoUrl")));
        Assert.Equal(("Tienda nueva", "#0B5D3B", "https://cdn.other.example/logo.png"), (Text(to, "Name"), Text(to, "PrimaryColor"), Text(to, "LogoUrl")));

        await AssertRefusedAsync(await ChangeAsync(Appearance(version: version)), HttpStatusCode.Conflict, "CONCURRENCY_CONFLICT");

        Task<HttpResponseMessage> ChangeAsync(object appearance) => panel.Client.PutAsJsonAsync($"{panel.Route}/{id}/appearance", appearance);
    }

    [Fact]
    public async Task Appearance_OnlyTakesWhatPeopleCanReadAndOpen()
    {
        using var panel = await PanelAsync();
        var id = Id((await RegisterApplicationAsync(panel.Client, panel.Organization)).Application);
        var before = JsonSerializer.Serialize(await DataAsync(await panel.Client.GetAsync($"{panel.Route}/{id}")));

        var refused = new Dictionary<string, object>
        {
            ["a name that passes for AuthCenter"] = Appearance("AuthCenter"),
            ["a name with a link"] = Appearance("Entra en acme.com"),
            ["white on yellow"] = Appearance(primary: "#FACC15"),
            ["dark on dark"] = Appearance(background: "#111827"),
            ["a colour by its name"] = Appearance(primary: "black"),
            ["a colour that closes the style"] = Appearance(primary: "#000;}"),
            ["no colour"] = new { name = "Tienda" }
        };
        // In testing too: they are links of a page that is served with HTTPS.
        foreach (var address in new[] { "http://acme.example/", "http://localhost/", "javascript:alert(1)", "data:image/png;base64,AA==", "//acme.example/", "https://user@acme.example/", "https://ñ-.com/", $"https://acme.example/{new string('a', 500)}" })
        {
            refused[$"logo {address}"] = Appearance(logo: address);
            refused[$"support {address}"] = Appearance(support: address);
            refused[$"privacy {address}"] = Appearance(privacy: address);
            refused[$"terms {address}"] = Appearance(terms: address);
        }
        foreach (var (reason, appearance) in refused)
        {
            var response = await panel.Client.PutAsJsonAsync($"{panel.Route}/{id}/appearance", appearance);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest && await ErrorCodeAsync(response) == "VALIDATION_FAILED", $"{reason}: {(int)response.StatusCode}");
        }
        Assert.Equal(before, JsonSerializer.Serialize(await DataAsync(await panel.Client.GetAsync($"{panel.Route}/{id}"))));
    }

    // --- Connection ----------------------------------------------------------------------------

    [Fact]
    public async Task Connection_OnlyTakesSafeAddresses()
    {
        using var panel = await PanelAsync();
        var id = Id((await RegisterApplicationAsync(panel.Client, panel.Organization)).Application);
        var before = JsonSerializer.Serialize(await DataAsync(await panel.Client.GetAsync($"{panel.Route}/{id}")));
        string[] twentyOne = [.. Enumerable.Range(1, 21).Select(number => $"https://a{number}.example")];
        string[] tooLong = [.. Enumerable.Range(1, 20).Select(number => $"https://a{number}.example/{new string('a', 300)}")];

        foreach (var (reason, connection) in new Dictionary<string, object>
        {
            ["no return address"] = Connection(redirects: []),
            ["an insecure one"] = Connection(redirects: ["http://acme.example/callback"]),
            ["another scheme"] = Connection(redirects: ["javascript:alert(1)"]),
            ["with a user"] = Connection(redirects: ["https://user@acme.example/callback"]),
            ["with a fragment"] = Connection(redirects: ["https://acme.example/callback#a"]),
            ["repeated"] = Connection(redirects: ["https://acme.example/a", "https://acme.example/a"]),
            ["more than 20"] = Connection(redirects: twentyOne),
            ["more than fits"] = Connection(redirects: tooLong),
            ["a missing one"] = Connection(redirects: [null!]),
            ["no list"] = new { redirectUris = (string[]?)null },
            ["insecure sign-out"] = Connection(signOuts: ["http://acme.example/"]),
            ["repeated sign-out"] = Connection(signOuts: ["https://acme.example/", "https://acme.example/"]),
            ["more than 20 sign-outs"] = Connection(signOuts: twentyOne),
            ["more sign-outs than fit"] = Connection(signOuts: tooLong),
            ["an origin with a path"] = Connection(origins: ["https://acme.example/tienda"]),
            ["an insecure origin"] = Connection(origins: ["http://acme.example"]),
            ["a repeated origin"] = Connection(origins: ["https://acme.example", "https://acme.example"]),
            ["more than 20 origins"] = Connection(origins: twentyOne),
            ["an insecure notice"] = Connection(notice: "http://acme.example/logout"),
            ["a notice to this computer"] = Connection(notice: "https://localhost:5001/logout"),
            ["a notice to this computer by address"] = Connection(notice: "https://127.0.0.1/logout"),
            ["a sign-in address no browser can open"] = Connection(redirects: ["https://ñ-.com/callback"]),
            ["a sign-out address no browser can open"] = Connection(signOuts: ["https://xn--ñ.com/"]),
            ["an origin no browser sends"] = Connection(origins: ["https://ñ-.com"]),
            ["an origin with a joiner"] = Connection(origins: ["https://a\u200db.com"]),
            ["a notice nobody can receive"] = Connection(notice: "https://ñ-.com/logout"),
            ["a sign-in address that stays in Unicode"] = Connection(redirects: ["https://_ñ.example/callback"]),
            ["a sign-out address that stays in Unicode"] = Connection(signOuts: ["https://-ñ.example/"]),
            ["an origin with a label too long for ASCII"] = Connection(origins: [$"https://ñ{new string('a', 63)}.example"]),
            ["a notice that stays in Unicode"] = Connection(notice: "https://_ñ.example/logout"),
            ["with backslashes after the scheme"] = Connection(redirects: [@"https:\\acme.example/callback"]),
            ["a notice with backslashes after the scheme"] = Connection(notice: @"https:\\peñafiel.example/logout?next=https://acme.example"),
            ["surrounded by spaces"] = Connection(redirects: ["https://acme.example/callback "]),
            ["with a line break"] = Connection(signOuts: ["https://acme.example/\r\n"]),
            ["an origin with a tab"] = Connection(origins: ["\thttps://acme.example"]),
            ["a notice with a control character"] = Connection(notice: "https://acme.example/log\u0001out"),
            ["repeated as browsers send it"] = Connection(redirects: ["https://peñafiel.example/a", "https://xn--peafiel-5za.example/a"]),
            ["a repeated origin as browsers send it"] = Connection(origins: ["https://peñafiel.example", "https://xn--peafiel-5za.example"]),
            ["a long notice"] = Connection(notice: $"https://acme.example/{new string('a', 500)}")
        })
        {
            var refused = await ConnectAsync(connection);
            Assert.True(refused.StatusCode == HttpStatusCode.BadRequest, $"{reason}: {(int)refused.StatusCode} {await refused.Content.ReadAsStringAsync()}");
        }
        Assert.Equal(before, JsonSerializer.Serialize(await DataAsync(await panel.Client.GetAsync($"{panel.Route}/{id}"))));

        string[] redirects = ["http://localhost:5000/callback", .. twentyOne[..19]];
        var changed = await DataAsync(await ConnectAsync(Connection(redirects, twentyOne[..20], ["https://Tienda.Acme.example/"], "https://acme.example/logout")));
        Assert.Equal(redirects, Texts(changed, "redirectUris"));
        Assert.Equal(twentyOne[..20], Texts(changed, "postLogoutRedirectUris"));
        // As browsers send it.
        Assert.Equal([Address], Texts(changed, "allowedOrigins"));
        Assert.Equal("https://acme.example/logout", Text(changed, "backchannelLogoutUri"));

        changed = await DataAsync(await ConnectAsync(Connection(["https://acme.example/callback"], notice: "")));
        Assert.Equal(["https://acme.example/callback"], Texts(changed, "redirectUris"));
        Assert.Empty(Texts(changed, "postLogoutRedirectUris").Concat(Texts(changed, "allowedOrigins")));
        Assert.Null(Text(changed, "backchannelLogoutUri"));

        Task<HttpResponseMessage> ConnectAsync(object connection) => panel.Client.PutAsJsonAsync($"{panel.Route}/{id}/connection", connection);
    }

    /// <summary>As much as a request may carry, in one address or in many: one alone cost half a minute.</summary>
    [Theory]
    [InlineData("url", 1)]
    [InlineData("redirectUris", 1)]
    [InlineData("postLogoutRedirectUris", 1)]
    [InlineData("allowedOrigins", 1)]
    [InlineData("backchannelLogoutUri", 1)]
    [InlineData("redirectUris", 345)]
    public async Task HugeAddresses_AreRefusedAtOnce(string field, int count)
    {
        using var panel = await PanelAsync();
        var id = Id((await RegisterApplicationAsync(panel.Client, panel.Organization)).Application);
        var path = $"{panel.Route}/{id}/connection";
        await DataAsync(await panel.Client.PutAsJsonAsync(path, Connection(["https://peñafiel.example/callback"])));
        var address = $"\"https://{string.Concat(Enumerable.Repeat("ñ.", 680_000 / count))}com\"";
        var list = $"[{string.Join(',', Enumerable.Repeat(address, count))}]";
        var body = field switch
        {
            "url" => $$"""{"name":"Tienda","type":"Web","url":{{address}}}""",
            "redirectUris" => $$"""{"redirectUris":{{list}}}""",
            _ => $$"""{"redirectUris":["https://acme.example/callback"],"{{field}}":{{(field == "backchannelLogoutUri" ? address : list)}}}"""
        };
        Assert.InRange(Encoding.UTF8.GetByteCount(body), 1_900_000, 2 * 1024 * 1024);
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        var watch = Stopwatch.StartNew();

        var response = await (field == "url" ? panel.Client.PostAsync(panel.Route, content) : panel.Client.PutAsync(path, content));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"{watch.Elapsed}");
        await AssertRefusedAsync(response, HttpStatusCode.BadRequest, "VALIDATION_FAILED");
    }

    [Theory]
    [InlineData("localhost.")]
    [InlineData("tienda.localhost")]
    [InlineData("tienda.LOCALHOST.")]
    [InlineData("ｌocalhost")]
    [InlineData("127.1")]
    [InlineData("127.0.0.1.")]
    [InlineData("0.0.0.0")]
    [InlineData("10.0.0.1")]
    [InlineData("172.20.1.1")]
    [InlineData("192.168.1.10")]
    [InlineData("169.254.169.254")]
    [InlineData("240.0.0.1")]
    [InlineData("[::1]")]
    [InlineData("[::]")]
    [InlineData("[fe80::1]")]
    [InlineData("[fd12:3456::1]")]
    [InlineData("[::ffff:10.0.0.1]")]
    [InlineData("93.184.215.14", true)]
    [InlineData("[2606:4700:10::6814:179a]", true)]
    [InlineData("localhost.example", true)]
    public async Task Connection_TakesNoNoticeWhereAuthCenterDoesNotReach(string host, bool reached = false)
    {
        using var panel = await PanelAsync();
        var id = Id((await RegisterApplicationAsync(panel.Client, panel.Organization)).Application);

        var response = await panel.Client.PutAsJsonAsync($"{panel.Route}/{id}/connection", Connection(notice: $"https://{host}/logout"));

        Assert.Equal(reached ? HttpStatusCode.OK : HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>The addresses are compared with what browsers send, character by character.</summary>
    [Fact]
    public async Task Connection_KeepsWhatIsTyped_ButForAHostThatBrowsersSendInAscii()
    {
        using var panel = await PanelAsync();
        var id = Id((await RegisterApplicationAsync(panel.Client, panel.Organization)).Application);

        var changed = await DataAsync(await panel.Client.PutAsJsonAsync($"{panel.Route}/{id}/connection", Connection(
            ["https://Peñafiel.example:8443/Señal?De=Ñ", "https://Acme.example/Callback"], ["https://peñafiel.example"], ["https://Pen\u0303afiel.example/"], "https://peñafiel.example/logout")));

        Assert.Equal(["https://xn--peafiel-5za.example:8443/Señal?De=Ñ", "https://Acme.example/Callback"], Texts(changed, "redirectUris"));
        Assert.Equal(["https://xn--peafiel-5za.example"], Texts(changed, "postLogoutRedirectUris"));
        Assert.Equal(["https://xn--peafiel-5za.example"], Texts(changed, "allowedOrigins"));
        Assert.Equal("https://xn--peafiel-5za.example/logout", Text(changed, "backchannelLogoutUri"));
        Assert.True(await IsOriginAllowedAsync("https://xn--peafiel-5za.example"));
    }

    [Fact]
    public async Task Connection_ChangedByTwo_Conflicts()
    {
        using var panel = await PanelAsync();
        var (application, _) = await RegisterApplicationAsync(panel.Client, panel.Organization);
        var path = $"{panel.Route}/{Id(application)}/connection";
        var loaded = application.GetProperty("connectionVersion").GetInt64();

        var saved = await DataAsync(await panel.Client.PutAsJsonAsync(path, Connection(["https://one.example/callback"], version: loaded)));
        await AssertRefusedAsync(await panel.Client.PutAsJsonAsync(path, Connection(["https://other.example/callback"], version: loaded)), HttpStatusCode.Conflict, "CONCURRENCY_CONFLICT");

        Assert.True(saved.GetProperty("connectionVersion").GetInt64() > loaded);
        // Whoever is changing its name meanwhile is not disturbed.
        Assert.Equal(application.GetProperty("version").GetInt64(), saved.GetProperty("version").GetInt64());
        Assert.Equal("[\"https://one.example/callback\"]", (await ClientAsync(Id(application))).RedirectUrisJson);
    }

    // --- Secret --------------------------------------------------------------------------------

    [Fact]
    public async Task RotateSecret_NeedsTheProof_AndTheOldOneStopsWorking()
    {
        using var panel = await PanelAsync();
        var (application, first) = await RegisterApplicationAsync(panel.Client, panel.Organization);
        var clientId = Text(application, "clientId")!;
        var path = $"{panel.Route}/{Id(application)}/rotate-secret";

        await AssertRefusedAsync(await panel.Client.PostAsync(path, null), HttpStatusCode.Forbidden, "REAUTHENTICATION_REQUIRED");
        await AssertRefusedAsync(await WithProofAsync(panel, Deactivate, path), HttpStatusCode.Forbidden, "REAUTHENTICATION_REQUIRED");
        Assert.True(await AuthenticatesAsync(clientId, first!));

        var second = Text(await DataAsync(await WithProofAsync(panel, RotateSecret, path)), "clientSecret")!;

        Assert.NotEqual(first, second);
        Assert.False(await AuthenticatesAsync(clientId, first!));
        Assert.True(await AuthenticatesAsync(clientId, second));

        var browser = Id((await RegisterApplicationAsync(panel.Client, panel.Organization, type: "Browser")).Application);
        await AssertRefusedAsync(await WithProofAsync(panel, RotateSecret, $"{panel.Route}/{browser}/rotate-secret"), HttpStatusCode.Conflict, "APPLICATION_WITHOUT_SECRET");
        Assert.Null((await ClientAsync(browser)).HashedClientSecret);
    }

    // --- Turning it off and on -----------------------------------------------------------------

    [Fact] public Task Deactivate_EndsItsTokens_AndNotTheAuthCenterSession() => DeactivateAndActivateAsync(Factory);
    [RelationalFact] public Task Deactivate_EndsItsTokens_AndNotTheAuthCenterSession_OnSqlServer() => DeactivateAndActivateAsync(hosts.SqlServer);

    private static async Task DeactivateAndActivateAsync(WebApplicationFactory<Program> factory)
    {
        using var panel = await PanelAsync(factory);
        var id = Id((await RegisterApplicationAsync(panel.Client, panel.Organization)).Application);
        var other = Id((await RegisterApplicationAsync(panel.Client, panel.Organization)).Application);
        var (application, client) = await StoredAsync(id, factory);
        var person = await CreatePersonAsync(factory);
        // Signed in to AuthCenter from this very application.
        await IssueSessionAsync(factory, person, application.Code);
        await GrantAsync(client);
        await GrantAsync((await StoredAsync(other, factory)).Client);
        Assert.True(await CachedAsActiveAsync());

        await AssertRefusedAsync(await panel.Client.PostAsync($"{panel.Route}/{id}/deactivate", null), HttpStatusCode.Forbidden, "REAUTHENTICATION_REQUIRED");
        Assert.True((await StoredAsync(id, factory)).Application.IsActive);
        var off = await DataAsync(await WithProofAsync(panel, Deactivate, $"{panel.Route}/{id}/deactivate"));

        Assert.False(off.GetProperty("isActive").GetBoolean());
        Assert.Equal(1, off.GetProperty("people").GetInt32());
        Assert.False(await CachedAsActiveAsync());
        var tokens = await InDatabaseAsync(factory, db => db.RefreshTokens.AsNoTracking().Where(token => token.UserId == person.Id).ToListAsync());
        Assert.NotNull(Assert.Single(tokens, token => token.OAuthClientId == client.ClientId).RevokedAt);
        Assert.Null(Assert.Single(tokens, token => token.OAuthClientId is not null && token.OAuthClientId != client.ClientId).RevokedAt);
        Assert.Null(Assert.Single(tokens, token => token.OAuthClientId is null).RevokedAt);
        Assert.False((await StoredAsync(id, factory)).Application.DeactivatedWithOrganization);

        var on = await DataAsync(await panel.Client.PostAsync($"{panel.Route}/{id}/activate", null));
        Assert.True(on.GetProperty("isActive").GetBoolean());
        Assert.Equal(JsonSerializer.Serialize(on), JsonSerializer.Serialize(await DataAsync(await panel.Client.GetAsync($"{panel.Route}/{id}"))));
        Assert.True(await CachedAsActiveAsync());

        // Asking for what it already is changes nothing.
        await DataAsync(await panel.Client.PostAsync($"{panel.Route}/{id}/activate", null));
        Assert.Equal(["ORGANIZATION_APPLICATION_CREATED", "ORGANIZATION_APPLICATION_DEACTIVATED", "ORGANIZATION_APPLICATION_ACTIVATED"],
            (await AuditAsync(factory, panel)).Where(audit => audit.EntityId == id.ToString()).Select(audit => audit.Action));

        Task GrantAsync(OAuthClient to) => InDatabaseAsync(factory, db =>
        {
            var now = DateTime.UtcNow;
            db.RefreshTokens.Add(new RefreshToken
            {
                Id = Guid.NewGuid(), UserId = person.Id, ApplicationCode = "ANY", TokenHash = Guid.NewGuid().ToString("N"), OAuthClientId = to.ClientId, GrantedScopes = "openid",
                TokenFamilyId = Guid.NewGuid(), CreatedAt = now, ExpiresAt = now.AddDays(1), AbsoluteExpiresAt = now.AddDays(1)
            });
            return db.SaveChangesAsync();
        });
        async Task<bool> CachedAsActiveAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<IApplicationService>().GetByCodeWithSettingsAsync(application.Code))!.IsActive;
        }
    }

    [Fact]
    public async Task AnApplicationThatIsOff_LosesItsOrigins()
    {
        using var panel = await PanelAsync();
        var origin = $"https://{Guid.NewGuid():N}.example.test";
        var id = Id((await RegisterApplicationAsync(panel.Client, panel.Organization, type: "Browser", url: origin)).Application);
        Assert.True(await IsOriginAllowedAsync(origin));

        await DataAsync(await WithProofAsync(panel, Deactivate, $"{panel.Route}/{id}/deactivate"));
        Assert.False(await IsOriginAllowedAsync(origin));
        await DataAsync(await panel.Client.PostAsync($"{panel.Route}/{id}/activate", null));
        Assert.True(await IsOriginAllowedAsync(origin));

        // Closing the organization turns it off too.
        Assert.Equal(HttpStatusCode.OK, (await WithProofAsync(panel, "organization.close", $"/api/organizations/{panel.Organization}/close")).StatusCode);
        Assert.False(await IsOriginAllowedAsync(origin));
    }

    // --- Audit and readers ---------------------------------------------------------------------

    [Fact]
    public async Task EachChange_IsAudited_WithoutSecrets()
    {
        using var panel = await PanelAsync();
        var (application, first) = await RegisterApplicationAsync(panel.Client, panel.Organization);
        var id = Id(application);
        var path = $"{panel.Route}/{id}";
        var firstHash = (await ClientAsync(id)).HashedClientSecret!;
        await DataAsync(await panel.Client.PutAsJsonAsync($"{path}/connection", Connection(["https://nueva.acme.example/callback"])));
        var second = Text(await DataAsync(await WithProofAsync(panel, RotateSecret, $"{path}/rotate-secret")), "clientSecret")!;
        await DataAsync(await WithProofAsync(panel, Deactivate, $"{path}/deactivate"));
        await DataAsync(await panel.Client.PostAsync($"{path}/activate", null));
        await DataAsync(await panel.Client.PutAsJsonAsync($"{path}/access", Access(domains: ["acme.example"])));
        await DataAsync(await panel.Client.PutAsJsonAsync($"{path}/appearance", Appearance(primary: "#111827")));

        var audits = await AuditAsync(Factory, panel);

        Assert.Equal(
        [
            "ORGANIZATION_APPLICATION_CREATED", "ORGANIZATION_APPLICATION_CONNECTION_CHANGED",
            "ORGANIZATION_APPLICATION_SECRET_ROTATED", "ORGANIZATION_APPLICATION_DEACTIVATED", "ORGANIZATION_APPLICATION_ACTIVATED",
            "ORGANIZATION_APPLICATION_ACCESS_CHANGED", "ORGANIZATION_APPLICATION_APPEARANCE_CHANGED"
        ], audits.Select(audit => audit.Action));
        Assert.All(audits, audit => Assert.Equal((panel.Administrator.Id, nameof(ApplicationSystem), id.ToString()), (audit.UserId!.Value, audit.EntityName, audit.EntityId)));
        Assert.Contains("https://nueva.acme.example/callback", audits[1].MetadataJson);
        var recorded = JsonSerializer.Serialize(await InDatabaseAsync(Factory, db => db.AuditLogs.AsNoTracking().Where(item => item.UserId == panel.Administrator.Id).ToListAsync()));
        AssertHasNoSecret(recorded, first!, firstHash, second, (await ClientAsync(id)).HashedClientSecret!);
    }

    [Fact]
    public async Task Reader_SeesTheConnection_ButNoSecret()
    {
        var reader = await CreatePersonAsync(Factory);
        using var panel = await PanelAsync(reader: reader);
        var (application, secret) = await RegisterApplicationAsync(panel.Client, panel.Organization);
        var id = Id(application);
        foreach (var active in new[] { true, true, false })
        {
            var person = await CreatePersonAsync(Factory);
            await InDatabaseAsync(Factory, db =>
            {
                db.UserApplicationAccesses.Add(new UserApplicationAccess { Id = Guid.NewGuid(), UserId = person.Id, ApplicationSystemId = id, IsActive = active, CreatedAt = DateTime.UtcNow });
                return db.SaveChangesAsync();
            });
        }
        using var readerPanel = await PanelClientAsync(Factory, reader);

        var list = await DataAsync(await readerPanel.GetAsync(panel.Route));
        var seen = await DataAsync(await readerPanel.GetAsync($"{panel.Route}/{id}"));

        Assert.Equal((false, 25), (list.GetProperty("canCreate").GetBoolean(), list.GetProperty("maxPeopleInTesting").GetInt32()));
        var listed = Assert.Single(list.GetProperty("applications").EnumerateArray());
        foreach (var shown in new[] { listed, seen })
            Assert.Equal((id, "Web", true, true, 2), (Id(shown), Text(shown, "type"), shown.GetProperty("isActive").GetBoolean(), shown.GetProperty("inTesting").GetBoolean(), shown.GetProperty("people").GetInt32()));
        Assert.Equal(Text(application, "clientId"), Text(seen, "clientId"));
        Assert.Equal(Texts(application, "redirectUris"), Texts(seen, "redirectUris"));
        Assert.DoesNotContain(seen.EnumerateObject(), property => property.Name.Contains("secret", StringComparison.OrdinalIgnoreCase));
        AssertHasNoSecret(JsonSerializer.Serialize(new { list, seen }), secret!, (await ClientAsync(id)).HashedClientSecret!);
        await AssertRefusedAsync(await readerPanel.GetAsync($"{panel.Route}/{Guid.NewGuid()}"), HttpStatusCode.NotFound, "APPLICATION_NOT_FOUND");
    }

    // --- At the same time, on SQL Server -------------------------------------------------------

    [RelationalFact]
    public async Task SimultaneousCreations_RespectTheLimit()
    {
        using var panel = await PanelAsync(hosts.SqlServer);

        var responses = await Task.WhenAll(Enumerable.Range(1, 14).Select(number => CreateAsync(panel, $"Tienda {number}")));

        Assert.Equal(10, responses.Count(response => response.StatusCode == HttpStatusCode.Created));
        foreach (var refused in responses.Where(response => response.StatusCode != HttpStatusCode.Created))
            await AssertRefusedAsync(refused, HttpStatusCode.Conflict, "APPLICATION_LIMIT_REACHED");
        Assert.Equal(10, await CountAsync(hosts.SqlServer, panel));
        var list = await DataAsync(await panel.Client.GetAsync(panel.Route));
        Assert.Equal((10, false), (list.GetProperty("applications").GetArrayLength(), list.GetProperty("canCreate").GetBoolean()));
    }

    [RelationalFact]
    public async Task SimultaneousCreations_RespectTheTotal()
    {
        await using var host = WithAtMost(hosts.SqlServer, 3);
        using var panel = await PanelAsync(host);
        for (var number = 1; number <= 2; number++)
        {
            var id = Id((await RegisterApplicationAsync(panel.Client, panel.Organization)).Application);
            await DataAsync(await WithProofAsync(panel, Deactivate, $"{panel.Route}/{id}/deactivate"));
        }

        var responses = await Task.WhenAll(CreateAsync(panel, "Una"), CreateAsync(panel, "Otra"));

        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
        await AssertRefusedAsync(responses.Single(response => response.StatusCode != HttpStatusCode.Created), HttpStatusCode.Conflict, "APPLICATION_TOTAL_LIMIT_REACHED");
        Assert.Equal(3, await CountAsync(host, panel));
    }

    /// <summary>No foreign key keeps the default role: the lock does.</summary>
    [RelationalFact]
    public async Task ChoosingTheDefaultRole_WhileItIsDeleted_HasOneOutcome()
    {
        using var panel = await PanelAsync(hosts.SqlServer);
        var id = Id((await RegisterApplicationAsync(panel.Client, panel.Organization)).Application);
        for (var round = 0; round < 8; round++)
        {
            var role = await RoleAsync(panel, id, $"Rol {round}");
            var choose = () => panel.Client.PutAsJsonAsync($"{panel.Route}/{id}/access", Access(role: role));
            var delete = () => panel.Client.DeleteAsync($"{panel.Route}/{id}/roles/{role}");

            Task<HttpResponseMessage> choosing, deleting;
            if (round % 2 == 0)
                (choosing, deleting) = (choose(), delete());
            else
                (deleting, choosing) = (delete(), choose());
            await Task.WhenAll(choosing, deleting);

            if ((await choosing).IsSuccessStatusCode)
                await AssertRefusedAsync(await deleting, HttpStatusCode.Conflict, "ROLE_IN_USE");
            else
                await AssertRefusedAsync(await choosing, HttpStatusCode.NotFound, "ROLE_NOT_FOUND");
            Assert.NotEqual((await choosing).IsSuccessStatusCode, (await deleting).IsSuccessStatusCode);
            await DataAsync(await panel.Client.PutAsJsonAsync($"{panel.Route}/{id}/access", Access()));
        }
    }

    // --- Requests ------------------------------------------------------------------------------

    /// <summary>The same, where an organization has at most this many applications, active or not.</summary>
    private static WebApplicationFactory<Program> WithAtMost(WebApplicationFactory<Program> factory, int applications) => factory.WithWebHostBuilder(builder => builder
        .UseSetting("Organizations:MaxApplications", $"{applications}")
        .UseSetting("Organizations:MaxApplicationsIncludingInactive", $"{applications}"));

    private Task<Panel> PanelAsync(OrganizationPerson? reader = null) => PanelAsync(Factory, reader);

    private static async Task<Panel> PanelAsync(WebApplicationFactory<Program> factory, OrganizationPerson? reader = null)
    {
        var administrator = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, administrator, reader is null ? [] : [(reader, OrganizationMemberRole.Reader)]);
        return new Panel(await PanelClientAsync(factory, administrator), administrator, organization);
    }

    private static Task<HttpResponseMessage> CreateAsync(Panel panel, string name, string type = "Web", string url = Address, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, panel.Route) { Content = JsonContent.Create(new { name, type, url }) };
        if (key is not null)
            request.Headers.Add("Idempotency-Key", key);
        return panel.Client.SendAsync(request);
    }

    private static object Connection(string[]? redirects = null, string[]? signOuts = null, string[]? origins = null, string? notice = null, long? version = null) => new
    {
        redirectUris = redirects ?? [$"{Address}/callback"],
        postLogoutRedirectUris = signOuts ?? [],
        allowedOrigins = origins ?? [],
        backchannelLogoutUri = notice,
        version
    };

    /// <summary>As an application is created, unless told otherwise.</summary>
    private static object Access(string entry = "InviteOnly", bool password = true, bool link = false, bool mfa = false, string[]? domains = null, Guid? role = null, long? version = null) =>
        new { entry, allowPassword = password, allowEmailLink = link, requireMfa = mfa, emailDomains = domains ?? [], defaultRoleId = role, version };

    private static object Appearance(
        string name = "Tienda", string primary = "#2563EB", string background = "#F8FAFC", string? logo = null, string? support = null, string? privacy = null, string? terms = null, long? version = null) =>
        new { name, primaryColor = primary, backgroundColor = background, logoUrl = logo, supportUrl = support, privacyUrl = privacy, termsUrl = terms, version };

    private static async Task<Guid> RoleAsync(Panel panel, Guid applicationId, string name) =>
        Id(await DataAsync(await panel.Client.PostAsJsonAsync($"{panel.Route}/{applicationId}/roles", new { name })));

    private static async Task<HttpResponseMessage> WithProofAsync(Panel panel, string purpose, string path)
    {
        await panel.Client.AddReauthenticationProofAsync(panel.Administrator.Password, purpose);
        return await panel.Client.PostAsync(path, null);
    }

    private static async Task<bool> CanCreateAsync(Panel panel) => (await DataAsync(await panel.Client.GetAsync(panel.Route))).GetProperty("canCreate").GetBoolean();

    /// <summary>Whether AuthCenter takes the secret as the client's.</summary>
    private async Task<bool> AuthenticatesAsync(string clientId, string secret)
    {
        using var client = Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/oauth/introspect") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = "none" }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{Uri.EscapeDataString(secret)}")));
        var response = await client.SendAsync(request);
        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Unauthorized });
        return response.IsSuccessStatusCode;
    }

    private async Task<bool> IsOriginAllowedAsync(string origin)
    {
        using var client = Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Options, "/oauth/token");
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", "POST");
        var response = await client.SendAsync(request);
        return response.Headers.TryGetValues("Access-Control-Allow-Origin", out var allowed) && allowed.Single() == origin;
    }

    // --- Expectations and data -------------------------------------------------------------------

    private static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(code, await ErrorCodeAsync(response));
        Assert.Equal(status, response.StatusCode);
    }

    /// <summary>Neither as it is nor as JSON writes it.</summary>
    private static void AssertHasNoSecret(string text, params string[] secrets) => Assert.All(secrets, secret =>
    {
        Assert.False(string.IsNullOrEmpty(secret));
        Assert.DoesNotContain(secret, text);
        Assert.DoesNotContain(JsonSerializer.Serialize(secret).Trim('"'), text);
    });

    private static (JsonElement From, JsonElement To) FromTo(AuditLog audit)
    {
        var recorded = JsonDocument.Parse(audit.MetadataJson!).RootElement;
        return (recorded.GetProperty("from"), recorded.GetProperty("to"));
    }

    private static Guid Id(JsonElement item) => item.GetProperty("id").GetGuid();
    private static string? Text(JsonElement item, string property) => item.GetProperty(property).GetString();
    private static string[] Texts(JsonElement item, string property) => [.. item.GetProperty(property).EnumerateArray().Select(value => value.GetString()!)];

    private async Task<OAuthClient> ClientAsync(Guid applicationId) => (await StoredAsync(applicationId)).Client;

    private Task<(ApplicationSystem Application, OAuthClient Client)> StoredAsync(Guid applicationId) => StoredAsync(applicationId, Factory);

    private static Task<(ApplicationSystem Application, OAuthClient Client)> StoredAsync(Guid applicationId, WebApplicationFactory<Program> factory) => InDatabaseAsync(factory, async db =>
    {
        var application = await db.ApplicationSystems.AsNoTracking().Include(item => item.RegistrationSettings).Include(item => item.BrandingSettings).Include(item => item.OAuthClients)
            .SingleAsync(item => item.Id == applicationId);
        return (application, Assert.Single(application.OAuthClients));
    });

    /// <summary>What signing in to the application reads.</summary>
    private async Task<ApplicationRegistrationMode> SignInModeAsync(Guid applicationId)
    {
        var code = (await StoredAsync(applicationId)).Application.Code;
        await using var scope = Factory.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IApplicationService>().GetByCodeWithSettingsAsync(code))!.RegistrationSettings!.RegistrationMode;
    }

    private static Task<List<AuditLog>> AuditAsync(WebApplicationFactory<Program> factory, Panel panel) => InDatabaseAsync(factory, db =>
        db.AuditLogs.AsNoTracking().Where(item => item.OrganizationId == panel.Organization).OrderBy(item => item.CreatedAt).ToListAsync());

    private static Task<int> CountAsync(WebApplicationFactory<Program> factory, Panel panel) =>
        InDatabaseAsync(factory, db => db.ApplicationSystems.CountAsync(item => item.OrganizationId == panel.Organization));
}

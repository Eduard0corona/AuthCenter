using System.Net;
using System.Text.Json;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// An organization writes the links to AuthCenter that end in its site. Whoever follows one is told where
/// it goes before leaving, unless AuthCenter answers for that address or they accepted to enter.
/// </summary>
public sealed class UncheckedDestinationTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string SignedOut = "https://app.example.test/signout-callback-authcenter";
    private const string Host = "app.example.test";

    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

    [Theory]
    [InlineData(false, false, "https://app.acme.example/x", null)]                      // internal
    [InlineData(true, false, "https://app.acme.example/x", "app.acme.example")]         // in testing, however proven
    [InlineData(true, false, "http://localhost:5173/callback", null)]
    [InlineData(true, false, "https://tienda.localhost/callback", null)]
    [InlineData(true, false, "http://127.0.0.1:5000/callback", null)]
    [InlineData(true, false, "http://[::1]:5000/callback", null)]
    [InlineData(true, false, "https://192.168.1.10/callback", "192.168.1.10")]
    [InlineData(true, false, "https://localhost.acme.example/callback", "localhost.acme.example")]
    [InlineData(true, false, "https://\u00F1and\u00FA.example/", "xn--and-6ma2c.example")]
    [InlineData(true, true, "https://app.acme.example/x", null)]
    [InlineData(true, true, "https://acme.example.other.example/x", "acme.example.other.example")]
    [InlineData(true, true, "https://\u00F1and\u00FA.example/", "xn--and-6ma2c.example")]
    public void HostOf(bool external, bool inProduction, string address, string? host)
    {
        var application = new ApplicationSystem { OrganizationId = external ? Guid.NewGuid() : null, ProductionAt = inProduction ? DateTime.UtcNow : null };

        Assert.Equal(host, UncheckedDestinations.HostOf(application, address, ["acme.example"]));
    }

    // --- Signing out -----------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SignOut_WithoutSession_NamesWhereItGoes(bool withIdToken)
    {
        var app = await RegisterExternalAsync(On);
        using var signedIn = await SignedInAsync(await CreatePersonAsync(On), app);
        var tokens = await EnterAndExchangeAsync(signedIn, app);
        using var browser = BrowserOf(On);

        var location = await LogoutAsync(browser, app, withIdToken ? tokens : null);

        Assert.StartsWith("/logout?logout_id=", location);
        var logoutId = location[(location.IndexOf('=') + 1)..];
        var asked = await DataAsync(await browser.GetAsync($"/oauth/logout/{logoutId}"));
        Assert.Equal((Host, withIdToken), (asked.GetProperty("uncheckedHost").GetString(), asked.GetProperty("signedOutOfApplication").GetBoolean()));
        // What the ID token names has ended already.
        using var refreshed = await RefreshAsync(app, tokens);
        Assert.Equal(withIdToken ? HttpStatusCode.BadRequest : HttpStatusCode.OK, refreshed.StatusCode);
        // The answer goes on to it.
        var answered = await DataAsync(await browser.PostAsync($"/oauth/logout/{logoutId}/confirm", null));
        Assert.Equal($"{SignedOut}?state=after", answered.GetProperty("redirectUrl").GetString());
    }

    [Fact]
    public async Task SignOut_WithoutSession_ToWhatAuthCenterAnswersFor_GoesStraight()
    {
        var own = await CreateInternalClientAsync(On);
        await ReturnToAsync(own, SignedOut);
        var app = await RegisterExternalAsync(On);
        await SetProductionAsync(app);
        await SetDomainsAsync(app, OrganizationDomainState.Verified, "example.test");
        using var browser = BrowserOf(On);

        Assert.Equal($"{SignedOut}?state=after", await LogoutAsync(browser, own));
        Assert.Equal($"{SignedOut}?state=after", await LogoutAsync(browser, app));
        Assert.Equal("/login?signed_out=1", await LogoutAsync(browser, await RegisterExternalAsync(On), returns: false));

        await SetDomainsAsync(app, OrganizationDomainState.Lost, "example.test");
        Assert.StartsWith("/logout?logout_id=", await LogoutAsync(browser, app));
    }

    [Fact]
    public async Task SignOut_WithSession_NamesItToo()
    {
        var app = await RegisterExternalAsync(On);
        using var browser = await SignedInAsync(await CreatePersonAsync(On), app);

        var there = await LogoutAsync(browser, app);
        var nowhere = await LogoutAsync(browser, app, returns: false);

        Assert.Equal(Host, (await PendingLogoutAsync(browser, there)).GetProperty("uncheckedHost").GetString());
        Assert.Equal(JsonValueKind.Null, (await PendingLogoutAsync(browser, nowhere)).GetProperty("uncheckedHost").ValueKind);
    }

    // --- Errors of /oauth/authorize ----------------------------------------------------------------

    [Theory]
    [InlineData("admin", null, "invalid_scope")]
    [InlineData("openid", "none", "login_required")]
    public async Task AuthorizeError_NamesWhereItGoes(string scope, string? prompt, string error)
    {
        var app = await RegisterExternalAsync(On);
        using var browser = BrowserOf(On);

        var location = await OpenAsync(browser, app, scope, prompt);

        var id = IdOf(location);
        // Reading it, as many times as the page is loaded, does not spend it.
        foreach (var _ in new[] { 1, 2 })
        {
            using var response = await browser.GetAsync($"/oauth/authorize/pending/{id}");
            Assert.True(response.Headers.CacheControl!.NoStore);
            var pending = await DataAsync(response);
            Assert.Equal(["applicationName", "host"], pending.EnumerateObject().Select(item => item.Name).Order());
            Assert.Equal(Host, pending.GetProperty("host").GetString());
            Assert.StartsWith("App ", pending.GetProperty("applicationName").GetString());
        }
        using var delivered = await browser.GetAsync($"/oauth/authorize/response/{id}");
        var answer = Answer(delivered.Headers.Location!.OriginalString);
        Assert.Equal((error, "state"), (answer["error"].ToString(), answer["state"].ToString()));
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"/oauth/authorize/pending/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"/oauth/authorize/response/{id}")).StatusCode);
    }

    [Theory]
    [InlineData("text/html", "iframe")]
    [InlineData("text/html", "frame")]
    [InlineData("text/html", "embed")]
    [InlineData("application/json", "empty")]
    [InlineData(null, null)]
    public async Task AuthorizeError_OutsideAWholePage_IsAnsweredAtOnce(string? accept, string? destination)
    {
        var app = await RegisterExternalAsync(On);
        using var browser = BrowserOf(On);

        var location = await OpenAsync(browser, app, "openid", "none", accept, destination);

        Assert.Equal("login_required", Answer(location)["error"]);
    }

    [Fact]
    public async Task AuthorizeError_ToWhatAuthCenterAnswersFor_IsAnsweredAtOnce()
    {
        var app = await RegisterExternalAsync(On);
        await SetProductionAsync(app);
        await SetDomainsAsync(app, OrganizationDomainState.Verified, "example.test");
        using var browser = BrowserOf(On);

        Assert.Equal("login_required", Answer(await OpenAsync(browser, await CreateInternalClientAsync(On), "openid", "none"))["error"]);
        Assert.Equal("login_required", Answer(await OpenAsync(browser, app, "openid", "none"))["error"]);

        await SetDomainsAsync(app, OrganizationDomainState.Lost, "example.test");
        IdOf(await OpenAsync(browser, app, "openid", "none"));
    }

    [Fact]
    public async Task ACode_IsDeliveredAtOnce()
    {
        var app = await RegisterExternalAsync(On);
        using var browser = await SignedInAsync(await CreatePersonAsync(On), app);
        await EnterAndExchangeAsync(browser, app);

        Assert.True(Answer(await OpenAsync(browser, app, "openid profile email offline_access")).ContainsKey("code"));
    }

    [Fact]
    public async Task PendingDestination_IsOfOneBrowser()
    {
        var app = await RegisterExternalAsync(On);
        using var browser = BrowserOf(On);
        using var another = BrowserOf(On);
        await OpenAsync(another, app, "admin");
        var id = IdOf(await OpenAsync(browser, app, "admin"));

        using var refused = await another.GetAsync($"/oauth/authorize/pending/{id}");

        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/oauth/authorize/pending/unknown")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync($"/oauth/authorize/pending/{id}")).StatusCode);

        // Nor does another browser spend it.
        Assert.Equal(HttpStatusCode.NotFound, (await another.GetAsync($"/oauth/authorize/response/{id}")).StatusCode);
        using var delivered = await browser.GetAsync($"/oauth/authorize/response/{id}");
        Assert.Equal(HttpStatusCode.Redirect, delivered.StatusCode);
        Assert.StartsWith(RedirectUri, delivered.Headers.Location?.OriginalString, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"/oauth/authorize/response/{id}")).StatusCode);
    }

    // --- Steps -------------------------------------------------------------------------------------

    /// <summary>Where a link to the authorization endpoint leads, in a browser that goes to it unless told otherwise.</summary>
    private static async Task<string> OpenAsync(HttpClient browser, ExternalApp app, string scope, string? prompt = null, string? accept = "text/html", string? destination = "document")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, QueryHelpers.AddQueryString("/oauth/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code", ["client_id"] = app.ClientId, ["redirect_uri"] = RedirectUri, ["scope"] = scope, ["state"] = "state", ["nonce"] = "nonce",
            ["code_challenge"] = new string('a', 43), ["code_challenge_method"] = "S256", ["prompt"] = prompt
        }));
        if (accept is not null)
            request.Headers.Add("Accept", accept);
        if (destination is not null)
            request.Headers.Add("Sec-Fetch-Dest", destination);
        using var response = await browser.SendAsync(request);
        Assert.True(response.StatusCode == HttpStatusCode.Redirect, await response.Content.ReadAsStringAsync());
        return response.Headers.Location!.OriginalString;
    }

    private static string IdOf(string location)
    {
        Assert.StartsWith("/continuar?id=", location);
        return location[(location.IndexOf('=') + 1)..];
    }

    private static async Task<string> LogoutAsync(HttpClient browser, ExternalApp app, JsonElement? tokens = null, bool returns = true)
    {
        using var response = await browser.GetAsync(QueryHelpers.AddQueryString("/oauth/logout", new Dictionary<string, string?>
        {
            ["client_id"] = app.ClientId, ["id_token_hint"] = tokens?.GetProperty("id_token").GetString(),
            ["post_logout_redirect_uri"] = returns ? SignedOut : null, ["state"] = returns ? "after" : null
        }));
        Assert.True(response.StatusCode == HttpStatusCode.Redirect, await response.Content.ReadAsStringAsync());
        return response.Headers.Location!.OriginalString;
    }

    private static async Task<JsonElement> PendingLogoutAsync(HttpClient browser, string location) =>
        await DataAsync(await browser.GetAsync($"/oauth/logout/{location[(location.IndexOf('=') + 1)..]}"));

    private static Task ReturnToAsync(ExternalApp app, string address) => InDatabaseAsync(app.Host, async db =>
    {
        db.OAuthClients.Single(item => item.ClientId == app.ClientId).PostLogoutRedirectUrisJson = JsonSerializer.Serialize(new[] { address });
        return await db.SaveChangesAsync();
    });
}

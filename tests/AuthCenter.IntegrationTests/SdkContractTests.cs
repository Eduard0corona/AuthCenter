using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Client;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Contracts.Responses;
using AuthCenter.Contracts.Responses.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// AuthCenter hosted at an HTTPS authority whose issuer equals its public origin, so the real SDK
/// (OpenID Connect handler, JWT bearer, back-channel HTTP) can run against it end to end.
/// </summary>
public class HttpsAuthCenterFactory : AuthCenterWebApplicationFactory
{
    public const string Authority = "https://authcenter.test";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Issuer"] = Authority,
            ["Oidc:PublicOrigin"] = Authority
        }));
    }

    public HttpClient CreateAuthCenterClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri(Authority),
        AllowAutoRedirect = false
    });
}

/// <summary>
/// Contract tests that run the shipped AuthCenter.Client SDK against the real server. They exist
/// because unit tests with synthetic claims could not detect contract drift (for example the role
/// claim name) between what AuthCenter issues and what the SDK consumes.
/// </summary>
[Trait("Category", "Conformance")]
public sealed class SdkContractTests : IClassFixture<HttpsAuthCenterFactory>
{
    private const string BffOrigin = "https://bff.test";
    private readonly HttpsAuthCenterFactory _factory;

    public SdkContractTests(HttpsAuthCenterFactory factory) => _factory = factory;

    [Fact]
    public async Task Discovery_AdvertisesTheContractTheSdkRelyOn()
    {
        using var client = _factory.CreateAuthCenterClient();
        using var discovery = JsonDocument.Parse(await client.GetStringAsync("/.well-known/openid-configuration"));
        var root = discovery.RootElement;

        Assert.Equal(HttpsAuthCenterFactory.Authority, root.GetProperty("issuer").GetString());
        Assert.StartsWith(HttpsAuthCenterFactory.Authority, root.GetProperty("jwks_uri").GetString());
        Assert.Contains("role", root.GetProperty("claims_supported").EnumerateArray().Select(item => item.GetString()));
        Assert.False(root.GetProperty("request_uri_parameter_supported").GetBoolean());
        Assert.Contains("S256", root.GetProperty("code_challenge_methods_supported").EnumerateArray().Select(item => item.GetString()));
    }

    [Fact]
    public async Task Bff_SignsIn_ExposesRolesAndPermissions_RefreshesAndSignsOut()
    {
        using var admin = await CreateAdminClientAsync();
        var (clientId, secret) = await RegisterClientAsync(admin, $"{BffOrigin}/signin-authcenter", ["openid", "profile", "email", "offline_access"], ["authorization_code", "refresh_token"]);
        var logs = new List<string>();
        await using var bff = await StartBffAsync(clientId, secret, logs);
        using var browser = new HttpClient(new CookieContainerHandler(new CookieContainer()) { InnerHandler = bff.GetTestServer().CreateHandler() })
        {
            BaseAddress = new Uri(BffOrigin)
        };

        var callback = await SignInThroughBffAsync(browser, admin, "/auth/login?return_url=%2Fwhoami");

        Assert.True(callback.StatusCode == HttpStatusCode.Redirect, string.Join(Environment.NewLine, logs));
        Assert.Equal("/whoami", callback.Headers.Location!.OriginalString);

        var session = await browser.GetAsync("/auth/session");
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        using var sessionJson = JsonDocument.Parse(await session.Content.ReadAsStringAsync());
        var user = sessionJson.RootElement.GetProperty("user");
        Assert.Contains(DomainConstants.Roles.SuperAdmin, user.GetProperty("roles").EnumerateArray().Select(item => item.GetString()));
        Assert.Contains(DomainConstants.Permissions.UsersRead, user.GetProperty("permissions").EnumerateArray().Select(item => item.GetString()));
        var csrf = sessionJson.RootElement.GetProperty("csrfToken").GetString()!;

        using var whoami = JsonDocument.Parse(await browser.GetStringAsync("/whoami"));
        Assert.True(whoami.RootElement.GetProperty("isInRole").GetBoolean());
        Assert.True(whoami.RootElement.GetProperty("hasPermission").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.GetAsync("/api/orders")).StatusCode);

        using var refresh = new HttpRequestMessage(HttpMethod.Post, "/auth/refresh");
        refresh.Headers.Add(AuthCenterBffDefaults.AntiforgeryHeaderName, csrf);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.SendAsync(refresh)).StatusCode);
        using var afterRefresh = JsonDocument.Parse(await browser.GetStringAsync("/whoami"));
        Assert.True(afterRefresh.RootElement.GetProperty("isInRole").GetBoolean());

        using var logout = new HttpRequestMessage(HttpMethod.Post, "/auth/logout");
        logout.Headers.Add(AuthCenterBffDefaults.AntiforgeryHeaderName, csrf);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.SendAsync(logout)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/auth/session")).StatusCode);
    }

    // A script cannot follow a redirect to another site, so it needs the status code; a page does follow it.
    [Fact]
    public async Task Bff_WithoutASession_AnswersScriptsWithAStatusCodeAndSendsPagesToSignIn()
    {
        using var admin = await CreateAdminClientAsync();
        var (clientId, secret) = await RegisterClientAsync(admin, $"{BffOrigin}/signin-authcenter", ["openid", "profile", "email", "offline_access"], ["authorization_code", "refresh_token"]);
        await using var bff = await StartBffAsync(clientId, secret, []);
        using var browser = bff.GetTestClient();

        using var script = await browser.GetAsync("/api/orders");
        Assert.Equal(HttpStatusCode.Unauthorized, script.StatusCode);
        Assert.False(script.Headers.Contains("Set-Cookie"));

        using var page = await browser.GetAsync("/orders");
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        Assert.StartsWith($"{HttpsAuthCenterFactory.Authority}/oauth/authorize?", page.Headers.Location?.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bff_RejectsExternalReturnUrls()
    {
        using var admin = await CreateAdminClientAsync();
        var (clientId, secret) = await RegisterClientAsync(admin, $"{BffOrigin}/signin-authcenter", ["openid", "profile", "email", "offline_access"], ["authorization_code", "refresh_token"]);
        var logs = new List<string>();
        await using var bff = await StartBffAsync(clientId, secret, logs);
        using var browser = new HttpClient(new CookieContainerHandler(new CookieContainer()) { InnerHandler = bff.GetTestServer().CreateHandler() })
        {
            BaseAddress = new Uri(BffOrigin)
        };

        var callback = await SignInThroughBffAsync(browser, admin, "/auth/login?return_url=https%3A%2F%2Fevil.example%2F");

        Assert.True(callback.Headers.Location?.OriginalString == "/", $"{callback.Headers.Location}{Environment.NewLine}{string.Join(Environment.NewLine, logs)}");
    }

    [Fact]
    public async Task Bff_ForwardsWellFormedSingleSignOnParameters()
    {
        using var admin = await CreateAdminClientAsync();
        var (clientId, secret) = await RegisterClientAsync(admin, $"{BffOrigin}/signin-authcenter", ["openid", "profile", "email", "offline_access"], ["authorization_code", "refresh_token"]);
        await using var bff = await StartBffAsync(clientId, secret, []);
        using var browser = new HttpClient(new CookieContainerHandler(new CookieContainer()) { InnerHandler = bff.GetTestServer().CreateHandler() })
        {
            BaseAddress = new Uri(BffOrigin)
        };

        var provider = Guid.NewGuid();
        var accepted = QueryHelpers.ParseQuery((await browser.GetAsync(
            $"/auth/login?prompt=login&max_age=0&login_hint=ana%40example.com&acr_values=urn%3Aauthcenter%3Aacr%3Amfa&idp={provider}&domain_hint=Contoso.COM")).Headers.Location!.Query);
        var rejected = QueryHelpers.ParseQuery((await browser.GetAsync(
            "/auth/login?prompt=none%20login&max_age=-1&login_hint=ev%0Ail&acr_values=%3Cscript%3E&idp=not-a-provider&domain_hint=bad%20domain")).Headers.Location!.Query);

        Assert.Equal("login", accepted["prompt"].ToString());
        Assert.Equal("0", accepted["max_age"].ToString());
        Assert.Equal("ana@example.com", accepted["login_hint"].ToString());
        Assert.Equal(DomainConstants.AuthenticationContextClasses.MultiFactor, accepted["acr_values"].ToString());
        Assert.Equal(provider.ToString(), accepted["idp"].ToString());
        Assert.Equal("contoso.com", accepted["domain_hint"].ToString());
        foreach (var parameter in new[] { "prompt", "max_age", "login_hint", "acr_values", "idp", "domain_hint" })
            Assert.False(rejected.ContainsKey(parameter), parameter);
    }

    [Fact]
    public async Task Bff_SilentSignInWithoutSession_ReportsLoginRequiredToTheApplication()
    {
        using var admin = await CreateAdminClientAsync();
        var (clientId, secret) = await RegisterClientAsync(admin, $"{BffOrigin}/signin-authcenter", ["openid", "profile", "email", "offline_access"], ["authorization_code", "refresh_token"]);
        await using var bff = await StartBffAsync(clientId, secret, []);
        using var browser = new HttpClient(new CookieContainerHandler(new CookieContainer()) { InnerHandler = bff.GetTestServer().CreateHandler() })
        {
            BaseAddress = new Uri(BffOrigin)
        };

        var login = await browser.GetAsync("/auth/login?prompt=none&return_url=%2Fwhoami");
        using var authCenter = _factory.CreateAuthCenterClient();
        var authorize = await authCenter.GetAsync(login.Headers.Location!);
        var callback = await DeliverAuthorizationResponseAsync(browser, authorize);

        Assert.Equal("/auth/error?error=login_required", callback.Headers.Location!.OriginalString);
        var failure = await browser.GetAsync(callback.Headers.Location);
        Assert.Equal(HttpStatusCode.Unauthorized, failure.StatusCode);
        using var problem = JsonDocument.Parse(await failure.Content.ReadAsStringAsync());
        Assert.Equal("login_required", problem.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Bff_GlobalLogout_SignsOutAtAuthCenterAndComesBack()
    {
        using var admin = await CreateAdminClientAsync();
        var (clientId, secret) = await RegisterClientAsync(admin, $"{BffOrigin}/signin-authcenter", ["openid", "profile", "email", "offline_access"], ["authorization_code", "refresh_token"]);
        await using var bff = await StartBffAsync(clientId, secret, []);
        using var browser = new HttpClient(new CookieContainerHandler(new CookieContainer()) { InnerHandler = bff.GetTestServer().CreateHandler() })
        {
            BaseAddress = new Uri(BffOrigin)
        };
        await SignInThroughBffAsync(browser, admin, "/auth/login");
        using var session = JsonDocument.Parse(await browser.GetStringAsync("/auth/session"));
        var logoutUrl = session.RootElement.GetProperty("logoutUrl").GetString()!;
        Assert.StartsWith("/auth/logout?sid=", logoutUrl, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.GetAsync("/auth/logout?sid=another-session")).StatusCode);

        var logout = await browser.GetAsync(logoutUrl);
        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        var endSession = logout.Headers.Location!;
        Assert.Equal($"{HttpsAuthCenterFactory.Authority}/oauth/logout", endSession.GetLeftPart(UriPartial.Path));
        var parameters = QueryHelpers.ParseQuery(endSession.Query);
        Assert.False(string.IsNullOrEmpty(parameters["id_token_hint"].ToString()));
        Assert.Equal($"{BffOrigin}/signout-callback-authcenter", parameters["post_logout_redirect_uri"].ToString());

        using var authCenter = _factory.CreateAuthCenterClient();
        var endSessionResponse = await authCenter.GetAsync(endSession);
        Assert.Equal(HttpStatusCode.Redirect, endSessionResponse.StatusCode);
        Assert.StartsWith($"{BffOrigin}/signout-callback-authcenter?state=", endSessionResponse.Headers.Location!.OriginalString, StringComparison.Ordinal);
        var signedOut = await browser.GetAsync(endSessionResponse.Headers.Location);

        Assert.Equal(HttpStatusCode.Redirect, signedOut.StatusCode);
        Assert.Equal("/", signedOut.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/auth/session")).StatusCode);
    }

    [Fact]
    public async Task Bff_BackchannelLogout_EndsTheLocalSession_AndRejectsReplaysAndOtherTokens()
    {
        using var admin = await CreateAdminClientAsync();
        var (clientId, secret) = await RegisterClientAsync(admin, $"{BffOrigin}/signin-authcenter", ["openid", "profile", "email", "offline_access"], ["authorization_code", "refresh_token"]);
        await using var bff = await StartBffAsync(clientId, secret, []);
        using var browser = new HttpClient(new CookieContainerHandler(new CookieContainer()) { InnerHandler = bff.GetTestServer().CreateHandler() })
        {
            BaseAddress = new Uri(BffOrigin)
        };
        await SignInThroughBffAsync(browser, admin, "/auth/login");
        using var session = JsonDocument.Parse(await browser.GetStringAsync("/auth/session"));
        var sessionId = Guid.Parse(QueryHelpers.ParseQuery(new Uri(new Uri(BffOrigin), session.RootElement.GetProperty("logoutUrl").GetString()).Query)["sid"].ToString());
        var userId = Guid.Parse(session.RootElement.GetProperty("user").GetProperty("subject").GetString()!);
        await using var scope = _factory.Services.CreateAsyncScope();
        var tokens = scope.ServiceProvider.GetRequiredService<AuthCenter.Application.Interfaces.ITokenService>();
        using var backchannel = bff.GetTestServer().CreateClient();

        Task<HttpResponseMessage> PostAsync(string token) =>
            backchannel.PostAsync("/auth/backchannel-logout", new FormUrlEncodedContent(new Dictionary<string, string> { ["logout_token"] = token }));

        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(tokens.GenerateLogoutToken("another-client", userId, sessionId))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("not-a-token")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/auth/session")).StatusCode);

        var logoutToken = tokens.GenerateLogoutToken(clientId, userId, sessionId);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(logoutToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/auth/session")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(logoutToken)).StatusCode);
    }

    // AuthCenter keeps the sid while its session goes on, so a notice must not refuse what comes after it.
    [Fact]
    public async Task Bff_BackchannelLogout_AcceptsALaterSignInOfTheSameAuthCenterSession()
    {
        using var admin = await CreateAdminClientAsync();
        var (clientId, secret) = await RegisterClientAsync(admin, $"{BffOrigin}/signin-authcenter", ["openid", "profile", "email", "offline_access"], ["authorization_code", "refresh_token"]);
        await using var bff = await StartBffAsync(clientId, secret, []);
        using var browser = CreateBffBrowser(bff);
        using var otherBrowser = CreateBffBrowser(bff);
        await SignInThroughBffAsync(browser, admin, "/auth/login");
        await SignInThroughBffAsync(otherBrowser, admin, "/auth/login");
        var (userId, sessionId, _) = await ReadBffSessionAsync(browser);
        Assert.Equal(sessionId, (await ReadBffSessionAsync(otherBrowser)).SessionId);

        await using var scope = _factory.Services.CreateAsyncScope();
        var tokens = scope.ServiceProvider.GetRequiredService<ITokenService>();
        await DeliverLogoutTokenAsync(bff, tokens.GenerateLogoutToken(clientId, userId, sessionId));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/auth/session")).StatusCode);

        await NextSecondAsync();
        Assert.Equal(HttpStatusCode.Redirect, (await SignInThroughBffAsync(browser, admin, "/auth/login")).StatusCode);
        Assert.Equal(sessionId, (await ReadBffSessionAsync(browser)).SessionId);

        // The new sign-in does not bring back a session that was open before the notice.
        Assert.Equal(HttpStatusCode.Unauthorized, (await otherBrowser.GetAsync("/auth/session")).StatusCode);

        // Another notice for the same sid ends the new session too.
        await DeliverLogoutTokenAsync(bff, tokens.GenerateLogoutToken(clientId, userId, sessionId));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/auth/session")).StatusCode);
    }

    // Approving a request ends the application's grants, not the person's AuthCenter session.
    [Fact]
    public async Task Bff_AfterARoleIsApproved_ThePersonSignsInAgainWithTheNewRole()
    {
        using var admin = await CreateAdminClientAsync();
        var suffix = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var application = await ReadDataAsync(await admin.PostAsJsonAsync("/api/applications", new { Code = $"SDKAPP{suffix}", Name = $"SDK app {suffix}", RegistrationMode = "Closed" }));
        var applicationId = application.GetProperty("id").GetGuid();
        var roleName = $"SDK_APPROVED_{suffix}";
        var (email, password, roleId) = await CreatePersonAndRoleAsync(applicationId, roleName);
        await ReadDataAsync(await admin.PutAsJsonAsync($"/api/governance/applications/{applicationId}", new { AccessRequestsEnabled = true, OwnerUserIds = Array.Empty<Guid>(), Version = 0 }));
        var (clientId, secret) = await RegisterClientAsync(admin, $"{BffOrigin}/signin-authcenter", ["openid", "profile", "email", "offline_access"], ["authorization_code", "refresh_token"], applicationId);
        await using var bff = await StartBffAsync(clientId, secret, []);
        using var browser = CreateBffBrowser(bff);
        using var authCenter = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(HttpsAuthCenterFactory.Authority), AllowAutoRedirect = false, HandleCookies = true });
        var login = new LoginRequest { Email = email, Password = password, ApplicationCode = DomainConstants.SystemCodes.AuthCenter };
        await ReadDataAsync(await authCenter.PostAsJsonAsync("/ui-api/session/login", login));

        await SignInSilentlyAsync(browser, authCenter);
        var before = await ReadBffSessionAsync(browser);
        Assert.DoesNotContain(roleName, before.Roles);

        using var person = _factory.CreateAuthCenterClient();
        var auth = await ReadDataAsync(await person.PostAsJsonAsync("/api/auth/login", login));
        person.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.GetProperty("accessToken").GetString());
        var request = await ReadDataAsync(await person.PostAsJsonAsync("/api/auth/access-requests", new { ApplicationSystemId = applicationId, RoleId = roleId, Justification = "SDK contract" }));
        await ReadDataAsync(await admin.PostAsJsonAsync($"/api/governance/access-requests/{request.GetProperty("id").GetGuid()}/approve", new { }));

        await DeliverQueuedLogoutsAsync(bff, clientId, before.SessionId);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/auth/session")).StatusCode);

        await NextSecondAsync();
        await SignInSilentlyAsync(browser, authCenter);
        var after = await ReadBffSessionAsync(browser);
        Assert.Equal(before.SessionId, after.SessionId);
        Assert.Contains(roleName, after.Roles);
    }

    [Fact]
    public async Task Bff_WithAResource_CallsTheApiWithTheApisAudienceAndPermissions()
    {
        using var admin = await CreateAdminClientAsync();
        var api = await CreateOrdersApiAsync(admin);
        var (clientId, secret) = await RegisterClientAsync(admin, $"{BffOrigin}/signin-authcenter", ["openid", "profile", "email", "offline_access", api.ReadScope], ["authorization_code", "refresh_token"]);
        var logs = new List<string>();
        await using var bff = await StartBffAsync(clientId, secret, logs, api.Identifier, ["openid", "profile", "email", "offline_access", api.ReadScope]);
        using var browser = new HttpClient(new CookieContainerHandler(new CookieContainer()) { InnerHandler = bff.GetTestServer().CreateHandler() })
        {
            BaseAddress = new Uri(BffOrigin)
        };

        var callback = await SignInThroughBffAsync(browser, admin, "/auth/login");
        Assert.True(callback.StatusCode == HttpStatusCode.Redirect, string.Join(Environment.NewLine, logs));
        using var session = JsonDocument.Parse(await browser.GetStringAsync("/auth/session"));
        Assert.Contains(api.Permission, session.RootElement.GetProperty("user").GetProperty("permissions").EnumerateArray().Select(item => item.GetString()));
        var accessToken = await browser.GetStringAsync("/api-token");

        await using var orders = await StartOrdersApiAsync(api.Identifier, api.ReadScope, api.Permission);
        using var ordersClient = orders.GetTestServer().CreateClient();
        ordersClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        Assert.Equal(HttpStatusCode.OK, (await ordersClient.GetAsync("/orders")).StatusCode);

        // The API's own client inspects the token it received and exchanges it for another API.
        var apiClient = CreateSdkClient(api.ApiClientId, api.ApiClientSecret, []);
        var introspection = await apiClient.IntrospectAsync(accessToken);
        Assert.True(introspection.Active);
        Assert.Contains(api.Identifier, introspection.Audience!);
        var exchanged = await apiClient.ExchangeTokenAsync(accessToken, api.ShippingIdentifier);
        Assert.Equal("urn:ietf:params:oauth:token-type:access_token", exchanged.IssuedTokenType);
        Assert.Equal(api.ShippingIdentifier, Assert.Single(new JwtSecurityTokenHandler().ReadJwtToken(exchanged.AccessToken).Audiences));

        // A machine token for the API through the SDK.
        var machine = await apiClient.ClientCredentialsForResourceAsync(api.Identifier, [api.ReadScope]);
        Assert.Equal(api.Identifier, Assert.Single(new JwtSecurityTokenHandler().ReadJwtToken(machine.AccessToken).Audiences));
    }

    [Fact]
    public async Task ResourceApi_ValidatesTypeAudienceRolesPermissionsAndScopes()
    {
        using var admin = await CreateAdminClientAsync();
        const string redirect = "https://web.test/callback";
        var (clientId, secret) = await RegisterClientAsync(admin, redirect, ["openid", "profile", "email", "offline_access"], ["authorization_code", "refresh_token"]);
        var sdk = CreateSdkClient(clientId, secret, ["openid", "profile", "email", "offline_access"]);
        var tokens = await AuthorizeWithSdkAsync(sdk, admin, redirect);

        await using var api = await StartApiAsync(clientId);
        using var apiClient = api.GetTestServer().CreateClient();
        apiClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await apiClient.GetAsync("/role")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await apiClient.GetAsync("/permission")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await apiClient.GetAsync("/scope")).StatusCode);

        // An ID token carries the same issuer, audience and algorithm but must not work as a bearer token.
        apiClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.IdToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await apiClient.GetAsync("/role")).StatusCode);

        await using var otherApi = await StartApiAsync("another-api");
        using var otherClient = otherApi.GetTestServer().CreateClient();
        otherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await otherClient.GetAsync("/role")).StatusCode);
    }

    [Fact]
    public async Task LowLevelClient_RefreshRotatesAndRevocationEndsTheFamily()
    {
        using var admin = await CreateAdminClientAsync();
        const string redirect = "https://worker.test/callback";
        var (clientId, secret) = await RegisterClientAsync(admin, redirect, ["openid", "offline_access"], ["authorization_code", "refresh_token"]);
        var sdk = CreateSdkClient(clientId, secret, ["openid", "offline_access"]);
        var tokens = await AuthorizeWithSdkAsync(sdk, admin, redirect);

        var refreshed = await sdk.RefreshAsync(tokens.RefreshToken!);
        Assert.NotEqual(tokens.RefreshToken, refreshed.RefreshToken);
        Assert.Null(JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(refreshed)).GetProperty("id_token").GetString());

        await sdk.RevokeAsync(refreshed.RefreshToken!);
        await Assert.ThrowsAsync<HttpRequestException>(() => sdk.RefreshAsync(refreshed.RefreshToken!));
    }

    [Fact]
    public async Task LowLevelClient_UsesDiscovery_ForUserInfoAndLogout()
    {
        using var admin = await CreateAdminClientAsync();
        const string redirect = "https://discovery.test/callback";
        var (clientId, secret) = await RegisterClientAsync(admin, redirect, ["openid", "profile", "email"], ["authorization_code"]);
        var sdk = CreateSdkClient(clientId, secret, ["openid", "profile", "email"]);

        var discovery = await sdk.GetDiscoveryDocumentAsync();
        Assert.Equal(HttpsAuthCenterFactory.Authority, discovery.Issuer.TrimEnd('/'));
        Assert.Equal($"{HttpsAuthCenterFactory.Authority}/oauth/userinfo", discovery.UserInfoEndpoint);
        var authorize = await sdk.BuildAuthorizationUriAsync(new Uri(redirect), "state-value", "nonce-value", AuthCenterClient.CreatePkce(), domainHint: "contoso.com");
        Assert.Equal($"{HttpsAuthCenterFactory.Authority}/oauth/authorize", authorize.GetLeftPart(UriPartial.Path));
        Assert.Equal("contoso.com", QueryHelpers.ParseQuery(authorize.Query)["domain_hint"].ToString());

        var tokens = await AuthorizeWithSdkAsync(sdk, admin, redirect);
        var userInfo = await sdk.GetUserInfoAsync(tokens.AccessToken);
        Assert.Equal(AuthCenterWebApplicationFactory.AdminEmail, userInfo.GetProperty("email").GetString());

        var logout = await sdk.BuildEndSessionUriAsync(tokens.IdToken, state: "after-logout");
        Assert.Equal($"{HttpsAuthCenterFactory.Authority}/oauth/logout", logout.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(logout.Query);
        Assert.Equal(tokens.IdToken, query["id_token_hint"].ToString());
        Assert.Equal(clientId, query["client_id"].ToString());
    }

    [Fact]
    public async Task ClientCredentials_WithoutExplicitScopes_ReceivesTheClientsMachineScopes()
    {
        using var admin = await CreateAdminClientAsync();
        var (clientId, secret) = await RegisterClientAsync(admin, null, ["email"], ["client_credentials"]);
        var sdk = CreateSdkClient(clientId, secret, []);

        var token = await sdk.ClientCredentialsAsync();

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token.AccessToken);
        Assert.Equal(clientId, jwt.Claims.Single(claim => claim.Type == "client_id").Value);
        Assert.Equal("email", jwt.Claims.Single(claim => claim.Type == "scope").Value);
        Assert.DoesNotContain(jwt.Claims, claim => claim.Type == JwtRegisteredClaimNames.Sub);
    }

    private static HttpClient CreateBffBrowser(WebApplication bff) =>
        new(new CookieContainerHandler(new CookieContainer()) { InnerHandler = bff.GetTestServer().CreateHandler() }) { BaseAddress = new Uri(BffOrigin) };

    private static async Task<(Guid UserId, Guid SessionId, IReadOnlyList<string?> Roles)> ReadBffSessionAsync(HttpClient browser)
    {
        var response = await browser.GetAsync("/auth/session");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var user = json.RootElement.GetProperty("user");
        var logoutUrl = new Uri(new Uri(BffOrigin), json.RootElement.GetProperty("logoutUrl").GetString());
        return (
            Guid.Parse(user.GetProperty("subject").GetString()!),
            Guid.Parse(QueryHelpers.ParseQuery(logoutUrl.Query)["sid"].ToString()),
            user.GetProperty("roles").EnumerateArray().Select(item => item.GetString()).ToList());
    }

    /// <summary>A sign-in that the browser's AuthCenter session answers without showing the login.</summary>
    private static async Task SignInSilentlyAsync(HttpClient browser, HttpClient authCenter)
    {
        var login = await browser.GetAsync("/auth/login");
        var callback = await DeliverAuthorizationResponseAsync(browser, await authCenter.GetAsync(login.Headers.Location!));
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/", callback.Headers.Location!.OriginalString);
    }

    /// <summary>Sends the notices AuthCenter queued, as its outbox dispatcher does on a relational database.</summary>
    private async Task DeliverQueuedLogoutsAsync(WebApplication bff, string clientId, Guid sessionId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var queue = scope.ServiceProvider.GetRequiredService<BackchannelLogoutQueue>();
        var tokens = scope.ServiceProvider.GetRequiredService<ITokenService>();
        var messages = await scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>().OutboxMessages.AsNoTracking()
            .Where(message => message.Type == BackchannelLogoutQueue.MessageType).ToListAsync();
        var notice = Assert.Single(messages.Select(queue.Read), payload => payload.ClientId == clientId);
        Assert.Equal(sessionId, notice.SessionId);
        await DeliverLogoutTokenAsync(bff, tokens.GenerateLogoutToken(notice.ClientId, notice.UserId, notice.SessionId));
    }

    private static async Task DeliverLogoutTokenAsync(WebApplication bff, string token)
    {
        using var backchannel = bff.GetTestServer().CreateClient();
        var response = await backchannel.PostAsync("/auth/backchannel-logout", new FormUrlEncodedContent(new Dictionary<string, string> { ["logout_token"] = token }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>A cookie session keeps the second it was issued in, so one from the second of a notice counts as earlier.</summary>
    private static Task NextSecondAsync() => Task.Delay(1050 - DateTime.UtcNow.Millisecond);

    private static async Task<JsonElement> ReadDataAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("data").Clone();
    }

    /// <summary>A person with access to AuthCenter and to the application, and a role there that nobody has yet.</summary>
    private async Task<(string Email, string Password, Guid RoleId)> CreatePersonAndRoleAsync(Guid applicationId, string roleName)
    {
        var email = $"sdk-{Guid.NewGuid():N}@example.com";
        var password = TestSecretGenerator.CreatePassword();
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
        var user = new ApplicationUser { Id = Guid.NewGuid(), FullName = "SDK Person", Email = email, UserName = email, EmailConfirmed = true, HasLocalPassword = true, IsActive = true, CreatedAt = DateTime.UtcNow };
        var created = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().CreateAsync(user, password);
        Assert.True(created.Succeeded, string.Join(", ", created.Errors.Select(error => error.Description)));
        foreach (var id in new[] { await AuthCenterApplicationIdAsync(), applicationId })
            db.UserApplicationAccesses.Add(new UserApplicationAccess { Id = Guid.NewGuid(), UserId = user.Id, ApplicationSystemId = id, IsActive = true, CreatedAt = DateTime.UtcNow });
        var role = new ApplicationRole { Id = Guid.NewGuid(), Name = roleName, NormalizedName = roleName, DisplayName = roleName, ApplicationSystemId = applicationId, IsActive = true, CreatedAt = DateTime.UtcNow };
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        return (email, password, role.Id);
    }

    private async Task<HttpResponseMessage> SignInThroughBffAsync(HttpClient browser, HttpClient admin, string loginPath)
    {
        var login = await browser.GetAsync(loginPath);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        using var authCenter = _factory.CreateAuthCenterClient();
        var authorize = await authCenter.GetAsync(login.Headers.Location!);
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var interactionId = QueryHelpers.ParseQuery(authorize.Headers.Location!.Query)["interaction_id"].ToString();
        // The hosted login authenticates the user; the seeded administrator's first-party token plays that role.
        var complete = await admin.PostAsJsonAsync("/oauth/authorize/complete", new { InteractionId = interactionId, Consent = true });
        return await DeliverAuthorizationResponseAsync(browser, complete);
    }

    /// <summary>
    /// Plays the browser's part in delivering an authorization response: follow a query redirect,
    /// or submit the form_post page (the ASP.NET Core OpenID Connect handler asks for form_post).
    /// </summary>
    internal static async Task<HttpResponseMessage> DeliverAuthorizationResponseAsync(HttpClient browser, HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Redirect)
            return await browser.GetAsync(response.Headers.Location!);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("form-action", response.Headers.GetValues("Content-Security-Policy").Single());
        var html = await response.Content.ReadAsStringAsync();
        var action = System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Match(html, "<form method=\"post\" action=\"([^\"]+)\"").Groups[1].Value);
        var fields = System.Text.RegularExpressions.Regex.Matches(html, "<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\">")
            .ToDictionary(match => System.Net.WebUtility.HtmlDecode(match.Groups[1].Value), match => System.Net.WebUtility.HtmlDecode(match.Groups[2].Value));
        return await browser.PostAsync(action, new FormUrlEncodedContent(fields));
    }

    private async Task<OAuthTokenSet> AuthorizeWithSdkAsync(AuthCenterClient sdk, HttpClient admin, string redirect)
    {
        var pkce = AuthCenterClient.CreatePkce();
        using var authCenter = _factory.CreateAuthCenterClient();
        var authorize = await authCenter.GetAsync(sdk.BuildAuthorizationUri(new Uri(redirect), "state-value", "nonce-value", pkce));
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var interactionId = QueryHelpers.ParseQuery(authorize.Headers.Location!.Query)["interaction_id"].ToString();
        var complete = await admin.PostAsJsonAsync("/oauth/authorize/complete", new { InteractionId = interactionId, Consent = true });
        var code = QueryHelpers.ParseQuery(complete.Headers.Location!.Query)["code"].ToString();
        return await sdk.ExchangeCodeAsync(code, new Uri(redirect), pkce.Verifier);
    }

    private AuthCenterClient CreateSdkClient(string clientId, string? secret, IReadOnlyList<string> scopes) => new(
        new HttpClient(_factory.Server.CreateHandler()),
        new AuthCenterClientOptions
        {
            Authority = new Uri(HttpsAuthCenterFactory.Authority),
            ClientId = clientId,
            ClientSecret = secret,
            Scopes = scopes
        });

    private async Task<(string ClientId, string Secret)> RegisterClientAsync(HttpClient admin, string? redirectUri, string[] scopes, string[] grants, Guid? applicationId = null)
    {
        var clientId = $"sdk-{Guid.NewGuid():N}"[..24];
        var bff = redirectUri?.StartsWith(BffOrigin, StringComparison.Ordinal) == true;
        var response = await admin.PostAsJsonAsync("/api/oauth/clients", new
        {
            ApplicationSystemId = applicationId ?? await AuthCenterApplicationIdAsync(),
            ClientId = clientId,
            DisplayName = "SDK contract client",
            ClientType = 0,
            RedirectUris = redirectUri is null ? Array.Empty<string>() : [redirectUri],
            // What a BFF registers for global logout: its signed-out callback and back-channel endpoint.
            PostLogoutRedirectUris = bff ? new[] { $"{BffOrigin}/signout-callback-authcenter" } : Array.Empty<string>(),
            BackchannelLogoutUri = bff ? $"{BffOrigin}/auth/backchannel-logout" : null,
            AllowedScopes = scopes,
            GrantTypes = grants,
            LoginUrl = $"{HttpsAuthCenterFactory.Authority}/login",
            RequirePkce = grants.Contains("authorization_code"),
            AutoConsent = true
        });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        using var json = JsonDocument.Parse(body);
        return (clientId, json.RootElement.GetProperty("data").GetProperty("clientSecret").GetString()!);
    }

    private async Task<WebApplication> StartBffAsync(string clientId, string secret, List<string> logs, string? resource = null, IReadOnlyList<string>? scopes = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer(options => options.BaseAddress = new Uri(BffOrigin));
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new ListLoggerProvider(logs));
        builder.Services.AddAuthCenterBff(new AuthCenterBffOptions
        {
            Authority = new Uri(HttpsAuthCenterFactory.Authority),
            ClientId = clientId,
            ClientSecret = secret,
            Resource = resource,
            Scopes = scopes ?? ["openid", "profile", "email", "offline_access"]
        });
        builder.Services.Configure<OpenIdConnectOptions>(
            AuthCenterBffDefaults.OpenIdConnectScheme,
            options => options.BackchannelHttpHandler = _factory.Server.CreateHandler());
        builder.Services.AddHttpClient<AuthCenterClient>()
            .ConfigurePrimaryHttpMessageHandler(() => _factory.Server.CreateHandler());

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapAuthCenterBff();
        // Test-only: exposes the session's access token so the test can play the downstream API call.
        app.MapGet("/api-token", [Authorize(AuthenticationSchemes = AuthCenterBffDefaults.CookieScheme)] async (HttpContext context, IAuthCenterBffSessionManager sessions) =>
            Results.Text(await sessions.GetAccessTokenAsync(context)));
        app.MapGet("/whoami", [Authorize(AuthenticationSchemes = AuthCenterBffDefaults.CookieScheme)] (HttpContext context) => Results.Ok(new
        {
            isInRole = context.User.IsInRole(DomainConstants.Roles.SuperAdmin),
            hasPermission = context.User.HasAuthCenterPermission(DomainConstants.Permissions.UsersRead)
        }));
        // Test-only: a call and a page that nobody may open, to see how each one is refused.
        app.MapGet("/api/orders", () => "ok").RequireAuthorization(policy => policy.RequireClaim("nobody"));
        app.MapGet("/orders", () => "ok").RequireAuthorization();
        await app.StartAsync();
        return app;
    }

    private async Task<WebApplication> StartApiAsync(string audience)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication().AddAuthCenterJwtBearer(new Uri(HttpsAuthCenterFactory.Authority), audience);
        builder.Services.Configure<JwtBearerOptions>(
            JwtBearerDefaults.AuthenticationScheme,
            options => options.BackchannelHttpHandler = _factory.Server.CreateHandler());
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("role", policy => policy.RequireRole(DomainConstants.Roles.SuperAdmin));
            options.AddPolicy("permission", policy => policy.RequireAuthenticatedUser().RequireAuthCenterPermission(DomainConstants.Permissions.UsersRead));
            options.AddPolicy("scope", policy => policy.RequireAuthenticatedUser().RequireAuthCenterScope("openid"));
        });
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/role", () => "ok").RequireAuthorization("role");
        app.MapGet("/permission", () => "ok").RequireAuthorization("permission");
        app.MapGet("/scope", () => "ok").RequireAuthorization("scope");
        await app.StartAsync();
        return app;
    }

    private sealed record OrdersApi(string Identifier, string ReadScope, string Permission, string ShippingIdentifier, string ApiClientId, string ApiClientSecret);

    /// <summary>
    /// An Orders application with an Orders API and a Shipping API, a permission granted to the
    /// seeded administrator there, and the Orders API's own confidential client.
    /// </summary>
    private async Task<OrdersApi> CreateOrdersApiAsync(HttpClient admin)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var code = "SDKORD" + suffix.ToUpperInvariant();
        var created = await admin.PostAsJsonAsync("/api/applications", new { Code = code, Name = "SDK orders " + code, RegistrationMode = "Closed" });
        using var createdJson = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var applicationId = createdJson.RootElement.GetProperty("data").GetProperty("id").GetGuid();
        var identifier = $"https://orders-{suffix}.sdk.test/api";
        var shipping = $"https://shipping-{suffix}.sdk.test/api";
        var readScope = $"orders{suffix}.read";
        var shippingScope = $"shipping{suffix}.read";
        foreach (var (resource, scope) in new[] { (identifier, readScope), (shipping, shippingScope) })
        {
            var response = await admin.PostAsJsonAsync("/api/api-resources", new { ApplicationSystemId = applicationId, Identifier = resource, DisplayName = resource, Scopes = new[] { new { Name = scope, DisplayName = scope } } });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        var apiClient = await admin.PostAsJsonAsync("/api/oauth/clients", new
        {
            ApplicationSystemId = applicationId,
            ClientId = $"orders-api-{suffix}",
            DisplayName = "Orders API",
            ClientType = 0,
            RedirectUris = Array.Empty<string>(),
            AllowedScopes = new[] { readScope, shippingScope },
            GrantTypes = new[] { "client_credentials", "urn:ietf:params:oauth:grant-type:token-exchange" },
            LoginUrl = $"{HttpsAuthCenterFactory.Authority}/login",
            RequirePkce = false
        });
        var apiClientBody = await apiClient.Content.ReadAsStringAsync();
        Assert.True(apiClient.IsSuccessStatusCode, apiClientBody);
        using var apiClientJson = JsonDocument.Parse(apiClientBody);

        var permission = $"ORDERS_{suffix.ToUpperInvariant()}_READ";
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
            var adminId = await db.Users.Where(user => user.Email == AuthCenterWebApplicationFactory.AdminEmail).Select(user => user.Id).SingleAsync();
            db.UserApplicationAccesses.Add(new AuthCenter.Domain.Entities.UserApplicationAccess { Id = Guid.NewGuid(), UserId = adminId, ApplicationSystemId = applicationId, IsActive = true, CreatedAt = DateTime.UtcNow });
            var entity = new AuthCenter.Domain.Entities.Permission { Id = Guid.NewGuid(), ApplicationSystemId = applicationId, Code = permission, Name = "Read orders", IsActive = true, CreatedAt = DateTime.UtcNow };
            var role = new AuthCenter.Domain.Entities.ApplicationRole { Id = Guid.NewGuid(), Name = $"SDK_ORDERS_{suffix}", NormalizedName = $"SDK_ORDERS_{suffix}".ToUpperInvariant(), DisplayName = "Orders reader", ApplicationSystemId = applicationId, IsActive = true, CreatedAt = DateTime.UtcNow };
            db.Permissions.Add(entity);
            db.Roles.Add(role);
            db.RolePermissions.Add(new AuthCenter.Domain.Entities.RolePermission { RoleId = role.Id, PermissionId = entity.Id, CreatedAt = DateTime.UtcNow });
            db.UserRoles.Add(new Microsoft.AspNetCore.Identity.IdentityUserRole<Guid> { UserId = adminId, RoleId = role.Id });
            await db.SaveChangesAsync();
        }

        return new OrdersApi(identifier, readScope, permission, shipping,
            apiClientJson.RootElement.GetProperty("data").GetProperty("client").GetProperty("clientId").GetString()!,
            apiClientJson.RootElement.GetProperty("data").GetProperty("clientSecret").GetString()!);
    }

    /// <summary>The documented resource-server setup (samples/dotnet-api): audience, scope and permission.</summary>
    private async Task<WebApplication> StartOrdersApiAsync(string audience, string scope, string permission)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication().AddAuthCenterJwtBearer(new Uri(HttpsAuthCenterFactory.Authority), audience);
        builder.Services.Configure<JwtBearerOptions>(
            JwtBearerDefaults.AuthenticationScheme,
            options => options.BackchannelHttpHandler = _factory.Server.CreateHandler());
        builder.Services.AddAuthorization(options => options.AddPolicy("Orders.Read", policy => policy
            .RequireAuthenticatedUser()
            .RequireAuthCenterScope(scope)
            .RequireAuthCenterPermission(permission)));
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/orders", () => "ok").RequireAuthorization("Orders.Read");
        await app.StartAsync();
        return app;
    }

    private async Task<HttpClient> CreateAdminClientAsync()
    {
        var client = _factory.CreateAuthCenterClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Email = AuthCenterWebApplicationFactory.AdminEmail,
            Password = AuthCenterWebApplicationFactory.AdminPassword,
            ApplicationCode = DomainConstants.SystemCodes.AuthCenter
        });
        var auth = (await login.Content.ReadFromJsonAsync<ApiResponse<AuthResponse>>())!.Data!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }

    private async Task<Guid> AuthCenterApplicationIdAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
        return await db.ApplicationSystems
            .Where(application => application.Code == DomainConstants.SystemCodes.AuthCenter)
            .Select(application => application.Id)
            .SingleAsync();
    }

    private sealed class ListLoggerProvider(List<string> sink) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new ListLogger(sink, categoryName);
        public void Dispose() { }

        private sealed class ListLogger(List<string> sink, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (sink) sink.Add($"[{logLevel}] {category}: {formatter(state, exception)} {exception?.Message}");
            }
        }
    }
}

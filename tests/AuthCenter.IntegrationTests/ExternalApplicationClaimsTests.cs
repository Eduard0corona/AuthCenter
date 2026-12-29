using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// An organization does not learn how the person signs in to AuthCenter, nor when they last did, except
/// what its application asked for: the class of acr_values that was satisfied and, with max_age, auth_time.
/// </summary>
public sealed class ExternalApplicationClaimsTests(ApplicationJoinHosts hosts) : IClassFixture<ApplicationJoinHosts>
{
    private const string Scope = "openid profile email offline_access";
    private const string SingleFactor = DomainConstants.AuthenticationContextClasses.SingleFactor;
    private const string MultiFactor = DomainConstants.AuthenticationContextClasses.MultiFactor;
    private const string PhishingResistant = DomainConstants.AuthenticationContextClasses.PhishingResistant;

    private WebApplicationFactory<Program> On => hosts.SwitchedOn;

    [Fact]
    public async Task WithoutAskingForIt_NothingIsTold()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInAsync(person, app);

        var tokens = await EnterAsync(browser, app);

        await AssertToldAsync(app, tokens, authTime: null, acr: null);
        using var api = On.CreateClient();
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.GetProperty("access_token").GetString());
        var info = JsonDocument.Parse(await api.GetStringAsync("/oauth/userinfo")).RootElement;
        Assert.Equal(["email", "email_verified", "name", "sub"], info.EnumerateObject().Select(item => item.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ASecondFactor_IsNotTold()
    {
        var app = await RegisterExternalAsync(On);
        using var browser = await WithSecondFactorAsync(app);

        await AssertToldAsync(app, await EnterAsync(browser, app), authTime: null, acr: null);
    }

    [Fact]
    public async Task WithMaxAge_TheTimeOfTheSignInIsTold_AndNotThePresentOne()
    {
        var app = await RegisterExternalAsync(On);
        var person = await CreatePersonAsync(On);
        using var browser = await SignedInAsync(person, app);
        var signedInAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).AddMinutes(-10);
        await InDatabaseAsync(On, async db =>
        {
            (await db.RefreshTokens.SingleAsync(token => token.UserId == person.Id)).AuthenticatedAt = signedInAt.UtcDateTime;
            return await db.SaveChangesAsync();
        });

        await AssertToldAsync(app, await EnterAsync(browser, app, maxAge: 3600), signedInAt.ToUnixTimeSeconds(), acr: null);
    }

    /// <summary>The person has signed in with a second factor, whatever the application asked for.</summary>
    [Theory]
    [InlineData(SingleFactor, SingleFactor)]
    [InlineData(MultiFactor, MultiFactor)]
    [InlineData($"{SingleFactor} {MultiFactor}", SingleFactor)]
    [InlineData($"{PhishingResistant} {MultiFactor} {SingleFactor}", MultiFactor)]
    [InlineData("urn:example:unknown", null)]
    public async Task WithAcrValues_TheClassThatWasAskedForAndMetIsTold(string asked, string? told)
    {
        var app = await RegisterExternalAsync(On);
        using var browser = await WithSecondFactorAsync(app);

        await AssertToldAsync(app, await EnterAsync(browser, app, asked), authTime: null, told);
    }

    /// <summary>No organization has this grant today; the new token would tell what the first one did.</summary>
    [Fact]
    public async Task ExchangingAToken_TellsNoMoreThanTheTokenDid()
    {
        var app = await RegisterExternalAsync(On);
        using var browser = await WithSecondFactorAsync(app);
        var (api, scope) = ($"https://api.example.test/{Guid.NewGuid():N}", $"api-{Guid.NewGuid():N}");
        await InDatabaseAsync(On, async db =>
        {
            db.ApiResources.Add(new ApiResource
            {
                Id = Guid.NewGuid(), Identifier = api, DisplayName = "Orders", ApplicationSystemId = app.Id, IsActive = true, CreatedAt = DateTime.UtcNow,
                Scopes = [new ApiScope { Id = Guid.NewGuid(), Name = scope, DisplayName = "Read" }]
            });
            var client = await db.OAuthClients.SingleAsync(item => item.ClientId == app.ClientId);
            client.GrantTypesJson = JsonSerializer.Serialize(new[] { "authorization_code", "refresh_token", DomainConstants.OAuthGrantTypes.TokenExchange });
            client.AllowedScopesJson = JsonSerializer.Serialize(Scope.Split(' ').Append(scope));
            return await db.SaveChangesAsync();
        });
        var tokens = await EnterAsync(browser, app);

        var exchanged = await JsonAsync(await TokenAsync(app, new()
        {
            ["grant_type"] = DomainConstants.OAuthGrantTypes.TokenExchange, ["subject_token"] = tokens.GetProperty("access_token").GetString()!,
            ["subject_token_type"] = DomainConstants.OAuthTokenTypes.AccessToken, ["resource"] = api
        }));

        AssertTold(exchanged, "access_token", SessionOf(tokens), authTime: null, acr: null);
    }

    /// <summary>
    /// What somebody is in AuthCenter, or in its internal applications, is not for an organization to know.
    /// An internal application goes on receiving the roles that have no application.
    /// </summary>
    [Fact]
    public async Task GlobalRoleOfAuthCenter_NeverReachesAnOrganization()
    {
        var app = await RegisterExternalAsync(On);
        var internalApp = await CreateInternalClientAsync(On);
        var person = await CreatePersonAsync(On);
        await GiveAccessAsync(person, app);
        await GiveAccessAsync(person, internalApp);
        var seller = await AddRoleAsync(app);
        var name = $"Global-{Guid.NewGuid():N}";
        await InDatabaseAsync(On, async db =>
        {
            var role = new ApplicationRole { Id = Guid.NewGuid(), Name = name, NormalizedName = name.ToUpperInvariant(), DisplayName = name, CreatedAt = DateTime.UtcNow };
            db.Roles.Add(role);
            db.UserRoles.AddRange(new() { UserId = person.Id, RoleId = role.Id }, new() { UserId = person.Id, RoleId = seller });
            // And a permission of each application, which it would also give in the organization's.
            foreach (var (application, code) in new[] { (app, "OF-GLOBAL"), (internalApp, "INTERNAL") })
            {
                var permission = new Permission { Id = Guid.NewGuid(), Code = code, Name = code, ApplicationSystemId = application.Id, CreatedAt = DateTime.UtcNow };
                db.AddRange(permission, new RolePermission { RoleId = role.Id, PermissionId = permission.Id });
            }
            return await db.SaveChangesAsync();
        });
        using var browser = await SignedInAsync(person, app);

        // Neither in the session of the hosted pages for that application.
        var session = await DataAsync(await browser.GetAsync("/ui-api/session"));
        Assert.Equal(["Seller"], session.GetProperty("user").GetProperty("roles").EnumerateArray().Select(role => role.GetString()));
        UseCsrf(browser, session);
        var tokens = await EnterAsync(browser, app);
        var refreshed = await JsonAsync(await RefreshAsync(app, tokens));
        foreach (var token in new[] { tokens, refreshed })
        {
            Assert.Equal(["Seller"], Claims(token, DomainConstants.Claims.Role));
            Assert.Equal(["SELL"], Claims(token, DomainConstants.Claims.Permissions));
            Assert.DoesNotContain(name, (await IntrospectAsync(app, token.GetProperty("access_token").GetString()!)).GetRawText());
        }
        Assert.Empty(Claims(tokens, DomainConstants.Claims.Role, "id_token"));

        var (location, verifier) = await AuthorizeWithVerifierAsync(browser, internalApp);
        using var spa = On.CreateClient();
        var own = await JsonAsync(await spa.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["client_id"] = internalApp.ClientId, ["code"] = Answer(location)["code"]!, ["redirect_uri"] = RedirectUri, ["code_verifier"] = verifier
        })));
        Assert.Equal([name], Claims(own, DomainConstants.Claims.Role));
        Assert.Equal(["INTERNAL"], Claims(own, DomainConstants.Claims.Permissions));

        static string[] Claims(JsonElement tokens, string type, string token = "access_token") =>
            [.. new JwtSecurityTokenHandler().ReadJwtToken(tokens.GetProperty(token).GetString()).Claims.Where(claim => claim.Type == type).Select(claim => claim.Value)];
    }

    // --- Steps -----------------------------------------------------------------------------------

    /// <summary>Somebody whose session in AuthCenter has a second factor.</summary>
    private async Task<HttpClient> WithSecondFactorAsync(ExternalApp app)
    {
        var person = await CreatePersonAsync(On);
        var browser = await SignedInAsync(person, app);
        var secret = await EnableTotpAsync(On, person);
        var interaction = InteractionId(await AuthorizeAsync(browser, app));
        var stepUp = await DataAsync(await browser.PostAsync($"/oauth/interactions/{interaction}/step-up", null));
        UseCsrf(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/mfa", new VerifyMfaRequest
        {
            MfaPendingToken = stepUp.GetProperty("mfaPendingToken").GetString()!, TotpCode = TestTotp.Code(secret)
        })));
        Assert.Equal("pwd otp mfa", await InDatabaseAsync(On, db => db.RefreshTokens
            .Where(token => token.UserId == person.Id && token.RevokedAt == null).Select(token => token.AuthenticationMethods).SingleAsync()));
        return browser;
    }

    private static async Task<JsonElement> EnterAsync(HttpClient browser, ExternalApp app, string? acr = null, int? maxAge = null)
    {
        var (location, verifier) = await AuthorizeWithVerifierAsync(browser, app, Scope, acr: acr, maxAge: maxAge);
        return await ExchangeAsync(app, (await AnswerAsync(await CompleteAsync(browser, InteractionId(location))))["code"], verifier);
    }

    /// <summary>In the tokens of the code, in the one that a refresh gives and in what introspection answers of both.</summary>
    private static async Task AssertToldAsync(ExternalApp app, JsonElement tokens, long? authTime, string? acr)
    {
        var refreshed = await JsonAsync(await RefreshAsync(app, tokens));
        var session = SessionOf(tokens);
        AssertTold(tokens, "id_token", session, authTime, acr);
        AssertTold(tokens, "access_token", session, authTime, acr);
        AssertTold(refreshed, "access_token", session, authTime, acr);
        foreach (var token in new[] { tokens.GetProperty("access_token"), refreshed.GetProperty("access_token"), refreshed.GetProperty("refresh_token") })
        {
            var answer = await IntrospectAsync(app, token.GetString()!);
            Assert.True(answer.GetProperty("active").GetBoolean());
            Assert.DoesNotContain(answer.EnumerateObject(), item => item.Name is "amr" or "acr" or "auth_time");
        }
    }

    private static void AssertTold(JsonElement tokens, string token, Guid session, long? authTime, string? acr)
    {
        var claims = new JwtSecurityTokenHandler().ReadJwtToken(tokens.GetProperty(token).GetString()).Claims.ToList();
        Assert.Equal((token, null, acr, authTime?.ToString(CultureInfo.InvariantCulture)), (token, Of("amr"), Of("acr"), Of("auth_time")));
        // Signing out and introspection depend on it.
        Assert.Equal(session.ToString(), Of("sid"));

        string? Of(string type) => claims.FirstOrDefault(claim => claim.Type == type)?.Value;
    }

    private static async Task<JsonElement> IntrospectAsync(ExternalApp app, string token)
    {
        using var backend = app.Host.CreateClient();
        return await JsonAsync(await backend.PostAsync("/oauth/introspect", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = app.ClientId, ["client_secret"] = app.Secret!, ["token"] = token
        })));
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }
}

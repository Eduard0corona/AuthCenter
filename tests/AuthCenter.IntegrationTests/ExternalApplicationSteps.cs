using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>What a person, their browser and an application do, from signing in to the tokens, as the hosted pages and the SDKs do it.</summary>
internal static class ExternalApplicationSteps
{
    public static async Task<HttpClient> SignedInAsync(OrganizationPerson person, ExternalApp app)
    {
        var browser = BrowserOf(app.Host);
        UseCsrf(browser, await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/login",
            new LoginRequest { Email = person.Email, Password = person.Password, ApplicationCode = app.Code })));
        return browser;
    }

    public static void UseCsrf(HttpClient browser, JsonElement session)
    {
        browser.DefaultRequestHeaders.Remove("X-AuthCenter-CSRF");
        browser.DefaultRequestHeaders.Add("X-AuthCenter-CSRF", session.GetProperty("csrfToken").GetString());
    }

    /// <summary>Where the browser is sent when the application asks for its person.</summary>
    public static async Task<string> AuthorizeAsync(HttpClient browser, ExternalApp app, string scope = "openid profile email", string? prompt = null, string? acr = null, string redirectUri = RedirectUri) =>
        (await AuthorizeWithVerifierAsync(browser, app, scope, prompt, acr, redirectUri: redirectUri)).Location;

    public static async Task<(string Location, string Verifier)> AuthorizeWithVerifierAsync(
        HttpClient browser, ExternalApp app, string scope = "openid profile email", string? prompt = null, string? acr = null, int? maxAge = null, string redirectUri = RedirectUri)
    {
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var answer = await browser.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code", ["client_id"] = app.ClientId, ["redirect_uri"] = redirectUri, ["scope"] = scope, ["state"] = "state", ["nonce"] = "nonce",
            ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))), ["code_challenge_method"] = "S256",
            ["prompt"] = prompt, ["acr_values"] = acr, ["max_age"] = maxAge?.ToString(CultureInfo.InvariantCulture)
        }));
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        return (answer.Headers.Location!.OriginalString, verifier);
    }

    public static string InteractionId(string location)
    {
        Assert.StartsWith("/login?interaction_id=", location);
        return QueryHelpers.ParseQuery(location[location.IndexOf('?')..])["interaction_id"].ToString();
    }

    /// <summary>What the application receives.</summary>
    public static Dictionary<string, StringValues> Answer(string location)
    {
        Assert.StartsWith(RedirectUri + "?", location);
        return QueryHelpers.ParseQuery(new Uri(location).Query);
    }

    public static async Task<Dictionary<string, StringValues>> AnswerAsync(HttpResponseMessage completed) =>
        Answer((await DataAsync(completed)).GetProperty("redirectUrl").GetString()!);

    public static async Task<JsonElement> DetailsAsync(HttpClient browser, string interaction) =>
        await DataAsync(await browser.GetAsync($"/oauth/interactions/{interaction}"));

    /// <summary>What the page sends: an acceptance names whom it asked, who is whoever is signed in unless told otherwise.</summary>
    public static async Task<HttpResponseMessage> CompleteAsync(HttpClient browser, string interaction, bool? consent = true, Guid? personId = null)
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

    public static async Task<HttpResponseMessage> CompleteAsync(HttpClient browser, Dictionary<string, object> body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/oauth/authorize/complete") { Content = JsonContent.Create(body) };
        request.Headers.Add("X-AuthCenter-UI", "1");
        return await browser.SendAsync(request);
    }

    /// <summary>Accepts what the application asks for and gives it its tokens, the refresh token included.</summary>
    public static async Task<JsonElement> EnterAndExchangeAsync(HttpClient browser, ExternalApp app)
    {
        var (location, verifier) = await AuthorizeWithVerifierAsync(browser, app, "openid profile email offline_access");
        return await ExchangeAsync(app, (await AnswerAsync(await CompleteAsync(browser, InteractionId(location))))["code"], verifier);
    }

    /// <summary>The same for somebody who is already in it, who is not asked.</summary>
    public static async Task<JsonElement> ExchangeNextAsync(HttpClient browser, ExternalApp app)
    {
        var (location, verifier) = await AuthorizeWithVerifierAsync(browser, app, "openid profile email offline_access");
        return await ExchangeAsync(app, Answer(location)["code"], verifier);
    }

    public static Task<HttpResponseMessage> RefreshAsync(ExternalApp app, JsonElement tokens) => TokenAsync(app, new()
    {
        ["grant_type"] = "refresh_token", ["refresh_token"] = tokens.GetProperty("refresh_token").GetString()!
    });

    public static Task<HttpResponseMessage> RedeemAsync(ExternalApp app, string? code, string verifier) => TokenAsync(app, new()
    {
        ["grant_type"] = "authorization_code", ["code"] = code!, ["redirect_uri"] = RedirectUri, ["code_verifier"] = verifier
    });

    /// <summary>What the application's own server asks for, with its secret.</summary>
    public static async Task<HttpResponseMessage> TokenAsync(ExternalApp app, Dictionary<string, string> form)
    {
        using var backend = app.Host.CreateClient();
        (form["client_id"], form["client_secret"]) = (app.ClientId, app.Secret!);
        return await backend.PostAsync("/oauth/token", new FormUrlEncodedContent(form));
    }

    /// <summary>What the application's own server is told of a token that it received.</summary>
    public static async Task<JsonElement> IntrospectAsync(ExternalApp app, string token)
    {
        using var backend = app.Host.CreateClient();
        var response = await backend.PostAsync("/oauth/introspect", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = app.ClientId, ["client_secret"] = app.Secret!, ["token"] = token
        }));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    public static async Task<string?> TokenErrorAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString();
    }

    public static Guid SessionOf(JsonElement tokens) =>
        Guid.Parse(new JwtSecurityTokenHandler().ReadJwtToken(tokens.GetProperty("id_token").GetString()).Claims.Single(claim => claim.Type == "sid").Value);

    public static async Task<JsonElement> ExchangeAsync(ExternalApp app, string? code, string verifier)
    {
        var response = await RedeemAsync(app, code, verifier);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    public static async Task ChangeStatusAsync(ExternalApp app, OrganizationStatusChange change)
    {
        var organization = await OrganizationOfAsync(app, item => item.Id);
        await using var scope = app.Host.Services.CreateAsyncScope();
        Assert.True((await scope.ServiceProvider.GetRequiredService<OrganizationStatusChanges>().ApplyAsync(organization, change, null, "Test", null, CancellationToken.None)).IsSuccess);
    }

    public static Task<T> OrganizationOfAsync<T>(ExternalApp app, Func<Organization, T> select) => InDatabaseAsync(app.Host, async db =>
    {
        var id = await db.ApplicationSystems.Where(item => item.Id == app.Id).Select(item => item.OrganizationId).SingleAsync();
        return select(await db.Organizations.SingleAsync(item => item.Id == id));
    });

    public static Task ConnectAsync(ExternalApp app, params string[] redirectUris) => InDatabaseAsync(app.Host, async db =>
    {
        (await db.OAuthClients.SingleAsync(item => item.ApplicationSystemId == app.Id)).RedirectUrisJson = JsonSerializer.Serialize(redirectUris);
        return await db.SaveChangesAsync();
    });

    public static Task SetProductionAsync(ExternalApp app) => InDatabaseAsync(app.Host, async db =>
    {
        (await db.ApplicationSystems.SingleAsync(item => item.Id == app.Id)).ProductionAt = DateTime.UtcNow;
        return await db.SaveChangesAsync();
    });

    /// <summary>Leaves the domains of the application's organization in this state, adding those it did not have.</summary>
    public static async Task SetDomainsAsync(ExternalApp app, OrganizationDomainState state, params string[] names)
    {
        var organization = await OrganizationOfAsync(app, item => item.Id);
        await InDatabaseAsync(app.Host, async db =>
        {
            foreach (var name in names)
            {
                var domain = await db.OrganizationDomains.SingleOrDefaultAsync(item => item.OrganizationId == organization && item.Name == name)
                    ?? db.OrganizationDomains.Add(new OrganizationDomain { Id = Guid.NewGuid(), OrganizationId = organization, Name = name, Token = "unused", CreatedAt = DateTime.UtcNow }).Entity;
                domain.VerifiedAt = state == OrganizationDomainState.Pending ? null : DateTime.UtcNow;
                domain.LostAt = state == OrganizationDomainState.Lost ? DateTime.UtcNow : null;
            }
            return await db.SaveChangesAsync();
        });
    }

    /// <summary>The sessions of the person that the application was told have ended: null when it was told of the person, whatever the session.</summary>
    public static async Task<List<Guid?>> NoticesAsync(OrganizationPerson person, ExternalApp app)
    {
        await using var scope = app.Host.Services.CreateAsyncScope();
        var messages = await scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>().OutboxMessages.AsNoTracking()
            .Where(message => message.Type != OutboxEmailService.MessageType).ToListAsync();
        return messages.Select(scope.ServiceProvider.GetRequiredService<BackchannelLogoutQueue>().Read)
            .Where(notice => notice.UserId == person.Id && notice.ClientId == app.ClientId).Select(notice => notice.EndedSessionId).ToList();
    }
}

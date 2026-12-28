using System.Net.Http.Headers;
using System.Net.Http.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>An application people sign in to, and where it lives. An organization's, unless it was created as internal.</summary>
internal sealed record ExternalApp(Guid Id, string Code, string ClientId, string? Secret, WebApplicationFactory<Program> Host);

/// <summary>Applications to sign in to, connected with <see cref="RedirectUri"/>, and what people have in them.</summary>
internal static class ExternalApplicationTestData
{
    public const string RedirectUri = "https://app.example.test/signin-authcenter";

    /// <summary>A browser of its own, with its cookies.</summary>
    public static HttpClient BrowserOf(WebApplicationFactory<Program> host) => host.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri(HttpsAuthCenterFactory.Authority), AllowAutoRedirect = false, HandleCookies = true
    });

    /// <summary>An application that an organization registered, and opened if asked to, from its panel.</summary>
    public static async Task<ExternalApp> RegisterExternalAsync(WebApplicationFactory<Program> host, string entry = "Open")
    {
        var administrator = await CreatePersonAsync(host);
        var organization = await CreateOrganizationAsync(host, administrator);
        using var panel = await PanelClientAsync(host, administrator);
        var (application, secret) = await RegisterApplicationAsync(panel, organization);
        var id = application.GetProperty("id").GetGuid();
        await DataAsync(await panel.PutAsJsonAsync($"/api/organizations/{organization}/applications/{id}", new { name = $"App {Guid.NewGuid():N}", entry }));
        var code = await InDatabaseAsync(host, db => db.ApplicationSystems.Where(item => item.Id == id).Select(item => item.Code).SingleAsync());
        return new ExternalApp(id, code, application.GetProperty("clientId").GetString()!, secret, host);
    }

    public static async Task<ExternalApp> CreateInternalAsync(WebApplicationFactory<Program> host)
    {
        using var admin = await AdministratorAsync(host);
        var code = "SIGN" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var created = await DataAsync(await admin.PostAsJsonAsync("/api/applications", new { Code = code, Name = "Open " + code, RegistrationMode = "Open", AllowPasswordLogin = true }));
        return new ExternalApp(created.GetProperty("id").GetGuid(), code, "", null, host);
    }

    /// <summary>Another application of AuthCenter's own, connected as the external ones are.</summary>
    public static async Task<ExternalApp> CreateInternalClientAsync(WebApplicationFactory<Program> host, bool autoConsent = true)
    {
        var app = await CreateInternalAsync(host);
        var clientId = $"client-{Guid.NewGuid():N}";
        await InDatabaseAsync(host, db =>
        {
            db.OAuthClients.Add(new OAuthClient
            {
                Id = Guid.NewGuid(), ApplicationSystemId = app.Id, ClientId = clientId, DisplayName = clientId, ClientType = OAuthClientType.Public,
                GrantTypesJson = """["authorization_code"]""", AllowedScopesJson = """["openid","profile","email"]""", RedirectUrisJson = $"""["{RedirectUri}"]""",
                LoginUrl = "/login", AccessTokenLifetimeSeconds = 900, RequirePkce = true, AutoConsent = autoConsent, IsActive = true, CreatedAt = DateTime.UtcNow
            });
            return db.SaveChangesAsync();
        });
        return app with { ClientId = clientId };
    }

    public static async Task<HttpClient> AdministratorAsync(WebApplicationFactory<Program> host)
    {
        var client = BrowserOf(host);
        var login = await DataAsync(await client.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Email = AuthCenterWebApplicationFactory.AdminEmail, Password = AuthCenterWebApplicationFactory.AdminPassword, ApplicationCode = DomainConstants.SystemCodes.AuthCenter
        }));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("accessToken").GetString());
        return client;
    }

    public static async Task ConfigureAsync(ExternalApp app, Action<ApplicationRegistrationSettings> change)
    {
        await InDatabaseAsync(app.Host, async db =>
        {
            change(await db.ApplicationRegistrationSettings.SingleAsync(item => item.ApplicationSystemId == app.Id));
            return await db.SaveChangesAsync();
        });
        app.Host.Services.GetRequiredService<IMemoryCache>().Remove($"app_settings:{app.Code}");
    }

    public static Task GiveAccessAsync(OrganizationPerson person, ExternalApp app, bool active = true) => InDatabaseAsync(app.Host, db =>
    {
        db.UserApplicationAccesses.Add(new UserApplicationAccess
        {
            Id = Guid.NewGuid(), UserId = person.Id, ApplicationSystemId = app.Id, IsActive = active, CreatedAt = DateTime.UtcNow, RevokedAt = active ? null : DateTime.UtcNow
        });
        return db.SaveChangesAsync();
    });

    /// <summary>So many people inside, and one who left and takes no place.</summary>
    public static Task FillAsync(ExternalApp app, int people) => InDatabaseAsync(app.Host, db =>
    {
        foreach (var number in Enumerable.Range(0, people + 1))
        {
            var email = $"inside-{Guid.NewGuid():N}@example.com";
            var user = new ApplicationUser
            {
                Id = Guid.NewGuid(), FullName = "Inside", Email = email, NormalizedEmail = email.ToUpperInvariant(), UserName = email, NormalizedUserName = email.ToUpperInvariant(),
                SecurityStamp = Guid.NewGuid().ToString("N"), EmailConfirmed = true, IsActive = true, CreatedAt = DateTime.UtcNow
            };
            db.UserApplicationAccesses.Add(new UserApplicationAccess { Id = Guid.NewGuid(), User = user, UserId = user.Id, ApplicationSystemId = app.Id, IsActive = number < people, CreatedAt = DateTime.UtcNow });
        }
        return db.SaveChangesAsync();
    });

    /// <summary>A role of the application with one permission.</summary>
    public static Task<Guid> AddRoleAsync(ExternalApp app) => InDatabaseAsync(app.Host, async db =>
    {
        var name = $"role-{Guid.NewGuid():N}";
        var role = new ApplicationRole { Id = Guid.NewGuid(), Name = name, NormalizedName = name.ToUpperInvariant(), DisplayName = "Seller", ApplicationSystemId = app.Id, CreatedAt = DateTime.UtcNow };
        var permission = new Permission { Id = Guid.NewGuid(), Code = "SELL", Name = "Sell", ApplicationSystemId = app.Id, CreatedAt = DateTime.UtcNow };
        db.AddRange(role, permission, new RolePermission { RoleId = role.Id, PermissionId = permission.Id });
        await db.SaveChangesAsync();
        return role.Id;
    });

    public static async Task<string> EnableTotpAsync(WebApplicationFactory<Program> host, OrganizationPerson person)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var mfa = scope.ServiceProvider.GetRequiredService<IMfaService>();
        var secret = (await mfa.SetupTotpAsync(person.Id)).Data!.SecretBase32;
        Assert.True((await mfa.EnableTotpAsync(person.Id, new EnableMfaRequest { TotpCode = TestTotp.Code(secret) })).IsSuccess);
        return secret;
    }
}

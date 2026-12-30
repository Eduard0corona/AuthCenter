using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.InvitationSteps;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>Everything that somebody may set up in an account created with the address of another person.</summary>
internal sealed class Stranger : IDisposable
{
    private readonly ExternalApp _app;
    private readonly HttpClient _client;
    private readonly bool _hasPassword;
    private readonly TestPasskey? _passkey;
    private readonly string _google;
    private string _refreshToken = "";

    private Stranger(ExternalApp app, OrganizationPerson person, bool hasPassword, bool withPasskey)
    {
        (_app, Person, _hasPassword, _google) = (app, person, hasPassword, person.Email);
        _client = BrowserOf(app.Host);
        _passkey = withPasskey ? new TestPasskey() : null;
    }

    public OrganizationPerson Person { get; private set; }

    /// <summary>Registers in an internal application, with a password or with a provider that does not vouch for the address, and signs in.</summary>
    /// <param name="app">With the providers of <see cref="WithGoogle"/>.</param>
    public static async Task<Stranger> RegisterAsync(ExternalApp app, OrganizationPerson person, bool hasPassword, bool withPasskey)
    {
        await ConfigureAsync(app, settings => settings.AllowGoogleLogin = true);
        var stranger = new Stranger(app, person, hasPassword, withPasskey);
        var session = await DataAsync(hasPassword
            ? await stranger._client.PostAsJsonAsync("/api/auth/register", new RegisterRequest { FullName = person.FullName, Email = person.Email, Password = person.Password, ApplicationCode = app.Code })
            : await stranger.EnterWithGoogleAsync());
        stranger._refreshToken = Text(session, "refreshToken");
        stranger._client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Text(session, "accessToken"));
        stranger.Person = person with { Id = (await UserAsync(app.Host, person.Email)).Id };
        await using var scope = app.Host.Services.CreateAsyncScope();
        if (hasPassword)
            Assert.True((await scope.ServiceProvider.GetRequiredService<IExternalIdentityLinkService>().LinkAsync(stranger.Person.Id, new LinkExternalProviderRequest { Provider = "google", Credential = stranger._google })).IsSuccess);
        if (stranger._passkey is { } passkey)
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.True((await users.AddOrUpdatePasskeyAsync((await users.FindByIdAsync(stranger.Person.Id.ToString()))!, passkey.ToStoredCredential())).Succeeded);
        }
        Assert.Equal(["session", .. hasPassword ? ["password"] : Array.Empty<string>(), "provider", .. withPasskey ? ["passkey"] : Array.Empty<string>()], await stranger.WaysInAsync(renews: false));
        return stranger;
    }

    /// <summary>With what they still enter the account.</summary>
    public async Task<IReadOnlyList<string>> WaysInAsync(bool renews = true)
    {
        var ways = new List<string>();
        if ((await _client.GetAsync("/api/auth/me")).IsSuccessStatusCode)
            ways.Add("session");
        using var again = BrowserOf(_app.Host);
        if (_hasPassword && (await again.PostAsJsonAsync("/api/auth/login", Login(Person, _app))).IsSuccessStatusCode)
            ways.Add("password");
        if ((await EnterWithGoogleAsync()).IsSuccessStatusCode)
            ways.Add("provider");
        if (_passkey is not null && await EnterWithPasskeyAsync(again))
            ways.Add("passkey");
        if (renews && (await again.PostAsJsonAsync("/api/auth/refresh-token", new RefreshTokenRequest { RefreshToken = _refreshToken, ApplicationCode = _app.Code })).IsSuccessStatusCode)
            ways.Add("refresh token");
        return ways;
    }

    private async Task<HttpResponseMessage> EnterWithGoogleAsync()
    {
        using var api = BrowserOf(_app.Host);
        return await api.PostAsJsonAsync("/api/auth/google", new GoogleLoginRequest { IdToken = _google, ApplicationCode = _app.Code });
    }

    private async Task<bool> EnterWithPasskeyAsync(HttpClient browser)
    {
        var options = await DataAsync(await browser.PostAsJsonAsync("/ui-api/session/passkey/options", new BeginPasskeyLoginRequest { ApplicationCode = _app.Code, Email = Person.Email }));
        return (await browser.PostAsJsonAsync("/ui-api/session/passkey/complete", new CompletePasskeyLoginRequest
        {
            InteractionId = Text(options, "interactionId"), CredentialJson = _passkey!.Assert(options.GetProperty("publicKey"), Person.Id)
        })).IsSuccessStatusCode;
    }

    /// <summary>Google signs in to whatever address the test says, and vouches for none.</summary>
    public static WebApplicationFactory<Program> WithGoogle(WebApplicationFactory<Program> host) => host.WithWebHostBuilder(builder =>
        builder.ConfigureTestServices(services => services.Replace(ServiceDescriptor.Scoped<IGoogleAuthService, AnyGoogleAccount>())));

    private sealed class AnyGoogleAccount : IGoogleAuthService
    {
        public Task<GoogleTokenPayload?> ValidateIdTokenAsync(string idToken, CancellationToken ct = default) =>
            Task.FromResult<GoogleTokenPayload?>(new() { Subject = $"google-{idToken}", Email = idToken, EmailVerified = false, Name = "Google" });
    }

    public void Dispose()
    {
        _client.Dispose();
        _passkey?.Dispose();
    }
}

/// <summary>What whoever opens the links of the emails does in their pages.</summary>
internal static class AddressProofSteps
{
    public static Task<HttpResponseMessage> ConfirmAsync(HttpClient browser, string email, string token, string? password = null, string? newPassword = null) =>
        browser.PostAsJsonAsync("/api/auth/confirm-email", new ConfirmEmailRequest { Email = email, Token = token, Password = password, NewPassword = newPassword });

    public static Task<HttpResponseMessage> ConfirmChangeAsync(HttpClient browser, Guid userId, string email, string token, string? password = null) =>
        browser.PostAsJsonAsync("/api/auth/email-change/confirm", new ConfirmEmailChangeRequest { UserId = userId, NewEmail = email, Token = token, Password = password });

    public static Task<HttpResponseMessage> ResetAsync(HttpClient browser, string email, string token, string password) =>
        browser.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordRequest { Email = email, Token = token, NewPassword = password });

    public static async Task AskForTheLinkAsync(HttpClient browser, string email, string code) =>
        Assert.True((await browser.PostAsJsonAsync("/api/auth/magic-link/request", new MagicLinkRequest { Email = email, ApplicationCode = code })).IsSuccessStatusCode);

    public static async Task AskForTheConfirmationAsync(HttpClient browser, string email, string code) =>
        Assert.True((await browser.PostAsJsonAsync("/api/auth/resend-email-confirmation", new ResendEmailConfirmationRequest { Email = email, ApplicationCode = code })).IsSuccessStatusCode);

    /// <summary>What the page of the email asks its owner for: the password that they think it has and, if it is not that one, one of their own.</summary>
    public static async Task<HttpResponseMessage> FollowAsync(HttpClient browser, OutboxMail mail, OrganizationPerson owner)
    {
        switch (mail.Kind)
        {
            case "magic-link":
                return await browser.PostAsJsonAsync("/ui-api/session/magic-link", new { Token = mail.Secret });
            case "password-reset":
                return await ResetAsync(browser, owner.Email, mail.Secret, owner.Password);
            default:
                var confirmed = await ConfirmAsync(browser, owner.Email, mail.Secret, owner.Password);
                return await ErrorCodeAsync(confirmed) is "INVALID_PASSWORD" or "ACCOUNT_PROOF_REQUIRED"
                    ? await ConfirmAsync(browser, owner.Email, mail.Secret, newPassword: owner.Password)
                    : confirmed;
        }
    }

    /// <summary>The link of a confirmation, as the emails carry it.</summary>
    public static async Task<string> ConfirmationOfAsync(WebApplicationFactory<Program> host, OrganizationPerson person)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        return await users.GenerateEmailConfirmationTokenAsync((await users.FindByIdAsync(person.Id.ToString()))!);
    }

    public static async Task<string> ChangeOfAsync(WebApplicationFactory<Program> host, OrganizationPerson person, string email)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        return await users.GenerateChangeEmailTokenAsync((await users.FindByIdAsync(person.Id.ToString()))!, email);
    }

    /// <summary>Something that not everybody gets by registering.</summary>
    public static async Task GiveARoleAsync(OrganizationPerson person, ExternalApp app)
    {
        var existing = await InDatabaseAsync(app.Host, db => db.Roles.Where(item => item.ApplicationSystemId == app.Id).Select(item => (Guid?)item.Id).FirstOrDefaultAsync());
        var role = existing ?? await AddRoleAsync(app);
        await InDatabaseAsync(app.Host, db =>
        {
            db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = person.Id, RoleId = role });
            return db.SaveChangesAsync();
        });
    }
}

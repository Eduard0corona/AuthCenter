using System.Net;
using System.Net.Http.Json;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Contracts.Responses;
using AuthCenter.Contracts.Responses.Auth;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// GitHub login is the one social provider that authenticates by calling the provider's API rather
/// than by validating a signed token, so it is the only one that can be exercised end to end with
/// the outbound call stubbed.
/// </summary>
public class GitHubLoginTests
{
    [Fact]
    public async Task GitHubLogin_SignsInAnExistingUser_AndRecordsTheProviderLink()
    {
        var email = $"github-{Guid.NewGuid():N}@example.com";
        using var factory = new GitHubStubWebApplicationFactory(GitHubUserResponding(email, id: 4242));
        using var client = factory.CreateClient();

        await AllowGitHubLoginAsync(factory);
        var userId = await CreateUserAsync(factory, email);

        var localLogin = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Email = email,
            Password = "GitHubUser12345",
            ApplicationCode = "AUTHCENTER"
        });
        var localAuth = await ReadDataAsync<AuthResponse>(localLogin);
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", localAuth.AccessToken);
        var linkRequest = new LinkExternalProviderRequest { Provider = "GitHub", Credential = "stubbed-access-token" };
        // A linked provider is a new way into the account, so an open session alone does not add one.
        var withoutProof = await client.PostAsJsonAsync("/api/auth/external-providers/link", linkRequest);
        Assert.Equal(HttpStatusCode.Forbidden, withoutProof.StatusCode);
        Assert.Equal("REAUTHENTICATION_REQUIRED", await ReadErrorCodeAsync(withoutProof));
        await client.AddReauthenticationProofAsync("GitHubUser12345", "account.link-provider");
        var linkResponse = await client.PostAsJsonAsync("/api/auth/external-providers/link", linkRequest);
        Assert.Equal(HttpStatusCode.OK, linkResponse.StatusCode);
        client.DefaultRequestHeaders.Authorization = null;

        var response = await client.PostAsJsonAsync("/api/auth/github", new GitHubLoginRequest
        {
            AccessToken = "stubbed-access-token",
            ApplicationCode = "AUTHCENTER"
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var auth = await ReadDataAsync<AuthResponse>(response);
        Assert.False(string.IsNullOrWhiteSpace(auth.AccessToken));
        Assert.Equal(email, auth.User.Email);
        Assert.Contains("AUTHCENTER", auth.User.Applications);

        var link = await GetProviderLinkAsync(factory, userId);
        Assert.Equal("GitHub", link.Provider);
        Assert.Equal("4242", link.ProviderUserId);
        Assert.True(link.IsActive);
    }

    [Fact]
    public async Task GitHubLogin_FallsBackToTheVerifiedPrimaryEmail()
    {
        var email = $"github-primary-{Guid.NewGuid():N}@example.com";
        using var factory = new GitHubStubWebApplicationFactory(
            GitHubUserRespondingWithoutEmail(primaryEmail: email, id: 777));
        using var client = factory.CreateClient();

        await AllowGitHubLoginAsync(factory);
        await CreateUserAsync(factory, email);

        var response = await client.PostAsJsonAsync("/api/auth/github", new GitHubLoginRequest
        {
            AccessToken = "stubbed-access-token",
            ApplicationCode = "AUTHCENTER"
        });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("EXTERNAL_ACCOUNT_LINK_REQUIRED", await ReadErrorCodeAsync(response));
    }

    [Fact]
    public async Task GitHubLogin_CreatesTheAccount_WithTheEmailGitHubVerified()
    {
        var email = $"github-new-{Guid.NewGuid():N}@example.com";
        using var factory = new GitHubStubWebApplicationFactory(GitHubUserResponding(email, id: 5150));
        using var client = factory.CreateClient();
        await CreateOpenApplicationAllowingGitHubAsync(factory, "GITHUBOPEN");

        var response = await client.PostAsJsonAsync("/api/auth/github", new GitHubLoginRequest
        {
            AccessToken = "stubbed-access-token",
            ApplicationCode = "GITHUBOPEN"
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var user = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByEmailAsync(email);
        Assert.NotNull(user);
        // GitHub only lets a verified address be the public one.
        Assert.True(user.EmailConfirmed);
    }

    [Fact]
    public async Task GitHubLogin_WithATokenGitHubRejects_IsUnauthorized()
    {
        using var factory = new GitHubStubWebApplicationFactory(
            _ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        using var client = factory.CreateClient();

        await AllowGitHubLoginAsync(factory);

        var response = await client.PostAsJsonAsync("/api/auth/github", new GitHubLoginRequest
        {
            AccessToken = "revoked-access-token",
            ApplicationCode = "AUTHCENTER"
        });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("INVALID_GITHUB_TOKEN", await ReadErrorCodeAsync(response));
    }

    [Fact]
    public async Task GitHubLogin_WithNoVerifiedEmail_IsRejected()
    {
        using var factory = new GitHubStubWebApplicationFactory(GitHubUserRespondingWithoutAnyEmail(id: 9));
        using var client = factory.CreateClient();

        await AllowGitHubLoginAsync(factory);

        var response = await client.PostAsJsonAsync("/api/auth/github", new GitHubLoginRequest
        {
            AccessToken = "stubbed-access-token",
            ApplicationCode = "AUTHCENTER"
        });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("GITHUB_EMAIL_NOT_AVAILABLE", await ReadErrorCodeAsync(response));
    }

    [Fact]
    public async Task GitHubLogin_WhenTheApplicationDoesNotAllowIt_IsRejected()
    {
        var email = $"github-off-{Guid.NewGuid():N}@example.com";
        using var factory = new GitHubStubWebApplicationFactory(GitHubUserResponding(email, id: 31));
        using var client = factory.CreateClient();

        // AllowGitHubLogin is left off, which is how the AUTHCENTER application is seeded.
        await CreateUserAsync(factory, email);

        var response = await client.PostAsJsonAsync("/api/auth/github", new GitHubLoginRequest
        {
            AccessToken = "stubbed-access-token",
            ApplicationCode = "AUTHCENTER"
        });

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("GITHUB_LOGIN_DISABLED", await ReadErrorCodeAsync(response));
    }

    [Fact]
    public async Task GitHubLogin_WithATokenIssuedToAnotherApplication_IsRejected()
    {
        // Any site a user signs in to with GitHub holds a token that reads the same profile.
        var email = $"github-foreign-{Guid.NewGuid():N}@example.com";
        using var factory = new GitHubStubWebApplicationFactory(GitHubUserResponding(email, id: 6060), issuedToAuthCenter: false);
        using var client = factory.CreateClient();
        await CreateOpenApplicationAllowingGitHubAsync(factory, "GITHUBFOREIGN");

        var response = await client.PostAsJsonAsync("/api/auth/github", new GitHubLoginRequest
        {
            AccessToken = "stubbed-access-token",
            ApplicationCode = "GITHUBFOREIGN"
        });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("INVALID_GITHUB_TOKEN", await ReadErrorCodeAsync(response));
    }

    [Fact]
    public async Task GitHubLogin_WithoutTheClientSecret_IsRejected()
    {
        var email = $"github-secretless-{Guid.NewGuid():N}@example.com";
        using var factory = new GitHubStubWebApplicationFactory(GitHubUserResponding(email, id: 6161), clientSecret: "");
        using var client = factory.CreateClient();
        await CreateOpenApplicationAllowingGitHubAsync(factory, "GITHUBSECRETLESS");

        var response = await client.PostAsJsonAsync("/api/auth/github", new GitHubLoginRequest
        {
            AccessToken = "stubbed-access-token",
            ApplicationCode = "GITHUBSECRETLESS"
        });

        // Without it AuthCenter cannot ask GitHub whom the token was issued to.
        Assert.Equal("INVALID_GITHUB_TOKEN", await ReadErrorCodeAsync(response));
    }

    // --- Stub responses ---

    private static Func<HttpRequestMessage, HttpResponseMessage> GitHubUserResponding(string email, long id)
        => request => request.RequestUri!.AbsolutePath.EndsWith("/user", StringComparison.Ordinal)
            ? Json($$"""{"id":{{id}},"login":"octocat","name":"Octo Cat","avatar_url":"https://github.test/a.png","email":"{{email}}"}""")
            : Json("[]");

    private static Func<HttpRequestMessage, HttpResponseMessage> GitHubUserRespondingWithoutEmail(
        string primaryEmail,
        long id)
        => request => request.RequestUri!.AbsolutePath.EndsWith("/user", StringComparison.Ordinal)
            ? Json($$"""{"id":{{id}},"login":"octocat","name":"Octo Cat","email":null}""")
            : Json($$"""[{"email":"noisy@example.com","primary":false,"verified":true},{"email":"{{primaryEmail}}","primary":true,"verified":true}]""");

    private static Func<HttpRequestMessage, HttpResponseMessage> GitHubUserRespondingWithoutAnyEmail(long id)
        => request => request.RequestUri!.AbsolutePath.EndsWith("/user", StringComparison.Ordinal)
            ? Json($$"""{"id":{{id}},"login":"octocat","name":"Octo Cat","email":null}""")
            // An unverified address must not be accepted as an identity.
            : Json("""[{"email":"unverified@example.com","primary":true,"verified":false}]""");

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    // --- Helpers ---

    private static async Task AllowGitHubLoginAsync(GitHubStubWebApplicationFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();

        var settings = await db.ApplicationRegistrationSettings
            .SingleAsync(s => s.ApplicationSystem.Code == "AUTHCENTER");
        settings.AllowGitHubLogin = true;
        await db.SaveChangesAsync();
    }

    private static async Task CreateOpenApplicationAllowingGitHubAsync(GitHubStubWebApplicationFactory factory, string code)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
        var now = DateTime.UtcNow;
        db.ApplicationSystems.Add(new ApplicationSystem
        {
            Id = Guid.NewGuid(),
            Code = code,
            Name = code,
            IsActive = true,
            CreatedAt = now,
            RegistrationSettings = new ApplicationRegistrationSettings
            {
                Id = Guid.NewGuid(),
                RegistrationMode = ApplicationRegistrationMode.Open,
                AllowGitHubLogin = true,
                AllowPasswordLogin = true,
                CreatedAt = now
            }
        });
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> CreateUserAsync(GitHubStubWebApplicationFactory factory, string email)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        var application = await db.ApplicationSystems.SingleAsync(a => a.Code == "AUTHCENTER");
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            FullName = "Octo Cat",
            Email = email,
            UserName = email,
            EmailConfirmed = true,
            HasLocalPassword = true,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };

        var result = await userManager.CreateAsync(user, "GitHubUser12345");
        Assert.True(result.Succeeded, string.Join(", ", result.Errors.Select(e => e.Description)));

        db.UserApplicationAccesses.Add(new UserApplicationAccess
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            ApplicationSystemId = application.Id,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        return user.Id;
    }

    private static async Task<ExternalIdentityProvider> GetProviderLinkAsync(
        GitHubStubWebApplicationFactory factory,
        Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
        return await db.ExternalIdentityProviders.AsNoTracking().SingleAsync(p => p.UserId == userId);
    }

    private static async Task<T> ReadDataAsync<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<ApiResponse<T>>();
        Assert.NotNull(body);
        Assert.True(body.Success, $"Expected success but got: {body.ErrorCode} — {body.Message}");
        Assert.NotNull(body.Data);
        return body.Data;
    }

    private static async Task<string?> ReadErrorCodeAsync(HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<ApiResponse<object>>())?.ErrorCode;

    /// <summary>
    /// Configures a GitHub client id — without one the provider is treated as unconfigured — and
    /// swaps the outbound handler of the named "GitHub" client for a stub.
    /// </summary>
    private sealed class GitHubStubWebApplicationFactory : AuthCenterWebApplicationFactory
    {
        private const string ClientId = "stub-github-client-id";
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        private readonly bool _issuedToAuthCenter;
        private readonly string _clientSecret;

        public GitHubStubWebApplicationFactory(
            Func<HttpRequestMessage, HttpResponseMessage> respond,
            bool issuedToAuthCenter = true,
            string clientSecret = "stub-github-client-secret")
        {
            _respond = respond;
            _issuedToAuthCenter = issuedToAuthCenter;
            _clientSecret = clientSecret;
        }

        /// <summary>GitHub's "check a token": 200 only for a token of the authenticated application.</summary>
        private HttpResponseMessage Respond(HttpRequestMessage request)
        {
            if (request.RequestUri!.AbsolutePath != $"/applications/{ClientId}/token")
                return _respond(request);
            var credentials = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{ClientId}:{_clientSecret}"));
            var authenticated = request.Method == HttpMethod.Post &&
                request.Headers.Authorization is { Scheme: "Basic" } header && header.Parameter == credentials;
            using var body = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var sameToken = body.RootElement.GetProperty("access_token").GetString() == "stubbed-access-token";
            return authenticated && sameToken && _issuedToAuthCenter ? Json("{}") : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);

            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Authentication:GitHub:ClientId"] = ClientId,
                    ["Authentication:GitHub:ClientSecret"] = _clientSecret
                }));

            builder.ConfigureServices(services =>
                services.AddHttpClient("GitHub")
                    .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(Respond)));
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            _respond = respond;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(_respond(request));
    }
}

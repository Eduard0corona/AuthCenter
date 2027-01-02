using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Contracts.Responses;
using AuthCenter.Contracts.Responses.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Security;
using AuthCenter.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// Protections every response and every credential check of the API must have, whatever the endpoint
/// (OWASP API Security Top 10, ASVS 5.0, RFC 8725/9068, NIST SP 800-63B-4).
/// </summary>
public sealed class ApiProtectionTests : IClassFixture<HttpsAuthCenterFactory>
{
    private readonly HttpsAuthCenterFactory _factory;

    public ApiProtectionTests(HttpsAuthCenterFactory factory) => _factory = factory;

    // --- Password and second factor: an open session is not a way to guess them ---

    [Theory]
    [InlineData("reauthenticate")]
    [InlineData("change-password")]
    [InlineData("delete-account")]
    public async Task WrongPasswordsInsideASession_LockTheAccountLikeAtSignIn(string operation)
    {
        var user = await CreateUserAsync();
        using var client = await SignInAsync(user);
        for (var attempt = 0; attempt < 5; attempt++)
            Assert.False((await SendPasswordAsync(client, operation, "Wrong-password-1")).IsSuccessStatusCode);

        var correct = await SendPasswordAsync(client, operation, user.Password);

        Assert.False(correct.IsSuccessStatusCode);
        Assert.Equal("ACCOUNT_LOCKED", await ErrorCodeAsync(correct));
    }

    [Fact]
    public async Task ACorrectPasswordInsideASession_StartsTheCountAgain()
    {
        var user = await CreateUserAsync();
        using var client = await SignInAsync(user);
        for (var round = 0; round < 2; round++)
        {
            for (var attempt = 0; attempt < 4; attempt++)
                Assert.Equal("INVALID_REAUTHENTICATION", await ErrorCodeAsync(await SendPasswordAsync(client, "reauthenticate", "Wrong-password-1")));
            Assert.Equal(HttpStatusCode.OK, (await SendPasswordAsync(client, "reauthenticate", user.Password)).StatusCode);
        }
    }

    [Theory]
    [InlineData("DELETE", "/api/auth/mfa")]
    [InlineData("POST", "/api/auth/mfa/backup-codes")]
    public async Task WrongCodesInsideASession_LockTheSecondFactor(string method, string path)
    {
        var user = await CreateUserAsync();
        using var client = await SignInAsync(user);
        var secret = await EnableTotpAsync(client, user.Password);
        for (var attempt = 0; attempt < 10; attempt++)
            Assert.Equal("INVALID_MFA_CODE", await ErrorCodeAsync(await SendCodeAsync(client, method, path, "000000")));

        var correct = await SendCodeAsync(client, method, path, TestTotp.Code(secret.Secret));

        Assert.False(correct.IsSuccessStatusCode);
        Assert.Equal("ACCOUNT_LOCKED", await ErrorCodeAsync(correct));
    }

    [Fact]
    public async Task WrongCodesEnablingEmailMfa_LockTheSecondFactor()
    {
        var user = await CreateUserAsync();
        using var client = await SignInAsync(user);
        await client.AddReauthenticationProofAsync(user.Password, "factor.enroll");
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/auth/mfa/email-otp/setup", null)).StatusCode);
        await using var scope = _factory.Services.CreateAsyncScope();
        var code = await scope.ServiceProvider.GetRequiredService<ITransientStateStore>().GetAsync(MfaStatePurposes.EmailOtpSetup, user.Id.ToString());
        for (var attempt = 0; attempt < 10; attempt++)
            Assert.Equal("INVALID_CODE", await ErrorCodeAsync(await client.PostAsJsonAsync("/api/auth/mfa/email-otp/enable", new EnableEmailMfaRequest { Code = code == "000000" ? "111111" : "000000" })));

        var correct = await client.PostAsJsonAsync("/api/auth/mfa/email-otp/enable", new EnableEmailMfaRequest { Code = code! });

        Assert.Equal("ACCOUNT_LOCKED", await ErrorCodeAsync(correct));
    }

    [Fact]
    public async Task SignInWithAnUnknownAccount_CostsAsMuchAsAWrongPassword()
    {
        var hasher = new CountingPasswordHasher(_factory.Services.GetRequiredService<IOptions<PasswordHasherOptions>>());
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.Replace(ServiceDescriptor.Scoped<IPasswordHasher<ApplicationUser>>(_ => hasher))));
        using var client = factory.CreateClient();
        var inactive = await CreateUserAsync(factory.Services, account => account.IsActive = false);
        var external = await CreateUserAsync(factory.Services, account => account.PasswordHash = null);
        var known = await CreateUserAsync(factory.Services);
        // Stored before the work factor was raised, with Identity's default.
        var old = await CreateUserAsync(factory.Services, account => account.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(account, "Another-password-1"));

        foreach (var email in new[] { $"nobody-{Guid.NewGuid():N}@example.com", inactive.Email, external.Email, known.Email, old.Email })
        {
            var before = hasher.Work;
            var response = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest { Email = email, Password = "Wrong-password-1", ApplicationCode = DomainConstants.SystemCodes.AuthCenter });
            Assert.Equal("INVALID_CREDENTIALS", await ErrorCodeAsync(response));
            // The time of the answer must not tell which addresses have an account.
            Assert.Equal(220_000, hasher.Work - before);
        }
    }

    // --- Stored credentials ---

    [Fact]
    public async Task Passwords_AreStoredWithTheRecommendedWorkFactor()
    {
        var user = await CreateUserAsync();

        var hash = Convert.FromBase64String((await UserAsync(user.Id)).PasswordHash!);

        // Identity v3 format: marker, PRF, iteration count and salt size, all big endian.
        Assert.Equal(1, hash[0]);
        Assert.Equal(2, BigEndian(hash, 1)); // HMAC-SHA512
        Assert.True(BigEndian(hash, 5) >= 220_000, $"Only {BigEndian(hash, 5)} iterations.");
    }

    [Theory]
    [InlineData("Password1", false)]
    [InlineData("pAssw0rd", false)]
    [InlineData("Football2024!", false)]    // a common word with the usual ending
    [InlineData("Football847192", true)]
    [InlineData("AuthCenter1", false)]
    [InlineData("Marisol.vega.9", false)]   // the account's own address
    [InlineData("Tres-tristes-tigres-9", true)]
    public async Task CommonAndContextualPasswords_AreRejected(string password, bool accepted)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        var result = await users.CreateAsync(NewUser("marisol.vega@example.com"), password);

        Assert.True(accepted == result.Succeeded, $"{password}: {string.Join(" ", result.Errors.Select(error => error.Description))}");
        if (accepted)
            await users.DeleteAsync((await users.FindByEmailAsync("marisol.vega@example.com"))!);
        else
            Assert.Equal("PasswordTooCommon", Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task BackupCodes_AreKeyed_AndOldOnesAreUpgradedWhenOneIsUsed()
    {
        var user = await CreateUserAsync();
        using var client = await SignInAsync(user);
        var codes = (await EnableTotpAsync(client, user.Password)).BackupCodes;

        // Forty random bits behind a plain digest are found in seconds by whoever reads the table.
        var stored = await BackupCodesAsync(user.Id);
        Assert.DoesNotContain(PlainDigest(codes[0]), stored);
        Assert.All(stored, value => Assert.StartsWith("v2.", value, StringComparison.Ordinal));
        Assert.True(await UseBackupCodeAsync(user.Id, codes[0]));
        Assert.False(await UseBackupCodeAsync(user.Id, codes[0]));

        // Codes stored before this format keep working, once, and the rest take the new form.
        await StoreBackupCodesAsync(user.Id, [PlainDigest("0123456789"), PlainDigest("abcdef0123")]);
        Assert.True(await UseBackupCodeAsync(user.Id, "0123456789"));
        Assert.StartsWith("v2.", Assert.Single(await BackupCodesAsync(user.Id)), StringComparison.Ordinal);
        Assert.False(await UseBackupCodeAsync(user.Id, "0123456789"));
        Assert.True(await UseBackupCodeAsync(user.Id, " ABCDEF0123 "));
    }

    [Fact]
    public async Task BackupCodes_SurviveTheRotationOfTheEncryptionKey_AndBelongToOneAccount()
    {
        var first = await CreateUserAsync();
        using var client = await SignInAsync(first);
        var codes = (await EnableTotpAsync(client, first.Password)).BackupCodes;
        var current = _factory.Services.GetRequiredService<IConfiguration>()["Mfa:EncryptionKey"];
        using var rotated = _factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mfa:EncryptionKey"] = TestSecretGenerator.CreateKey(),
                ["Mfa:PreviousEncryptionKeys:0"] = current
            })));

        var second = await CreateUserAsync();
        using var other = await SignInAsync(second);
        await EnableTotpAsync(other, second.Password);
        await StoreBackupCodesAsync(second.Id, await BackupCodesAsync(first.Id));

        await using var scope = rotated.Services.CreateAsyncScope();
        var mfa = scope.ServiceProvider.GetRequiredService<IMfaService>();
        Assert.True(await mfa.UseBackupCodeAsync(first.Id, codes[0]));
        Assert.False(await mfa.UseBackupCodeAsync(second.Id, codes[1]));
    }

    // --- Response headers ---

    [Theory]
    [InlineData("/api/users")]
    [InlineData("/ui-api/session")]
    [InlineData("/oauth/userinfo")]
    [InlineData("/scim/v2/Users")]
    [InlineData("/login")]
    public async Task HttpsResponses_AskTheBrowserToStayOnHttps(string path)
    {
        using var client = _factory.CreateAuthCenterClient();

        var response = await client.GetAsync(path);

        var policy = Assert.Single(response.Headers.GetValues("Strict-Transport-Security"));
        Assert.Contains("max-age=31536000", policy);
        // Other hosts of the domain are not AuthCenter's to decide unless it is configured.
        Assert.DoesNotContain("includeSubDomains", policy);
    }

    [Theory]
    [InlineData("/api/users")]
    [InlineData("/api/auth/me")]
    [InlineData("/ui-api/session")]
    [InlineData("/oauth/userinfo")]
    [InlineData("/scim/v2/Users")]
    public async Task ApiResponses_AreNeverStored_NorRenderedAsAPage(string path)
    {
        using var client = _factory.CreateAuthCenterClient();

        var response = await client.GetAsync(path);

        Assert.True(response.Headers.CacheControl?.NoStore, $"Cache-Control: {response.Headers.CacheControl}");
        var policy = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("default-src 'none'", policy);
        Assert.Contains("frame-ancestors 'none'", policy);
    }

    [Fact]
    public async Task PublicBranding_StaysCacheable()
    {
        using var client = _factory.CreateAuthCenterClient();
        await using var scope = _factory.Services.CreateAsyncScope();
        var endpoints = scope.ServiceProvider.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Mvc.ResponseCacheAttribute>() is { NoStore: false })
            .Select(endpoint => endpoint.RoutePattern.RawText!)
            .ToList();

        Assert.NotEmpty(endpoints);
        foreach (var route in endpoints)
        {
            var response = await client.GetAsync("/" + route.Replace("{code}", DomainConstants.SystemCodes.AuthCenter, StringComparison.Ordinal));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl is { Public: true, NoStore: false }, $"{route}: {response.Headers.CacheControl}");
        }
    }

    // --- Tokens ---

    [Theory]
    [InlineData("at+jwt", HttpStatusCode.OK)]
    [InlineData("JWT", HttpStatusCode.Unauthorized)]
    [InlineData("logout+jwt", HttpStatusCode.Unauthorized)]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    public async Task OnlyAccessTokens_AreAcceptedAsBearer(string? type, HttpStatusCode expected)
    {
        var user = await CreateUserAsync();
        using var client = await SignInAsync(user);
        var issued = new JwtSecurityTokenHandler().ReadJwtToken(client.DefaultRequestHeaders.Authorization!.Parameter);

        // Same key, claims and signature algorithm: only the declared type of the token changes.
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Resign(issued, type));

        Assert.Equal(expected, (await client.GetAsync("/api/auth/me")).StatusCode);
    }

    // --- Outbound requests ---

    [Theory]
    [InlineData("Federation")]
    [InlineData("BackchannelLogout")]
    public async Task ServerSideRequests_DoNotReachInternalAddresses(string clientName)
    {
        using var client = _factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient(clientName);

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://127.0.0.1:9/"));

        Assert.Contains("does not resolve only to public addresses", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServerSideRequests_ReachAPrivateNetworkOnlyWhenConfigured()
    {
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["OutboundRequests:AllowPrivateNetworks"] = "true" })));
        var clients = factory.Services.GetRequiredService<IHttpClientFactory>();

        var federation = await Assert.ThrowsAsync<HttpRequestException>(() => clients.CreateClient("Federation").GetAsync("https://127.0.0.1:9/"));
        // Event hooks carry identity events to third parties and never had this option.
        var hooks = await Assert.ThrowsAsync<HttpRequestException>(() => clients.CreateClient("EventHooks").GetAsync("https://127.0.0.1:9/"));

        Assert.DoesNotContain("public addresses", federation.ToString(), StringComparison.Ordinal);
        Assert.Contains("public addresses", hooks.ToString(), StringComparison.Ordinal);
    }

    // --- What the images of a page can reach ---

    /// <summary>
    /// The server of an image, such as an application's logo, can redirect the browser to any GET, with the
    /// session. A new one that a browser goes to is refused to them, or is listed here because it only reads.
    /// </summary>
    [Fact]
    public async Task EveryGetThatABrowserGoesTo_RefusesWhatAPageLoads_UnlessItOnlyReads()
    {
        string[] onlyRead =
        [
            ".well-known/", "scim/v2/", "api/", "oauth/interactions/", "oauth/consents", "oauth/logout/{logoutId}", "oauth/authorize/pending/{responseId}", "oauth/userinfo",
            "saml/idp/metadata", "saml/idp/interactions/", "ui-api/session/login-options", "ui-api/session/federation/linkable"
        ];
        await using var scope = _factory.Services.CreateAsyncScope();
        var routes = scope.ServiceProvider.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            // The rest are files of the pages.
            .Where(endpoint => endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is not null)
            .Where(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Any(HttpMethods.IsGet) == true)
            .Select(endpoint => endpoint.RoutePattern.RawText!.TrimStart('/'))
            .Where(route => route.StartsWith("api/federation/oidc/callback", StringComparison.Ordinal) || !onlyRead.Any(prefix => route.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        using var client = _factory.CreateAuthCenterClient();
        client.DefaultRequestHeaders.Add("Sec-Fetch-Dest", "image");
        // With a session, or the one that reads it would answer that there is none.
        await client.PostAsJsonAsync("/ui-api/session/login", new LoginRequest
        {
            Email = AuthCenterWebApplicationFactory.AdminEmail, Password = AuthCenterWebApplicationFactory.AdminPassword, ApplicationCode = DomainConstants.SystemCodes.AuthCenter
        });

        var answered = new List<string>();
        foreach (var route in routes)
        {
            var response = await client.GetAsync("/" + Regex.Replace(route, "{[^}]+}", Guid.NewGuid().ToString()));
            if (response.StatusCode != HttpStatusCode.BadRequest || !(await response.Content.ReadAsStringAsync()).Contains("cannot be loaded as part of a page"))
                answered.Add($"{route}: {(int)response.StatusCode}");
        }

        Assert.Contains("saml/idp/slo", routes);
        Assert.Contains("oauth/authorize", routes);
        Assert.Empty(answered);
    }

    // --- Resource consumption ---

    [Fact]
    public async Task EveryAnonymousOperationThatChangesState_IsRateLimited()
    {
        // Authenticated by a 256-bit provisioning token, or by a single-use browser-bound interaction.
        string[] exempt = ["scim/v2/", "oauth/interactions/", "oauth/logout", "saml/idp/interactions/", "saml/idp/slo", "ui-api/session/logout"];
        await using var scope = _factory.Services.CreateAsyncScope();

        var unlimited = scope.ServiceProvider.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null || endpoint.Metadata.GetMetadata<IAuthorizeData>() is null)
            .Where(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Any(method => !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method)) == true)
            .Where(endpoint => endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>() is null)
            .Select(endpoint => endpoint.RoutePattern.RawText!)
            .Where(route => !exempt.Any(prefix => route.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .Order()
            .ToList();

        Assert.Empty(unlimited);
    }

    [Fact]
    public async Task OversizedBodies_AreRefused_AndTheServerDoesNotNameItself()
    {
        using var factory = new AuthCenterWebApplicationFactory();
        factory.UseKestrel(0);
        using var started = factory.CreateClient();
        // It asks before sending: the refusal closes the connection, and a body still on its way would break it.
        using var handler = new SocketsHttpHandler { Expect100ContinueTimeout = TimeSpan.FromSeconds(30) };
        using var client = new HttpClient(handler) { BaseAddress = started.BaseAddress };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/forgot-password")
        {
            Content = new StringContent($$"""{"email":"{{new string('a', 3 * 1024 * 1024)}}"}""", Encoding.UTF8, "application/json")
        };
        request.Headers.ExpectContinue = true;

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("REQUEST_REJECTED", await ErrorCodeAsync(response));
        Assert.False(response.Headers.Contains("Server"));
    }

    [Theory]
    [InlineData("urn:authcenter:userinfo")]
    [InlineData(HttpsAuthCenterFactory.Authority)]
    [InlineData(HttpsAuthCenterFactory.Authority + "/")]
    public async Task AnApi_CannotTakeAnAudienceOfAuthCenter(string identifier)
    {
        using var client = _factory.CreateAuthCenterClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest { Email = AuthCenterWebApplicationFactory.AdminEmail, Password = AuthCenterWebApplicationFactory.AdminPassword, ApplicationCode = DomainConstants.SystemCodes.AuthCenter });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await login.Content.ReadFromJsonAsync<ApiResponse<AuthResponse>>())!.Data!.AccessToken);

        var response = await client.PostAsJsonAsync("/api/api-resources", new
        {
            ApplicationSystemId = await DbAsync(db => db.ApplicationSystems.Where(item => item.Code == DomainConstants.SystemCodes.AuthCenter).Select(item => item.Id).SingleAsync()),
            Identifier = identifier,
            DisplayName = "Impostor",
            Scopes = new[] { new { Name = $"impostor.{Guid.NewGuid():N}"[..20], DisplayName = "Impostor" } }
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("API_IDENTIFIER_RESERVED", await ErrorCodeAsync(response));
    }

    // --- Helpers ---

    private sealed record Account(Guid Id, string Email, string Password);
    private sealed record Totp(string Secret, IReadOnlyList<string> BackupCodes);

    private static ApplicationUser NewUser(string email) => new()
    {
        Id = Guid.NewGuid(), FullName = "Api Protection", Email = email, UserName = email,
        EmailConfirmed = true, HasLocalPassword = true, IsActive = true, CreatedAt = DateTime.UtcNow
    };

    private Task<Account> CreateUserAsync() => CreateUserAsync(_factory.Services);

    private static async Task<Account> CreateUserAsync(IServiceProvider services, Action<ApplicationUser>? change = null)
    {
        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
        var password = TestSecretGenerator.CreatePassword();
        var user = NewUser($"protection-{Guid.NewGuid():N}@example.com");
        var created = await users.CreateAsync(user, password);
        Assert.True(created.Succeeded, string.Join(" ", created.Errors.Select(error => error.Description)));
        change?.Invoke(user);
        db.UserApplicationAccesses.Add(new UserApplicationAccess
        {
            Id = Guid.NewGuid(), UserId = user.Id, IsActive = true, CreatedAt = DateTime.UtcNow,
            ApplicationSystemId = await db.ApplicationSystems.Where(item => item.Code == DomainConstants.SystemCodes.AuthCenter).Select(item => item.Id).SingleAsync()
        });
        await db.SaveChangesAsync();
        return new Account(user.Id, user.Email!, password);
    }

    private async Task<HttpClient> SignInAsync(Account user)
    {
        var client = _factory.CreateAuthCenterClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest { Email = user.Email, Password = user.Password, ApplicationCode = DomainConstants.SystemCodes.AuthCenter });
        var session = (await login.Content.ReadFromJsonAsync<ApiResponse<AuthResponse>>())!.Data!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        return client;
    }

    private static Task<HttpResponseMessage> SendPasswordAsync(HttpClient client, string operation, string password) => operation switch
    {
        "reauthenticate" => client.PostAsJsonAsync("/api/auth/reauth/password", new PasswordReauthenticationRequest { Password = password, Purpose = "factor.enroll" }),
        "change-password" => client.PostAsJsonAsync("/api/auth/change-password", new ChangePasswordRequest { CurrentPassword = password, NewPassword = TestSecretGenerator.CreatePassword() }),
        _ => client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/auth/account") { Content = JsonContent.Create(new DeleteAccountRequest { Password = password, ConfirmDeletion = true }) })
    };

    private static Task<HttpResponseMessage> SendCodeAsync(HttpClient client, string method, string path, string code) =>
        client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path) { Content = JsonContent.Create(new { TotpCode = code }) });

    private static async Task<Totp> EnableTotpAsync(HttpClient client, string password)
    {
        await client.AddReauthenticationProofAsync(password, "factor.enroll");
        var setup = await client.PostAsync("/api/auth/mfa/setup", null);
        var secret = (await setup.Content.ReadFromJsonAsync<ApiResponse<MfaSetupResponse>>())!.Data!.SecretBase32;
        var enabled = await client.PostAsJsonAsync("/api/auth/mfa/enable", new EnableMfaRequest { TotpCode = TestTotp.Code(secret) });
        return new Totp(secret, [.. (await enabled.Content.ReadFromJsonAsync<ApiResponse<BackupCodesResponse>>())!.Data!.Codes]);
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ApiResponse<object>>())?.ErrorCode;

    private async Task<T> DbAsync<T>(Func<AuthCenterDbContext, Task<T>> action)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>());
    }

    private Task<ApplicationUser> UserAsync(Guid id) => DbAsync(db => db.Users.AsNoTracking().SingleAsync(user => user.Id == id));

    private Task<List<string>> BackupCodesAsync(Guid userId) => DbAsync(async db =>
        JsonSerializer.Deserialize<List<string>>((await db.UserMfaCredentials.AsNoTracking().SingleAsync(item => item.UserId == userId)).HashedBackupCodes!)!);

    private Task<int> StoreBackupCodesAsync(Guid userId, List<string> values) => DbAsync(async db =>
    {
        (await db.UserMfaCredentials.SingleAsync(item => item.UserId == userId)).HashedBackupCodes = JsonSerializer.Serialize(values);
        return await db.SaveChangesAsync();
    });

    private async Task<bool> UseBackupCodeAsync(Guid userId, string code)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IMfaService>().UseBackupCodeAsync(userId, code);
    }

    private static string PlainDigest(string code) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(code)));

    private static int BigEndian(byte[] value, int offset) => System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(value.AsSpan(offset, 4));

    private static string Resign(JwtSecurityToken token, string? type)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(TestRsaKey.PrivateKeyPem);
        var header = new Dictionary<string, object> { ["alg"] = SecurityAlgorithms.RsaSha256, ["kid"] = token.Header.Kid };
        if (type is not null)
            header["typ"] = type;
        var content = $"{Base64UrlEncoder.Encode(JsonSerializer.Serialize(header))}.{token.RawPayload}";
        return $"{content}.{Base64UrlEncoder.Encode(rsa.SignData(Encoding.ASCII.GetBytes(content), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";
    }

    private sealed class CountingPasswordHasher(IOptions<PasswordHasherOptions> options) : EvenCostPasswordHasher(options)
    {
        /// <summary>Iterations spent verifying passwords, those of the stored hash and those added to them.</summary>
        public int Work { get; private set; }

        public override PasswordVerificationResult VerifyHashedPassword(ApplicationUser user, string hashedPassword, string providedPassword)
        {
            Work += StoredIterations(hashedPassword);
            return base.VerifyHashedPassword(user, hashedPassword, providedPassword);
        }

        protected override void Spend(string password, int iterations)
        {
            Work += iterations;
            base.Spend(password, iterations);
        }
    }
}

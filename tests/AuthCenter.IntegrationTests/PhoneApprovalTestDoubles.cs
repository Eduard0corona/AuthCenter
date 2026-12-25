using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Contracts.Responses;
using AuthCenter.Contracts.Responses.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;

namespace AuthCenter.IntegrationTests;

/// <summary>AuthCenter with push keys, a push service that records, stubbed biometrics and a clock tests can move.</summary>
public sealed class PhoneApprovalFactory : HttpsAuthCenterFactory
{
    public FakePushSender Push { get; } = new();
    public OffsetClock Clock { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(VapidSettings().Select(item => KeyValuePair.Create(item.Key, (string?)item.Value))));
        builder.ConfigureServices(services => UseDoubles(services, Push, Clock));
    }

    public static IReadOnlyDictionary<string, string> VapidSettings()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = key.ExportParameters(includePrivateParameters: true);
        return new Dictionary<string, string>
        {
            ["PhoneApproval:VapidSubject"] = "mailto:security@example.com",
            ["PhoneApproval:VapidPublicKey"] = Base64UrlEncoder.Encode([0x04, .. parameters.Q.X!, .. parameters.Q.Y!]),
            ["PhoneApproval:VapidPrivateKey"] = Base64UrlEncoder.Encode(parameters.D!)
        };
    }

    public static void UseDoubles(IServiceCollection services, FakePushSender push, OffsetClock clock)
    {
        services.RemoveAll<IPushNotificationSender>();
        services.AddSingleton<IPushNotificationSender>(push);
        services.RemoveAll<IDateTimeProvider>();
        services.AddSingleton<IDateTimeProvider>(clock);
        services.RemoveAll<IPasskeyService>();
        services.AddScoped<PasskeyService>();
        services.AddScoped<IPasskeyService>(provider => new FakePasskeys(provider.GetRequiredService<PasskeyService>()));
    }

    public HttpClient CreateBrowser() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri(Authority),
        AllowAutoRedirect = false,
        HandleCookies = true
    });

    /// <summary>A user with access to AuthCenter, two-step verification on, and a client signed in as them.</summary>
    public async Task<PhoneUser> CreateUserAsync(bool mfa = true)
    {
        var email = $"phone-{Guid.NewGuid():N}@example.com";
        var password = TestSecretGenerator.CreatePassword();
        Guid userId;
        await using (var scope = Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser
            {
                Id = Guid.NewGuid(), FullName = "Phone User", Email = email, UserName = email, EmailConfirmed = true,
                HasLocalPassword = true, IsActive = true, CreatedAt = DateTime.UtcNow
            };
            Assert.True((await users.CreateAsync(user, password)).Succeeded);
            var applicationId = await db.ApplicationSystems.Where(item => item.Code == DomainConstants.SystemCodes.AuthCenter).Select(item => item.Id).SingleAsync();
            db.UserApplicationAccesses.Add(new UserApplicationAccess { Id = Guid.NewGuid(), UserId = user.Id, ApplicationSystemId = applicationId, IsActive = true, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
            userId = user.Id;
        }

        var client = CreateAuthCenterClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest { Email = email, Password = password, ApplicationCode = DomainConstants.SystemCodes.AuthCenter });
        var auth = (await login.Content.ReadFromJsonAsync<ApiResponse<AuthResponse>>())!.Data!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        var secret = string.Empty;
        if (mfa)
        {
            await client.AddReauthenticationProofAsync(password, "factor.enroll");
            secret = (await PhoneHttp.DataAsync(await client.PostAsync("/api/auth/mfa/setup", null))).GetProperty("secretBase32").GetString()!;
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/auth/mfa/enable", new EnableMfaRequest { TotpCode = TestTotp.Code(secret) })).StatusCode);
        }
        return new PhoneUser(userId, email, password, secret, client);
    }

    public async Task<string> CreatePairingCodeAsync(PhoneUser user)
    {
        await user.Client.AddReauthenticationProofAsync(user.Password, "factor.enroll");
        var data = await PhoneHttp.DataAsync(await user.Client.PostAsync("/api/auth/approval-devices/pairing", null));
        Assert.Equal(600, data.GetProperty("expiresIn").GetInt32());
        return data.GetProperty("code").GetString()!;
    }

    /// <summary>A phone's browser, linked to the user.</summary>
    public async Task<HttpClient> LinkPhoneAsync(PhoneUser user)
    {
        var phone = CreateBrowser();
        var linked = await PhoneHttp.CompleteAsync(phone, await CreatePairingCodeAsync(user), user);
        Assert.True(linked.IsSuccessStatusCode, await linked.Content.ReadAsStringAsync());
        return phone;
    }

    public async Task<T> QueryAsync<T>(Func<AuthCenterDbContext, Task<T>> query)
    {
        await using var scope = Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>());
    }

    internal async Task<IReadOnlyList<OutboxMail>> MailToAsync(PhoneUser user)
    {
        await using var scope = Services.CreateAsyncScope();
        return (await OutboxMail.ReadAsync(scope.ServiceProvider)).Where(mail => string.Equals(mail.ToEmail, user.Email, StringComparison.OrdinalIgnoreCase)).ToList();
    }
}

public sealed record PhoneUser(Guid Id, string Email, string Password, string TotpSecret, HttpClient Client);

internal static class PhoneHttp
{
    public const string CookieName = "__Host-AuthCenter.Phone";

    public static string Biometrics(Guid userId) => JsonSerializer.Serialize(new { stubUser = userId });

    public static string NewEndpoint() => $"https://fcm.googleapis.com/fcm/send/{Guid.NewGuid():N}";

    public static PushSubscriptionDto Subscription(string? endpoint = null) => new()
    {
        Endpoint = endpoint ?? NewEndpoint(),
        P256dh = Base64UrlEncoder.Encode([0x04, .. RandomNumberGenerator.GetBytes(64)]),
        Auth = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16))
    };

    public static Task<HttpResponseMessage> CompleteAsync(HttpClient phone, string code, PhoneUser user, string? endpoint = null, string? credential = null) =>
        phone.PostAsJsonAsync("/ui-api/device/pairing/complete", new CompletePhonePairingRequest
        {
            Code = code,
            CredentialJson = credential ?? Biometrics(user.Id),
            Name = "Android",
            Subscription = Subscription(endpoint)
        });

    public static async Task<string?> ErrorAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ApiResponse<object>>())?.ErrorCode;

    public static async Task<JsonElement> DataAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("data").Clone();
    }
}

public sealed class OffsetClock : IDateTimeProvider
{
    public TimeSpan Offset { get; set; }
    public DateTime UtcNow => DateTime.UtcNow + Offset;
}

public sealed class FakePushSender : IPushNotificationSender
{
    public ConcurrentQueue<(PushTarget Target, string Payload)> Sent { get; } = new();
    public PushDeliveryResult Result { get; set; } = PushDeliveryResult.Delivered;

    public bool IsAllowedEndpoint(string? endpoint) => endpoint?.StartsWith("https://fcm.googleapis.com/", StringComparison.Ordinal) == true;

    public Task<PushDeliveryResult> SendAsync(PushTarget target, string payloadJson, TimeSpan timeToLive, CancellationToken ct = default)
    {
        Sent.Enqueue((target, payloadJson));
        return Task.FromResult(Result);
    }
}

/// <summary>Accepts <c>{"stubUser":"id"}</c> as that user's fingerprint; anything else goes to the real service.</summary>
public sealed class FakePasskeys(IPasskeyService inner) : IPasskeyService
{
    public Task<OperationResult<PasskeyOptionsResponse>> GetRegistrationOptionsAsync(Guid userId, CancellationToken ct = default) => inner.GetRegistrationOptionsAsync(userId, ct);
    public Task<IReadOnlyList<PasskeyCredentialDto>> GetAllAsync(Guid userId, CancellationToken ct = default) => inner.GetAllAsync(userId, ct);
    public Task<OperationResult> RenameAsync(Guid userId, string credentialId, RenamePasskeyRequest request, CancellationToken ct = default) => inner.RenameAsync(userId, credentialId, request, ct);
    public Task<OperationResult> RemoveAsync(Guid userId, string credentialId, CancellationToken ct = default) => inner.RemoveAsync(userId, credentialId, ct);
    public Task<OperationResult<PasskeyOptionsResponse>> GetLoginOptionsAsync(BeginPasskeyLoginRequest request, CancellationToken ct = default) => inner.GetLoginOptionsAsync(request, ct);
    public Task<OperationResult<AuthResponse>> LoginAsync(CompletePasskeyLoginRequest request, string? ipAddress, string? userAgent, CancellationToken ct = default) => inner.LoginAsync(request, ipAddress, userAgent, ct);

    public Task<OperationResult<PasskeyCredentialDto>> RegisterAsync(Guid userId, RegisterPasskeyRequest request, string? ipAddress, string? userAgent, CancellationToken ct = default) =>
        IsStub(userId, request.CredentialJson)
            ? Task.FromResult(OperationResult<PasskeyCredentialDto>.Success(new PasskeyCredentialDto()))
            : inner.RegisterAsync(userId, request, ipAddress, userAgent, ct);

    public Task<JsonElement?> GetAssertionOptionsAsync(Guid userId, CancellationToken ct = default) =>
        Task.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(new { challenge = "stub" }));

    public async Task<bool> VerifyAssertionAsync(Guid userId, string credentialJson, CancellationToken ct = default) =>
        IsStub(userId, credentialJson) || await inner.VerifyAssertionAsync(userId, credentialJson, ct);

    private static bool IsStub(Guid userId, string credentialJson) => credentialJson == PhoneHttp.Biometrics(userId);
}

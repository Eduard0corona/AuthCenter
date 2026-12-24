using System.Security.Cryptography;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Contracts.Responses.Auth;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Settings;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services;

public sealed class ApprovalDeviceService : IApprovalDeviceService
{
    private const string PairingPurpose = "phone_pairing";
    private const string CodeAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    private const int CodeLength = 8;
    private const int MaxPhonesPerUser = 5;
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);

    private readonly AuthCenterDbContext _db;
    private readonly ITransientStateStore _state;
    private readonly ITokenService _tokens;
    private readonly IPasskeyService _passkeys;
    private readonly IPushNotificationSender _push;
    private readonly IEmailService _email;
    private readonly IAuditService _audit;
    private readonly IDateTimeProvider _clock;
    private readonly PhoneApprovalSettings _settings;

    public ApprovalDeviceService(
        AuthCenterDbContext db,
        ITransientStateStore state,
        ITokenService tokens,
        IPasskeyService passkeys,
        IPushNotificationSender push,
        IEmailService email,
        IAuditService audit,
        IDateTimeProvider clock,
        IOptions<PhoneApprovalSettings> settings)
    {
        _db = db;
        _state = state;
        _tokens = tokens;
        _passkeys = passkeys;
        _push = push;
        _email = email;
        _audit = audit;
        _clock = clock;
        _settings = settings.Value;
    }

    public async Task<bool> IsAvailableAsync(Guid userId, CancellationToken ct = default) =>
        _settings.IsConfigured &&
        await _db.UserApprovalDevices.AnyAsync(device => device.UserId == userId, ct) &&
        await HasMfaAsync(userId, ct);

    public async Task<ApprovalDevicesDto> GetAllAsync(Guid userId, CancellationToken ct = default) => new()
    {
        Configured = _settings.IsConfigured,
        Devices = await _db.UserApprovalDevices
            .AsNoTracking()
            .Where(device => device.UserId == userId)
            .OrderByDescending(device => device.LastUsedAt ?? device.CreatedAt)
            .Select(device => new ApprovalDeviceDto
            {
                Id = device.Id,
                Name = device.Name,
                CreatedAt = device.CreatedAt,
                LastUsedAt = device.LastUsedAt,
                NotificationsEnabled = device.PushEndpoint != null
            })
            .ToListAsync(ct)
    };

    public async Task<OperationResult<PairingCodeResponse>> CreatePairingCodeAsync(Guid userId, CancellationToken ct = default)
    {
        var refused = await RefusalAsync(userId, currentDeviceId: null, ct);
        if (refused is not null)
            return OperationResult<PairingCodeResponse>.Failure(refused.ErrorCode, refused.Message);

        var code = RandomNumberGenerator.GetString(CodeAlphabet, CodeLength);
        await _state.SetAsync(PairingPurpose, _tokens.HashToken(code), userId.ToString("N"), _clock.UtcNow.Add(CodeLifetime), ct);
        return OperationResult<PairingCodeResponse>.Success(new PairingCodeResponse { Code = code, ExpiresIn = (int)CodeLifetime.TotalSeconds });
    }

    public async Task<OperationResult<PasskeyOptionsResponse>> GetPairingOptionsAsync(BeginPhonePairingRequest request, string? deviceToken, CancellationToken ct = default)
    {
        var checkedCode = await CheckCodeAsync(request.Code, deviceToken, ct);
        if (!checkedCode.IsSuccess)
            return OperationResult<PasskeyOptionsResponse>.Failure(checkedCode.ErrorCode, checkedCode.Message);
        if (!request.UseExistingPasskey)
            return await _passkeys.GetRegistrationOptionsAsync(checkedCode.Data!.UserId, ct);

        return await _passkeys.GetAssertionOptionsAsync(checkedCode.Data!.UserId, ct) is { } options
            ? OperationResult<PasskeyOptionsResponse>.Success(new PasskeyOptionsResponse { PublicKey = options })
            : OperationResult<PasskeyOptionsResponse>.Failure("PASSKEY_NOT_ENROLLED", "No passkey is enrolled for this account.");
    }

    public async Task<OperationResult<string>> CompletePairingAsync(CompletePhonePairingRequest request, string? deviceToken, string? ipAddress, string? userAgent, CancellationToken ct = default)
    {
        // Everything the code is not needed for comes first: a mistake there must not spend it.
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 100)
            return OperationResult<string>.Failure("INVALID_PHONE_NAME", "A name of at most 100 characters is required.");
        if (!IsValid(request.Subscription))
            return OperationResult<string>.Failure("INVALID_PUSH_SUBSCRIPTION", "The push subscription is not from a supported push service.");
        var checkedCode = await CheckCodeAsync(request.Code, deviceToken, ct);
        if (!checkedCode.IsSuccess)
            return OperationResult<string>.Failure(checkedCode.ErrorCode, checkedCode.Message);
        var (userId, current) = checkedCode.Data!;
        if (await _state.TakeAsync(PairingPurpose, HashCode(request.Code), ct) is null)
            return InvalidCode<string>();

        var confirmed = await ConfirmAsync(userId, request, name, ipAddress, userAgent, ct);
        if (!confirmed.IsSuccess)
        {
            await _audit.LogAsync("PHONE_LINK_FAILED", userId, ipAddress: ipAddress, userAgent: userAgent, ct: ct);
            return OperationResult<string>.Failure(confirmed.ErrorCode, confirmed.Message);
        }

        if (current is not null)
            _db.UserApprovalDevices.Remove(current);
        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var device = new UserApprovalDevice
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Name = name,
            TokenHash = _tokens.HashToken(token),
            CreatedAt = _clock.UtcNow
        };
        Apply(device, request.Subscription);
        _db.UserApprovalDevices.Add(device);
        await _db.SaveChangesAsync(ct);

        await _audit.LogAsync("PHONE_LINKED", userId, entityName: "ApprovalDevice", entityId: device.Id.ToString(), ipAddress: ipAddress, userAgent: userAgent, ct: ct);
        var user = await _db.Users.AsNoTracking().FirstAsync(item => item.Id == userId, ct);
        if (!string.IsNullOrWhiteSpace(user.Email))
            await _email.SendSecurityNoticeAsync(user.Email, user.FullName, "Phone linked",
                $"The phone \"{name}\" can now approve sign-ins to your account. If this was not you, change your password and remove the phone and its passkey, which signs in without a password.", ct);
        return OperationResult<string>.Success(token);
    }

    public async Task<UserApprovalDevice?> FindAsync(string? deviceToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceToken))
            return null;
        var hash = _tokens.HashToken(deviceToken);
        return await _db.UserApprovalDevices
            .Include(device => device.User)
            .FirstOrDefaultAsync(device => device.TokenHash == hash && device.User.IsActive && device.User.DeletedAt == null, ct);
    }

    public async Task<OperationResult> UpdateSubscriptionAsync(string? deviceToken, PushSubscriptionDto subscription, CancellationToken ct = default)
    {
        if (!IsValid(subscription))
            return OperationResult.Failure("INVALID_PUSH_SUBSCRIPTION", "The push subscription is not from a supported push service.");
        if (await FindAsync(deviceToken, ct) is not { } device)
            return NotLinked();
        Apply(device, subscription);
        await _db.SaveChangesAsync(ct);
        return OperationResult.Success();
    }

    public async Task<OperationResult> RemoveAsync(Guid userId, Guid deviceId, CancellationToken ct = default)
    {
        var device = await _db.UserApprovalDevices.FirstOrDefaultAsync(item => item.Id == deviceId && item.UserId == userId, ct);
        return device is null ? OperationResult.Failure("PHONE_NOT_FOUND", "Phone not found.") : await RemoveAsync(device, ct);
    }

    public async Task<OperationResult> RemoveCurrentAsync(string? deviceToken, CancellationToken ct = default) =>
        await FindAsync(deviceToken, ct) is { } device ? await RemoveAsync(device, ct) : NotLinked();

    private async Task<OperationResult> RemoveAsync(UserApprovalDevice device, CancellationToken ct)
    {
        _db.UserApprovalDevices.Remove(device);
        await _db.SaveChangesAsync(ct);
        await _audit.LogAsync("PHONE_UNLINKED", device.UserId, entityName: "ApprovalDevice", entityId: device.Id.ToString(), ct: ct);
        return OperationResult.Success();
    }

    /// <summary>The user a code belongs to and the link this phone would replace.</summary>
    private async Task<OperationResult<PairingTarget>> CheckCodeAsync(string? code, string? deviceToken, CancellationToken ct)
    {
        if (!Guid.TryParse(await _state.GetAsync(PairingPurpose, HashCode(code), ct), out var userId))
            return InvalidCode<PairingTarget>();
        var current = await FindAsync(deviceToken, ct);
        if (current is not null && current.UserId != userId)
            return OperationResult<PairingTarget>.Failure("PHONE_ALREADY_LINKED", "This phone is linked to another account. Unlink it first.");
        var refused = await RefusalAsync(userId, current?.Id, ct);
        return refused is null
            ? OperationResult<PairingTarget>.Success(new PairingTarget(userId, current))
            : OperationResult<PairingTarget>.Failure(refused.ErrorCode, refused.Message);
    }

    private async Task<OperationResult?> RefusalAsync(Guid userId, Guid? currentDeviceId, CancellationToken ct)
    {
        if (!_settings.IsConfigured)
            return OperationResult.Failure("PHONE_APPROVAL_NOT_CONFIGURED", "Phone approval is not configured.");
        if (!await _db.Users.AnyAsync(user => user.Id == userId && user.IsActive && user.DeletedAt == null, ct))
            return OperationResult.Failure("USER_NOT_FOUND", "Active user not found.");
        // A phone complements two-step verification: losing it must never leave the user without a way in.
        if (!await HasMfaAsync(userId, ct))
            return OperationResult.Failure("MFA_NOT_ENABLED", "MFA is not enabled.");
        return await _db.UserApprovalDevices.CountAsync(device => device.UserId == userId && device.Id != currentDeviceId, ct) >= MaxPhonesPerUser
            ? OperationResult.Failure("PHONE_LIMIT_REACHED", "The maximum number of linked phones has been reached.")
            : null;
    }

    private async Task<OperationResult> ConfirmAsync(Guid userId, CompletePhonePairingRequest request, string name, string? ipAddress, string? userAgent, CancellationToken ct)
    {
        if (request.UseExistingPasskey)
            return await _passkeys.VerifyAssertionAsync(userId, request.CredentialJson, ct)
                ? OperationResult.Success()
                : OperationResult.Failure("INVALID_PASSKEY_ASSERTION", "A user-verified passkey is required.");
        var registered = await _passkeys.RegisterAsync(userId, new RegisterPasskeyRequest { CredentialJson = request.CredentialJson, Name = name }, ipAddress, userAgent, ct);
        return registered.IsSuccess ? OperationResult.Success() : OperationResult.Failure(registered.ErrorCode, registered.Message);
    }

    private Task<bool> HasMfaAsync(Guid userId, CancellationToken ct) =>
        _db.UserMfaCredentials.AnyAsync(credential => credential.UserId == userId && credential.IsEnabled, ct);

    private bool IsValid(PushSubscriptionDto? subscription) =>
        subscription is not null &&
        subscription.Endpoint?.Length <= 2048 &&
        _push.IsAllowedEndpoint(subscription.Endpoint) &&
        DecodesTo(subscription.P256dh, 65) &&
        DecodesTo(subscription.Auth, 16);

    private static bool DecodesTo(string? value, int bytes)
    {
        try
        {
            return value?.Length <= 128 && WebEncoders.Base64UrlDecode(value).Length == bytes;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static void Apply(UserApprovalDevice device, PushSubscriptionDto subscription)
    {
        device.PushEndpoint = subscription.Endpoint;
        device.PushP256dh = subscription.P256dh;
        device.PushAuth = subscription.Auth;
    }

    /// <summary>People type the code: case, spaces and hyphens do not matter.</summary>
    private string HashCode(string? code) =>
        _tokens.HashToken(string.Concat((code ?? string.Empty).Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant());

    private static OperationResult<T> InvalidCode<T>() =>
        OperationResult<T>.Failure("INVALID_PAIRING_CODE", "The code is invalid, expired, or already used.");

    private static OperationResult NotLinked() => OperationResult.Failure("PHONE_NOT_LINKED", "This phone is not linked to an account.");

    private sealed record PairingTarget(Guid UserId, UserApprovalDevice? Current);
}

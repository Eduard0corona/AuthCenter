using System.Security.Cryptography;
using System.Text.Json;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Contracts.Responses.Auth;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services;

public sealed class PhoneApprovalService : IPhoneApprovalService
{
    private const string Pending = "pending";
    private const string Approved = "approved";
    private const string Denied = "denied";
    private const string Mismatch = "mismatch";
    private const string Expired = "expired";

    private const string RequestPurpose = "phone_request";
    private const string SignInPurpose = "phone_request_signin";
    private const string UserPurpose = "phone_request_user";
    private const string ResultPurpose = "phone_request_result";
    private const string DecidedPurpose = "phone_request_decided";
    private const string NumberAttemptsPurpose = "phone_request_numbers";
    private const string CeremonyPurpose = "phone_ceremony";
    private const string PausedPurpose = "phone_paused";
    private const string StartsPurpose = "phone_requests";

    private const int MaxNumberAttempts = 2;
    private const int MaxStarts = 5;
    private static readonly TimeSpan StartsWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RequestLifetime = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan PauseAfterDenial = TimeSpan.FromMinutes(15);

    private readonly AuthCenterDbContext _db;
    private readonly ITransientStateStore _state;
    private readonly ITokenService _tokens;
    private readonly IApprovalDeviceService _devices;
    private readonly IPasskeyService _passkeys;
    private readonly IPushNotificationSender _push;
    private readonly IApplicationService _applications;
    private readonly IEmailService _email;
    private readonly IAuditService _audit;
    private readonly IDateTimeProvider _clock;
    private readonly PhoneApprovalSettings _settings;
    private readonly MfaSettings _mfa;

    public PhoneApprovalService(
        AuthCenterDbContext db,
        ITransientStateStore state,
        ITokenService tokens,
        IApprovalDeviceService devices,
        IPasskeyService passkeys,
        IPushNotificationSender push,
        IApplicationService applications,
        IEmailService email,
        IAuditService audit,
        IDateTimeProvider clock,
        IOptions<PhoneApprovalSettings> settings,
        IOptions<MfaSettings> mfa)
    {
        _db = db;
        _state = state;
        _tokens = tokens;
        _devices = devices;
        _passkeys = passkeys;
        _push = push;
        _applications = applications;
        _email = email;
        _audit = audit;
        _clock = clock;
        _settings = settings.Value;
        _mfa = mfa.Value;
    }

    public async Task<OperationResult<PhoneApprovalStartedDto>> StartAsync(string mfaPendingToken, string? ipAddress, string? userAgent, CancellationToken ct = default)
    {
        var signIn = _tokens.ValidateMfaPendingToken(mfaPendingToken);
        if (signIn is null)
            return OperationResult<PhoneApprovalStartedDto>.Failure("INVALID_MFA_TOKEN", "MFA token is invalid or expired.");
        if (await _state.IsConsumedAsync(MfaStatePurposes.SignInStep, signIn.TokenId, ct))
            return OperationResult<PhoneApprovalStartedDto>.Failure("TOKEN_ALREADY_USED", "MFA token has already been used.");
        var application = await _applications.GetByCodeAsync(signIn.ApplicationCode, ct);
        if (application is null || !await _devices.IsAvailableAsync(signIn.UserId, ct))
            return OperationResult<PhoneApprovalStartedDto>.Failure("PHONE_APPROVAL_UNAVAILABLE", "No linked phone can approve this sign-in.");

        // Whoever knows the password reaches this point: they must not be able to keep the owner's
        // phone ringing until a tired tap lets them in.
        var now = _clock.UtcNow;
        if (await _state.IsConsumedAsync(PausedPurpose, Key(signIn.UserId), ct) ||
            await SecondFactorAttempts.ReserveAsync(_state, StartsPurpose, Key(signIn.UserId), MaxStarts, now.Add(StartsWindow), ct) is null)
        {
            await _audit.LogAsync("MFA_PHONE_APPROVAL_THROTTLED", signIn.UserId, application.Code, ipAddress: ipAddress, userAgent: userAgent, ct: ct);
            return OperationResult<PhoneApprovalStartedDto>.Failure("PHONE_APPROVAL_PAUSED", "Too many requests were sent to the phone. Use a code instead.");
        }

        var request = new SignInRequest(
            Guid.NewGuid(),
            signIn.UserId,
            signIn.TokenId,
            application.Code,
            application.Name,
            RandomNumberGenerator.GetInt32(10, 100),
            userAgent?.Length > 512 ? userAgent[..512] : userAgent,
            ipAddress,
            now);
        var expiresAt = now.Add(RequestLifetime);
        await _state.SetAsync(RequestPurpose, Key(request.Id), JsonSerializer.Serialize(request), expiresAt, ct);
        // Outlives the request, so a decision in its last second still reaches the browser that waits.
        await _state.SetAsync(SignInPurpose, request.SignInId, Key(request.Id), expiresAt.Add(RequestLifetime), ct);
        // The last one written is the only one the phone shows and accepts.
        await _state.SetAsync(UserPurpose, Key(request.UserId), Key(request.Id), expiresAt, ct);

        var notified = await NotifyAsync(request, ct);
        await _audit.LogAsync("MFA_PHONE_APPROVAL_SENT", request.UserId, request.ApplicationCode, ipAddress: ipAddress, userAgent: userAgent, metadata: new { requestId = request.Id, notified }, ct: ct);
        return OperationResult<PhoneApprovalStartedDto>.Success(new PhoneApprovalStartedDto { Number = request.Number, ExpiresIn = (int)RequestLifetime.TotalSeconds });
    }

    public async Task<string> GetStatusAsync(string mfaPendingToken, CancellationToken ct = default)
    {
        if (_tokens.ValidateMfaPendingToken(mfaPendingToken) is not { } signIn ||
            await _state.GetAsync(SignInPurpose, signIn.TokenId, ct) is not { } requestId)
            return Expired;
        if (await _state.GetAsync(ResultPurpose, requestId, ct) is { } result)
            return result;
        return await _state.GetAsync(UserPurpose, Key(signIn.UserId), ct) == requestId &&
            !await _state.IsConsumedAsync(MfaStatePurposes.SignInStep, signIn.TokenId, ct)
                ? Pending
                : Expired;
    }

    public async Task<PhoneStateDto> GetPhoneStateAsync(string? deviceToken, CancellationToken ct = default)
    {
        var vapidPublicKey = _settings.IsConfigured ? _settings.VapidPublicKey : null;
        if (await _devices.FindAsync(deviceToken, ct) is not { } device)
            return new PhoneStateDto { VapidPublicKey = vapidPublicKey };

        var request = await FindRequestAsync(device.UserId, ct);
        return new PhoneStateDto
        {
            Linked = true,
            Name = device.Name,
            Email = device.User.Email,
            NotificationsEnabled = device.PushEndpoint is not null,
            VapidPublicKey = vapidPublicKey,
            Request = request is null ? null : new PendingSignInDto
            {
                Id = request.Id,
                ApplicationName = request.ApplicationName,
                UserAgent = request.UserAgent,
                IpAddress = request.IpAddress,
                CreatedAt = request.CreatedAt,
                ExpiresIn = Math.Max(0, (int)(request.CreatedAt.Add(RequestLifetime) - _clock.UtcNow).TotalSeconds)
            }
        };
    }

    public async Task<OperationResult<PasskeyOptionsResponse>> GetApprovalOptionsAsync(string? deviceToken, Guid requestId, CancellationToken ct = default)
    {
        var found = await FindAsync(deviceToken, requestId, ct);
        if (!found.IsSuccess)
            return OperationResult<PasskeyOptionsResponse>.Failure(found.ErrorCode, found.Message);
        var (device, request) = found.Data!;
        if (await _passkeys.GetAssertionOptionsAsync(device.UserId, ct) is not { } options)
            return OperationResult<PasskeyOptionsResponse>.Failure("PASSKEY_NOT_ENROLLED", "No passkey is enrolled for this account.");

        var interactionId = Guid.NewGuid().ToString("N");
        await _state.SetAsync(CeremonyPurpose, interactionId, Ceremony(device, request), request.CreatedAt.Add(RequestLifetime), ct);
        return OperationResult<PasskeyOptionsResponse>.Success(new PasskeyOptionsResponse { InteractionId = interactionId, PublicKey = options });
    }

    public async Task<OperationResult> ApproveAsync(string? deviceToken, ApproveSignInRequest answer, string? ipAddress, string? userAgent, CancellationToken ct = default)
    {
        var found = await FindAsync(deviceToken, answer.RequestId, ct);
        if (!found.IsSuccess)
            return OperationResult.Failure(found.ErrorCode, found.Message);
        var (device, request) = found.Data!;
        if (string.IsNullOrWhiteSpace(answer.InteractionId) ||
            await _state.TakeAsync(CeremonyPurpose, answer.InteractionId, ct) != Ceremony(device, request))
            return OperationResult.Failure("PASSKEY_CEREMONY_EXPIRED", "The passkey ceremony is invalid, expired, or already used.");
        if (!await _passkeys.VerifyAssertionAsync(device.UserId, answer.CredentialJson, ct))
            return OperationResult.Failure("INVALID_PASSKEY_ASSERTION", "A user-verified passkey is required.");

        // Counted before it is compared, so parallel answers cannot try more numbers than allowed.
        if (await SecondFactorAttempts.ReserveAsync(_state, NumberAttemptsPurpose, Key(request.Id), MaxNumberAttempts, _clock.UtcNow.Add(RequestLifetime), ct) is not { } attempt)
            return RequestExpired();
        if (answer.Number != request.Number)
        {
            if (attempt >= MaxNumberAttempts)
                await TryDecideAsync(request, Mismatch, ct);
            await LogAsync("MFA_PHONE_APPROVAL_WRONG_NUMBER", device, request, ipAddress, userAgent, ct);
            return OperationResult.Failure("WRONG_NUMBER", "The number does not match the one on the screen.");
        }

        if (!await TryDecideAsync(request, Approved, ct))
            return RequestExpired();
        // Answered once and for all: closing the page now must not lose its record.
        ct = CancellationToken.None;
        await SecondFactorAttempts.ClearAsync(_state, StartsPurpose, Key(device.UserId), MaxStarts, ct);
        device.LastUsedAt = _clock.UtcNow;
        await _db.SaveChangesAsync(ct);
        await LogAsync("MFA_PHONE_APPROVAL_APPROVED", device, request, ipAddress, userAgent, ct);
        return OperationResult.Success();
    }

    public async Task<OperationResult> DenyAsync(string? deviceToken, Guid requestId, string? ipAddress, string? userAgent, CancellationToken ct = default)
    {
        var found = await FindAsync(deviceToken, requestId, ct);
        if (!found.IsSuccess)
            return OperationResult.Failure(found.ErrorCode, found.Message);
        var (device, request) = found.Data!;
        if (!await TryDecideAsync(request, Denied, ct))
            return RequestExpired();
        // Answered once and for all: closing the page now must not leave the rejection half applied.
        ct = CancellationToken.None;

        // Whoever is signing in knows the password: end that sign-in, so no other factor finishes it.
        await _state.TryConsumeAsync(MfaStatePurposes.SignInStep, request.SignInId, _clock.UtcNow.AddSeconds(_mfa.MfaTokenExpirySeconds), ct);
        await _state.TryConsumeAsync(PausedPurpose, Key(request.UserId), _clock.UtcNow.Add(PauseAfterDenial), ct);
        await LogAsync("MFA_PHONE_APPROVAL_DENIED", device, request, ipAddress, userAgent, ct);
        if (!string.IsNullOrWhiteSpace(device.User.Email))
            await _email.SendSecurityNoticeAsync(device.User.Email, device.User.FullName, "Sign-in rejected from your phone",
                $"You rejected a sign-in to {request.ApplicationName}. Whoever tried it knows your password: change it as soon as possible.", ct);
        return OperationResult.Success();
    }

    public async Task<bool> TakeApprovalAsync(string pendingTokenId, CancellationToken ct = default) =>
        await _state.GetAsync(SignInPurpose, pendingTokenId, ct) is { } requestId &&
        await _state.GetAsync(ResultPurpose, requestId, ct) == Approved &&
        await _state.TakeAsync(ResultPurpose, requestId, ct) == Approved;

    /// <summary>Tells every linked phone; how many push services took the notification.</summary>
    private async Task<int> NotifyAsync(SignInRequest request, CancellationToken ct)
    {
        var devices = await _db.UserApprovalDevices.Where(device => device.UserId == request.UserId && device.PushEndpoint != null).ToListAsync(ct);
        var payload = JsonSerializer.Serialize(new { application = request.ApplicationName });
        var results = await Task.WhenAll(devices.Select(device =>
            _push.SendAsync(new PushTarget(device.PushEndpoint!, device.PushP256dh ?? string.Empty, device.PushAuth ?? string.Empty), payload, RequestLifetime, ct)));

        // The phone stays linked: opening AuthCenter on it shows the request and offers notifications again.
        var gone = devices.Where((_, index) => results[index] == PushDeliveryResult.SubscriptionGone).ToList();
        foreach (var device in gone)
            device.PushEndpoint = device.PushP256dh = device.PushAuth = null;
        if (gone.Count > 0)
            await _db.SaveChangesAsync(ct);
        return results.Count(result => result == PushDeliveryResult.Delivered);
    }

    private async Task<OperationResult<PhoneRequest>> FindAsync(string? deviceToken, Guid requestId, CancellationToken ct)
    {
        if (await _devices.FindAsync(deviceToken, ct) is not { } device)
            return OperationResult<PhoneRequest>.Failure("PHONE_NOT_LINKED", "This phone is not linked to an account.");
        return await FindRequestAsync(device.UserId, ct) is { } request && request.Id == requestId
            ? OperationResult<PhoneRequest>.Success(new PhoneRequest(device, request))
            : OperationResult<PhoneRequest>.Failure("PHONE_REQUEST_EXPIRED", ExpiredMessage);
    }

    /// <summary>The user's latest request while it can still be answered.</summary>
    private async Task<SignInRequest?> FindRequestAsync(Guid userId, CancellationToken ct)
    {
        if (await _state.GetAsync(UserPurpose, Key(userId), ct) is not { } requestId ||
            await _state.GetAsync(RequestPurpose, requestId, ct) is not { } json ||
            await _state.IsConsumedAsync(DecidedPurpose, requestId, ct))
            return null;
        var request = JsonSerializer.Deserialize<SignInRequest>(json)!;
        return await _state.IsConsumedAsync(MfaStatePurposes.SignInStep, request.SignInId, ct) ? null : request;
    }

    /// <summary>Records the only answer a request gets; false when another one came first.</summary>
    private async Task<bool> TryDecideAsync(SignInRequest request, string result, CancellationToken ct)
    {
        var expiresAt = _clock.UtcNow.Add(RequestLifetime);
        if (!await _state.TryConsumeAsync(DecidedPurpose, Key(request.Id), expiresAt, ct))
            return false;
        // The answer cannot be given again, so an aborted request must still leave its result.
        await _state.SetAsync(ResultPurpose, Key(request.Id), result, expiresAt, CancellationToken.None);
        return true;
    }

    private Task LogAsync(string action, UserApprovalDevice device, SignInRequest request, string? ipAddress, string? userAgent, CancellationToken ct) =>
        _audit.LogAsync(action, device.UserId, request.ApplicationCode, "ApprovalDevice", device.Id.ToString(), ipAddress, userAgent, new { requestId = request.Id, signInIpAddress = request.IpAddress }, ct);

    private const string ExpiredMessage = "The request expired, was answered or was replaced by a newer one.";
    private static OperationResult RequestExpired() => OperationResult.Failure("PHONE_REQUEST_EXPIRED", ExpiredMessage);
    private static string Key(Guid id) => id.ToString("N");
    private static string Ceremony(UserApprovalDevice device, SignInRequest request) => $"{device.Id:N}|{request.Id:N}";

    private sealed record PhoneRequest(UserApprovalDevice Device, SignInRequest Request);

    private sealed record SignInRequest(
        Guid Id,
        Guid UserId,
        string SignInId,
        string ApplicationCode,
        string ApplicationName,
        int Number,
        string? UserAgent,
        string? IpAddress,
        DateTime CreatedAt);
}

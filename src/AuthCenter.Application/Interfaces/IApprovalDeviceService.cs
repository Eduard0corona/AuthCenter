using AuthCenter.Application.Common;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Contracts.Responses.Auth;
using AuthCenter.Domain.Entities;

namespace AuthCenter.Application.Interfaces;

/// <summary>The phones a user linked to approve sign-ins. A phone is known by the token in its cookie.</summary>
public interface IApprovalDeviceService
{
    /// <summary>Whether the user can approve sign-ins from a phone: configured, two-step verification on and a phone linked.</summary>
    Task<bool> IsAvailableAsync(Guid userId, CancellationToken ct = default);
    Task<ApprovalDevicesDto> GetAllAsync(Guid userId, CancellationToken ct = default);

    /// <summary>A one-time code the user types on the phone to link it.</summary>
    Task<OperationResult<PairingCodeResponse>> CreatePairingCodeAsync(Guid userId, CancellationToken ct = default);
    Task<OperationResult<PasskeyOptionsResponse>> GetPairingOptionsAsync(BeginPhonePairingRequest request, string? deviceToken, CancellationToken ct = default);

    /// <summary>Links the phone and returns the token it is known by from now on.</summary>
    Task<OperationResult<string>> CompletePairingAsync(CompletePhonePairingRequest request, string? deviceToken, string? ipAddress, string? userAgent, CancellationToken ct = default);

    /// <summary>The phone a token belongs to, with its user, or null when it is not linked or the user is not active.</summary>
    Task<UserApprovalDevice?> FindAsync(string? deviceToken, CancellationToken ct = default);
    Task<OperationResult> UpdateSubscriptionAsync(string? deviceToken, PushSubscriptionDto subscription, CancellationToken ct = default);
    Task<OperationResult> RemoveAsync(Guid userId, Guid deviceId, CancellationToken ct = default);
    Task<OperationResult> RemoveCurrentAsync(string? deviceToken, CancellationToken ct = default);
}

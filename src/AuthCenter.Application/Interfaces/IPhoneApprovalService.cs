using AuthCenter.Application.Common;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Contracts.Responses.Auth;

namespace AuthCenter.Application.Interfaces;

/// <summary>
/// Approving a pending sign-in from a linked phone. The browser that is signing in shows a number and
/// waits; the phone approves by typing that number and confirming with a passkey.
/// </summary>
public interface IPhoneApprovalService
{
    Task<OperationResult<PhoneApprovalStartedDto>> StartAsync(string mfaPendingToken, string? ipAddress, string? userAgent, CancellationToken ct = default);

    /// <summary>pending, approved, denied, mismatch or expired.</summary>
    Task<string> GetStatusAsync(string mfaPendingToken, CancellationToken ct = default);
    Task<PhoneStateDto> GetPhoneStateAsync(string? deviceToken, CancellationToken ct = default);
    Task<OperationResult<PasskeyOptionsResponse>> GetApprovalOptionsAsync(string? deviceToken, Guid requestId, CancellationToken ct = default);
    Task<OperationResult> ApproveAsync(string? deviceToken, ApproveSignInRequest request, string? ipAddress, string? userAgent, CancellationToken ct = default);

    /// <summary>The user says the sign-in is not theirs: it ends and the account gets no more requests for a while.</summary>
    Task<OperationResult> DenyAsync(string? deviceToken, Guid requestId, string? ipAddress, string? userAgent, CancellationToken ct = default);

    /// <summary>Redeems, once, the approval given to this pending sign-in and no other.</summary>
    Task<bool> TakeApprovalAsync(string pendingTokenId, CancellationToken ct = default);
}

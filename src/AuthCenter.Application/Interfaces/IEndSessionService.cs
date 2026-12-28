using AuthCenter.Application.Common;
using AuthCenter.Application.Models;

namespace AuthCenter.Application.Interfaces;

/// <summary>
/// OpenID Connect RP-Initiated Logout: validates the request and ends the single sign-on session. An
/// organization's application only ends its own, and the person decides about the rest.
/// </summary>
public interface IEndSessionService
{
    Task<OperationResult<EndSessionResult>> BeginAsync(EndSessionRequest request, EndSessionCaller caller, CancellationToken ct = default);
    Task<OperationResult<EndSessionContext>> GetPendingAsync(string logoutId, string? browserBinding, CancellationToken ct = default);
    Task<OperationResult<EndSessionResult>> ConfirmAsync(string logoutId, EndSessionCaller caller, CancellationToken ct = default);

    /// <summary>The other answer about an organization's application: it is signed out, and the session goes on.</summary>
    Task<OperationResult<EndSessionResult>> KeepAsync(string logoutId, EndSessionCaller caller, CancellationToken ct = default);
}

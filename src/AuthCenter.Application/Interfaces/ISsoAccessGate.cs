using AuthCenter.Application.Models;
using AuthCenter.Domain.Enums;

namespace AuthCenter.Application.Interfaces;

/// <summary>
/// The single decision of whether a browser's single sign-on session may be used for an application
/// now, shared by every protocol AuthCenter signs users in with (OpenID Connect, SAML).
/// </summary>
public interface ISsoAccessGate
{
    /// <summary>The live single sign-on session the browser presents, if any.</summary>
    Task<SsoSessionInfo?> ResolveSessionAsync(Guid? userId, Guid? sessionId, CancellationToken ct = default);

    /// <summary>
    /// The user's access to the application, its published access policy (with this browser's address
    /// and risk), the application's and the user's MFA, and any assurance the caller requested.
    /// </summary>
    /// <param name="offersEntry">
    /// The caller can ask people without access to enter an organization's application, and never lets
    /// them through before they accept: <see cref="SsoAccessDecision.Entry"/> says who they are.
    /// </param>
    Task<SsoAccessDecision> EvaluateAsync(
        SsoSessionInfo session,
        Guid applicationSystemId,
        AuthenticationAssuranceLevel? requestedAssurance,
        string? ipAddress,
        string? userAgent,
        bool offersEntry = false,
        CancellationToken ct = default);
}

public sealed record SsoSessionInfo(Guid UserId, Guid SessionId, DateTime AuthenticatedAt, IReadOnlyList<string> Methods, AuthenticationAssuranceLevel Assurance);

public enum SsoAccessOutcome { Allowed, StepUp, Denied }

/// <summary>A session below the required assurance can be stepped up; a denial cannot.</summary>
/// <param name="Entry">Not null: the person has no access yet, whatever the outcome, and this is what accepting would do.</param>
public sealed record SsoAccessDecision(
    SsoAccessOutcome Outcome, AuthenticationAssuranceLevel RequiredAssurance, AccessPolicyDecision? Policy, string Reason, EntryEligibility? Entry = null);

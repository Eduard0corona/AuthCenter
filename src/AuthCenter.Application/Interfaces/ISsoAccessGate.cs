using AuthCenter.Application.Models;
using AuthCenter.Domain.Constants;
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

    /// <summary>
    /// Whether the session counts as none for this application: another organization opened it, or its
    /// password was written in the panel of organizations or in an application of theirs, and this
    /// application of AuthCenter's own admits no passwords.
    /// </summary>
    Task<bool> RequiresSignInAsync(SsoSessionInfo session, Guid applicationSystemId, CancellationToken ct = default);

    /// <summary>
    /// Whether this person may enter the application only with the identity provider of its organization. Then
    /// a session that the provider did not open counts as none there, and no session reaches the level of a passkey.
    /// </summary>
    Task<bool> RequiresOrganizationProviderAsync(Guid userId, Guid applicationSystemId, CancellationToken ct = default);
}

/// <param name="ApplicationCode">The application of the latest sign-in, where its password, if any, was written.</param>
/// <param name="OrganizationId">The organization whose identity provider opened it. Null for a normal session.</param>
/// <param name="OrganizationSessionEndsAt">When that one ends. Null for a normal session.</param>
public sealed record SsoSessionInfo(
    Guid UserId, Guid SessionId, DateTime AuthenticatedAt, IReadOnlyList<string> Methods, AuthenticationAssuranceLevel Assurance, string ApplicationCode,
    Guid? OrganizationId = null, DateTime? OrganizationSessionEndsAt = null)
{
    /// <summary>Whether an organization opened it, and it is not the one of this application: then it says nothing here of who the person is.</summary>
    /// <param name="applicationOrganizationId">Null for the applications of AuthCenter's own.</param>
    public bool IsOfAnotherOrganization(Guid? applicationOrganizationId) => OrganizationId is { } opener && opener != applicationOrganizationId;

    /// <summary>What a second factor is added to.</summary>
    public AuthenticationContext FirstFactor =>
        new([Methods.FirstOrDefault() ?? DomainConstants.AuthenticationMethods.Password], AuthenticationAssuranceLevel.Password, OrganizationId, OrganizationSessionEndsAt);
}

public enum SsoAccessOutcome { Allowed, StepUp, SignInAgain, Denied }

/// <summary>
/// A session below the required assurance can be stepped up; a denial cannot. A session that has to
/// sign in again counts as none for this application: adding a second factor to it is not enough.
/// </summary>
/// <param name="Entry">Not null: the person has no access yet, whatever the outcome, and this is what accepting would do.</param>
public sealed record SsoAccessDecision(
    SsoAccessOutcome Outcome, AuthenticationAssuranceLevel RequiredAssurance, AccessPolicyDecision? Policy, string Reason, EntryEligibility? Entry = null);

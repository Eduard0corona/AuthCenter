using AuthCenter.Application.Models;
using AuthCenter.Domain.Entities;

namespace AuthCenter.Application.Interfaces;

/// <summary>
/// Decides whether whoever proved who they are may go on signing in. To the organizations panel an
/// existing account is offered to join, accepts, and gets access only once the whole sign-in is
/// complete. To an organization's application it goes on without access, which consent gives.
/// </summary>
public interface IApplicationJoinService
{
    /// <summary>
    /// Admitted: has access, already accepted, or may be asked to at consent. Otherwise a single-use
    /// token to offer joining, or null when it is not open to them.
    /// </summary>
    Task<JoinCheck> CheckAsync(ApplicationUser user, ApplicationSystem application, AuthenticationContext authentication, CancellationToken ct = default);

    /// <summary>What an offer is about, to show it to the person who received it. Leaves the offer as it is.</summary>
    Task<JoinSummary?> DescribeAsync(string joinToken, CancellationToken ct = default);

    Task<JoinOffer?> AcceptAsync(string joinToken, CancellationToken ct = default);

    /// <summary>
    /// Takes the join for accepted, without an offer, for a person who has just registered with an
    /// invitation to the team of an organization. Does nothing for an application that is not joined.
    /// </summary>
    Task AcceptInvitedAsync(Guid userId, ApplicationSystem application, CancellationToken ct = default);

    /// <summary>Grants the access of an accepted offer. Does nothing without one.</summary>
    Task CompleteAsync(Guid userId, Guid applicationSystemId, CancellationToken ct = default);
}

/// <param name="NeedsConfirmedEmail">Not admitted, but only until they confirm their address.</param>
public sealed record JoinCheck(bool IsAdmitted, string? JoinToken, bool NeedsConfirmedEmail = false);
/// <param name="CredentialMark">Which credentials the account had when the offer was made.</param>
public sealed record JoinOffer(Guid UserId, string ApplicationCode, AuthenticationContext Authentication, string? CredentialMark = null);
public sealed record JoinSummary(string ApplicationName, string Email);

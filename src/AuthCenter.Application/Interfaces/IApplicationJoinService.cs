using AuthCenter.Application.Models;
using AuthCenter.Domain.Entities;

namespace AuthCenter.Application.Interfaces;

/// <summary>
/// Lets an existing account into the organizations panel. The person proves who they are, is
/// offered to join, accepts, and gets access only once the whole sign-in is complete.
/// </summary>
public interface IApplicationJoinService
{
    /// <summary>Admitted: has access, or already accepted. Otherwise a single-use token to offer joining, or null when it is not open to them.</summary>
    Task<JoinCheck> CheckAsync(ApplicationUser user, ApplicationSystem application, AuthenticationContext authentication, CancellationToken ct = default);

    /// <summary>What an offer is about, to show it to the person who received it. Leaves the offer as it is.</summary>
    Task<JoinSummary?> DescribeAsync(string joinToken, CancellationToken ct = default);

    Task<JoinOffer?> AcceptAsync(string joinToken, CancellationToken ct = default);

    /// <summary>Grants the access of an accepted offer. Does nothing without one.</summary>
    Task CompleteAsync(Guid userId, Guid applicationSystemId, CancellationToken ct = default);
}

public sealed record JoinCheck(bool IsAdmitted, string? JoinToken);
public sealed record JoinOffer(Guid UserId, string ApplicationCode, AuthenticationContext Authentication);
public sealed record JoinSummary(string ApplicationName, string Email);

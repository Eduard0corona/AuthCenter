using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>What every use of the invitations shares.</summary>
internal static class OrganizationInvitations
{
    /// <summary>How long somebody has to accept one.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    /// <summary>How long one is kept once it expires, whatever became of it.</summary>
    public static readonly TimeSpan KeptAfterExpiring = TimeSpan.FromDays(30);

    /// <summary>The time in which the invitations that were sent count towards the limits of a day.</summary>
    public static readonly TimeSpan CountedFor = TimeSpan.FromHours(24);

    /// <summary>The invitations that still let somebody in: not accepted, not ended, not expired.</summary>
    public static IQueryable<OrganizationInvitation> Pending(AuthCenterDbContext db, DateTime now) =>
        db.OrganizationInvitations.Where(invitation => invitation.AcceptedAt == null && invitation.EndedAt == null && invitation.ExpiresAt > now);
}

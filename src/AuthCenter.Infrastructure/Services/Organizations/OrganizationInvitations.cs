using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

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

    /// <summary>Of those, the ones for the address that this person proved to be theirs.</summary>
    public static IQueryable<OrganizationInvitation> PendingFor(AuthCenterDbContext db, Guid userId, DateTime now) =>
        Pending(db, now).Where(invitation => db.Users.Any(user => user.Id == userId && user.IsActive && user.EmailConfirmed && user.NormalizedEmail == invitation.NormalizedEmail));

    /// <summary>
    /// Marks it as accepted, unless it stopped being pending meanwhile: false. Entering an application does
    /// not take the lock of its organization, so accepting and ending decide on the row which came first.
    /// The address goes away: from now on it is the person's, who may change it.
    /// </summary>
    public static async Task<bool> TryAcceptAsync(AuthCenterDbContext db, Guid invitationId, Guid userId, DateTime now, CancellationToken ct)
    {
        var pending = Pending(db, now).Where(invitation => invitation.Id == invitationId);
        if (db.Database.IsRelational())
        {
            return await pending.ExecuteUpdateAsync(setters => setters
                .SetProperty(invitation => invitation.AcceptedAt, now)
                .SetProperty(invitation => invitation.AcceptedByUserId, userId)
                .SetProperty(invitation => invitation.Email, (string?)null)
                .SetProperty(invitation => invitation.NormalizedEmail, (string?)null), ct) == 1;
        }
        if (await pending.SingleOrDefaultAsync(ct) is not { } found)
            return false;
        (found.AcceptedAt, found.AcceptedByUserId, found.Email, found.NormalizedEmail) = (now, userId, null, null);
        return true;
    }

    /// <summary>Ends one that nobody accepted, pending or expired; false if somebody just accepted it, or it had ended.</summary>
    public static async Task<bool> TryEndAsync(AuthCenterDbContext db, Guid invitationId, DateTime now, CancellationToken ct)
    {
        var open = db.OrganizationInvitations.Where(invitation => invitation.Id == invitationId && invitation.AcceptedAt == null && invitation.EndedAt == null);
        if (db.Database.IsRelational())
            return await open.ExecuteUpdateAsync(setters => setters.SetProperty(invitation => invitation.EndedAt, now), ct) == 1;
        if (await open.SingleOrDefaultAsync(ct) is not { } found)
            return false;
        found.EndedAt = now;
        return true;
    }

    /// <summary>
    /// Ends those that are for the address of somebody who is being taken out of where they lead, or they would
    /// come back alone. By the address only: one that they have not confirmed, or an account that is off, may be
    /// good tomorrow.
    /// </summary>
    public static async Task EndPendingAsync(AuthCenterDbContext db, IQueryable<OrganizationInvitation> pending, Guid userId, DateTime now, CancellationToken ct)
    {
        foreach (var id in await pending
            .Where(invitation => db.Users.Any(user => user.Id == userId && user.NormalizedEmail == invitation.NormalizedEmail))
            .Select(invitation => invitation.Id).ToListAsync(ct))
        {
            await TryEndAsync(db, id, now, ct);
        }
    }

    /// <summary>
    /// Takes the role out of all that name it, or it could not be deleted. The caller checked that none of
    /// them is pending: what an accepted one gave is in the audit, and nobody has that role any more.
    /// </summary>
    public static async Task ForgetRoleAsync(AuthCenterDbContext db, Guid roleId, CancellationToken ct)
    {
        var naming = db.OrganizationInvitations.Where(invitation => invitation.RoleId == roleId);
        if (db.Database.IsRelational())
        {
            await naming.ExecuteUpdateAsync(setters => setters.SetProperty(invitation => invitation.RoleId, (Guid?)null), ct);
            return;
        }
        foreach (var invitation in await naming.ToListAsync(ct))
            invitation.RoleId = null;
    }

    /// <summary>Ends the ones to the same place that the person accepted before, so that the organization sees them once.</summary>
    public static async Task EndAcceptedBeforeAsync(AuthCenterDbContext db, OrganizationInvitation accepted, Guid userId, DateTime now, CancellationToken ct)
    {
        foreach (var old in await db.OrganizationInvitations
            .Where(invitation => invitation.OrganizationId == accepted.OrganizationId && invitation.ApplicationSystemId == accepted.ApplicationSystemId &&
                invitation.AcceptedByUserId == userId && invitation.EndedAt == null && invitation.Id != accepted.Id)
            .ToListAsync(ct))
        {
            old.EndedAt = now;
        }
    }
}

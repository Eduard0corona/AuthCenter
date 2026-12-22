using AuthCenter.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services;

/// <summary>
/// Ends the sessions a role's holders have in its application, held directly or through an active
/// group. Access tokens carry the roles and permissions of the moment they were issued, so whatever a
/// role loses would otherwise keep working until they expire. Whoever makes the change stays signed in:
/// they could undo it anyway, and their next renewal carries the new permissions.
/// </summary>
internal static class RoleHolderSessions
{
    public static async Task RevokeRoleHolderSessionsAsync(this AuthCenterDbContext db, IReadOnlyCollection<Guid> roleIds, Guid? changedBy, DateTime now, CancellationToken ct)
    {
        if (roleIds.Count == 0)
            return;
        var ids = roleIds.ToList();
        // A role without an application applies in all of them.
        var tokens = db.RefreshTokens.Where(token => token.RevokedAt == null && token.UserId != changedBy && db.Roles.Any(role =>
            ids.Contains(role.Id) &&
            (role.ApplicationSystemId == null || role.ApplicationSystem!.Code == token.ApplicationCode) &&
            (db.UserRoles.Any(held => held.RoleId == role.Id && held.UserId == token.UserId) ||
             db.GroupRoleAssignments.Any(assignment => assignment.RoleId == role.Id && assignment.Group.IsActive &&
                 assignment.Group.Memberships.Any(membership => membership.UserId == token.UserId)))));

        if (db.Database.IsRelational())
        {
            await tokens.ExecuteUpdateAsync(setters => setters.SetProperty(token => token.RevokedAt, now), ct);
            return;
        }

        foreach (var token in await tokens.ToListAsync(ct))
            token.RevokedAt = now;
        await db.SaveChangesAsync(ct);
    }
}

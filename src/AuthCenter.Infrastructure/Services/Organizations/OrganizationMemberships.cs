using System.Text.Json;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>What leaving an organization, or deleting an account, means for memberships.</summary>
internal static class OrganizationMemberships
{
    /// <summary>Only an administrator who can sign in counts.</summary>
    public static Task<bool> HasAnotherActiveAdministratorAsync(
        AuthCenterDbContext db, Guid organizationId, Guid exceptUserId, CancellationToken ct) =>
        db.OrganizationMembers.AnyAsync(member => member.OrganizationId == organizationId && member.UserId != exceptUserId
            && member.Role == OrganizationMemberRole.Administrator && member.User.IsActive, ct);

    /// <summary>Removes the member and records it; the caller saves both in its transaction.</summary>
    public static void Remove(AuthCenterDbContext db, OrganizationMember member, Guid? actorId, DateTime now)
    {
        db.OrganizationMembers.Remove(member);
        db.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            Action = "ORGANIZATION_MEMBER_REMOVED",
            OrganizationId = member.OrganizationId,
            UserId = actorId,
            EntityName = nameof(OrganizationMember),
            EntityId = member.Id.ToString(),
            MetadataJson = JsonSerializer.Serialize(new { userId = member.UserId, role = member.Role.ToString() }),
            CreatedAt = now
        });
    }

    /// <summary>
    /// The organizations the person is a member of. Read it before the transaction that deletes the
    /// account: read inside a serializable one, it would hold rows that whoever has an organization's
    /// lock may be about to change.
    /// </summary>
    public static Task<List<Guid>> OrganizationIdsAsync(AuthCenterDbContext db, Guid userId, CancellationToken ct) =>
        db.OrganizationMembers.Where(member => member.UserId == userId).Select(member => member.OrganizationId).ToListAsync(ct);

    /// <summary>
    /// The person's memberships, not to change until the caller's transaction ends: locks the person,
    /// so that they create no organization meanwhile, and then each of their organizations. Those of
    /// a reader too, who may be being made an administrator. Call it after
    /// <see cref="SuperAdminInvariantLock"/>, which also keeps two deletions from waiting on each other.
    /// </summary>
    public static async Task<List<OrganizationMember>> LockAsync(
        AuthCenterDbContext db, Guid userId, IReadOnlyCollection<Guid> organizationIds, CancellationToken ct)
    {
        await OrganizationLock.AcquireForPersonAsync(db, userId, ct);
        var locked = new HashSet<Guid>();
        var pending = organizationIds.ToList();
        do
        {
            foreach (var organizationId in pending.Order())
            {
                await OrganizationLock.AcquireAsync(db, organizationId, ct);
                locked.Add(organizationId);
            }
            // The person may have been added to another one before these locks were theirs.
            pending = (await OrganizationIdsAsync(db, userId, ct)).Where(id => !locked.Contains(id)).ToList();
        }
        while (pending.Count > 0);

        return await db.OrganizationMembers.Include(member => member.Organization)
            .Where(member => member.UserId == userId)
            .OrderBy(member => member.Organization.Name).ThenBy(member => member.OrganizationId)
            .ToListAsync(ct);
    }
}

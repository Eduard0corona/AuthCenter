using System.Linq.Expressions;
using AuthCenter.Contracts.Responses.Organizations;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>What leaving an organization, or deleting an account, means for memberships.</summary>
internal static class OrganizationMemberships
{
    /// <summary>The administrators who can sign in to the panel: nobody else can manage an organization.</summary>
    public static IQueryable<OrganizationMember> ActiveAdministrators(AuthCenterDbContext db)
    {
        var withdrawn = WithdrawnFromPanel(db);
        return db.OrganizationMembers.Where(member => member.Role == OrganizationMemberRole.Administrator && member.User.IsActive &&
            !withdrawn.Any(access => access.UserId == member.UserId));
    }

    /// <summary>
    /// The people whose access to the panel was withdrawn, which joining does not undo, unless an active
    /// group still gives it to them. Whoever never had it is not here: they are offered to join.
    /// </summary>
    public static IQueryable<UserApplicationAccess> WithdrawnFromPanel(AuthCenterDbContext db) =>
        db.UserApplicationAccesses.Where(access => !access.IsActive &&
            access.ApplicationSystem.Code == DomainConstants.SystemCodes.Organizations &&
            !access.ApplicationSystem.GroupAssignments.Any(assignment => assignment.Group.IsActive &&
                assignment.Group.Memberships.Any(membership => membership.UserId == access.UserId)));

    public static Expression<Func<OrganizationMember, OrganizationMemberDto>> ToDto(AuthCenterDbContext db)
    {
        var withdrawn = WithdrawnFromPanel(db);
        return member => new OrganizationMemberDto
        {
            UserId = member.UserId,
            FullName = member.User.FullName,
            Email = member.User.Email ?? string.Empty,
            Role = member.Role.ToString(),
            IsActive = member.User.IsActive,
            // What ActiveAdministrators asks of an administrator.
            CanOpenPanel = member.User.IsActive && !withdrawn.Any(access => access.UserId == member.UserId),
            JoinedAt = member.CreatedAt,
            Version = member.Version
        };
    }

    public static Task<bool> HasAnotherActiveAdministratorAsync(
        AuthCenterDbContext db, Guid organizationId, Guid exceptUserId, CancellationToken ct) =>
        ActiveAdministrators(db)
            .AnyAsync(member => member.OrganizationId == organizationId && member.UserId != exceptUserId, ct);

    /// <summary>Removes the member and records it; the caller saves both in its transaction.</summary>
    public static void Remove(AuthCenterDbContext db, OrganizationMember member, Guid? actorId, DateTime now)
    {
        db.OrganizationMembers.Remove(member);
        db.AddAudit("ORGANIZATION_MEMBER_REMOVED", member.OrganizationId, actorId, nameof(OrganizationMember), member.Id,
            new { userId = member.UserId, role = member.Role.ToString() }, now);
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

using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>What deleting an account means for the applications of organizations that the person is in.</summary>
internal static class ExternalApplicationDepartures
{
    /// <summary>Those that they are in. Read it before the transaction that deletes the account, as <see cref="OrganizationMemberships.OrganizationIdsAsync"/>.</summary>
    public static Task<List<Guid>> ApplicationIdsAsync(AuthCenterDbContext db, Guid userId, CancellationToken ct) =>
        Of(db, userId).Select(access => access.ApplicationSystemId).ToListAsync(ct);

    /// <summary>
    /// The person's accesses, not to change until the caller's transaction ends. Call it after
    /// <see cref="OrganizationMemberships.LockAsync"/> and before writing anything: whoever is being given a
    /// code holds one of these locks and reads the account.
    /// </summary>
    public static async Task<List<UserApplicationAccess>> LockAsync(AuthCenterDbContext db, Guid userId, IReadOnlyCollection<Guid> applicationIds, CancellationToken ct)
    {
        var locked = new HashSet<Guid>();
        var pending = applicationIds.ToList();
        do
        {
            foreach (var applicationId in pending.Order())
            {
                await OrganizationLock.AcquireForPeopleOfApplicationAsync(db, applicationId, ct);
                locked.Add(applicationId);
            }
            // They may have entered another one before these locks were theirs.
            pending = (await ApplicationIdsAsync(db, userId, ct)).Where(id => !locked.Contains(id)).ToList();
        }
        while (pending.Count > 0);
        return await Of(db, userId).AsNoTracking().Include(access => access.ApplicationSystem).ToListAsync(ct);
    }

    /// <summary>
    /// Records that they left each one; the caller saves it in its transaction. The event is theirs, as when
    /// they leave by themselves, whoever deleted the account. The access stays: a deleted account is in nothing.
    /// </summary>
    public static void Record(AuthCenterDbContext db, IEnumerable<UserApplicationAccess> accesses, DateTime now)
    {
        foreach (var access in accesses)
            db.AddAudit("APPLICATION_LEFT", access.ApplicationSystem.OrganizationId!.Value, access.UserId, nameof(UserApplicationAccess), access.Id,
                new { applicationSystemId = access.ApplicationSystemId, reason = "AccountDeleted" }, now, access.ApplicationSystem.Code);
    }

    private static IQueryable<UserApplicationAccess> Of(AuthCenterDbContext db, Guid userId) =>
        ExternalApplications.People(db).Where(access => access.UserId == userId && access.ApplicationSystem.OrganizationId != null);
}

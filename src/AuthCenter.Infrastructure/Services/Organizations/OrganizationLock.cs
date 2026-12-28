using AuthCenter.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>
/// Serializes the changes that depend on what else an organization, or a person, has: one at a time
/// until the caller's transaction ends. Whoever needs several takes <see cref="SuperAdminInvariantLock"/>
/// first, then the person, then the organizations in order of id. Making someone a member of an
/// organization needs two: theirs before the organization's, in the order that deleting their account
/// takes them, or each would wait for the other. Entering an application takes only that of its people.
/// </summary>
public static class OrganizationLock
{
    public static Task AcquireAsync(AuthCenterDbContext db, Guid organizationId, CancellationToken ct = default) =>
        AcquireAsync(db, $"AuthCenter.Organization.{organizationId:N}", ct);

    /// <summary>For what is counted per person: the organizations they administer. Deleting the account takes it too.</summary>
    public static Task AcquireForPersonAsync(AuthCenterDbContext db, Guid userId, CancellationToken ct = default) =>
        AcquireAsync(db, $"AuthCenter.OrganizationsOfPerson.{userId:N}", ct);

    /// <summary>For what is counted per application: the people who have access to it.</summary>
    public static Task AcquireForPeopleOfApplicationAsync(AuthCenterDbContext db, Guid applicationSystemId, CancellationToken ct = default) =>
        AcquireAsync(db, $"AuthCenter.ApplicationPeople.{applicationSystemId:N}", ct);

    private static Task AcquireAsync(AuthCenterDbContext db, string resource, CancellationToken ct) => db.Database.IsRelational()
        ? db.Database.ExecuteSqlAsync($"DECLARE @result int; EXEC @result = sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 30000; IF @result < 0 THROW 51000, 'Could not acquire the organization lock.', 1;", ct)
        : Task.CompletedTask;
}

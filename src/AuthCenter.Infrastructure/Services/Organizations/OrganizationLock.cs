using AuthCenter.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>
/// Serializes the changes that depend on what else an organization, or a person, has: one at a time
/// until the caller's transaction ends. Whoever needs several takes <see cref="SuperAdminInvariantLock"/>
/// first, then the person, then the organizations in order of id. Making someone a member of an
/// organization needs two: theirs before the organization's, in the order that deleting their account
/// takes them, or each would wait for the other. The people of an application come last, in order of id too. Entering it, leaving
/// it and being given a code take only theirs, so which of accepting an invitation and ending it came first
/// is decided on its row (<see cref="OrganizationInvitations.TryAcceptAsync"/>). The organization, to withdraw
/// somebody or to change the roles, takes its own and then theirs.
/// </summary>
public static class OrganizationLock
{
    public static Task AcquireAsync(AuthCenterDbContext db, Guid organizationId, CancellationToken ct = default) =>
        AcquireAsync(db, $"AuthCenter.Organization.{organizationId:N}", ct);

    /// <summary>For what is counted per person: the organizations they administer. Deleting the account takes it too.</summary>
    public static Task AcquireForPersonAsync(AuthCenterDbContext db, Guid userId, CancellationToken ct = default) =>
        AcquireAsync(db, $"AuthCenter.OrganizationsOfPerson.{userId:N}", ct);

    /// <summary>For what is decided on who is in the application and what they have there.</summary>
    public static Task AcquireForPeopleOfApplicationAsync(AuthCenterDbContext db, Guid applicationSystemId, CancellationToken ct = default) =>
        AcquireAsync(db, PeopleOfApplication(applicationSystemId), ct);

    /// <summary>
    /// For what is given to somebody because they are in the application: many at a time, but not while
    /// anybody enters or leaves.
    /// </summary>
    public static Task ShareForPeopleOfApplicationAsync(AuthCenterDbContext db, Guid applicationSystemId, CancellationToken ct = default) =>
        AcquireAsync(db, PeopleOfApplication(applicationSystemId), ct, "Shared");

    private static string PeopleOfApplication(Guid applicationSystemId) => $"AuthCenter.ApplicationPeople.{applicationSystemId:N}";

    private static Task AcquireAsync(AuthCenterDbContext db, string resource, CancellationToken ct, string mode = "Exclusive") => db.Database.IsRelational()
        ? db.Database.ExecuteSqlAsync($"DECLARE @result int; EXEC @result = sp_getapplock @Resource = {resource}, @LockMode = {mode}, @LockOwner = 'Transaction', @LockTimeout = 30000; IF @result < 0 THROW 51000, 'Could not acquire the organization lock.', 1;", ct)
        : Task.CompletedTask;
}

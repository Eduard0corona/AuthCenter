using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses.Organizations;
using AuthCenter.Domain.Common;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services.Organizations;

public sealed class OrganizationPeopleService(
    AuthCenterDbContext db,
    OrganizationChanges changes,
    ExternalApplicationEntry entry,
    IRefreshTokenService refreshTokens,
    IDateTimeProvider clock) : IOrganizationPeopleService
{
    private const int PageSize = 50;

    /// <summary>What names and addresses have at most: nothing longer is part of one.</summary>
    private const int MaxSearchLength = 256;

    public async Task<OrganizationPeopleDto?> GetAsync(OrganizationAccess access, Guid applicationId, string? search, int page, CancellationToken ct = default)
    {
        if (!await IsOfTheOrganizationAsync(access, applicationId, ct))
            return null;

        page = Math.Max(page, 1);
        var people = PeopleOf(applicationId);
        if (search?.Trim() is { Length: > 0 } text)
        {
            if (text.Length > MaxSearchLength)
                return new OrganizationPeopleDto { Page = page, PageSize = PageSize };
            var normalized = text.ToUpperInvariant();
            people = people.Where(person => person.User.FullName.Contains(text) || (person.User.NormalizedEmail != null && person.User.NormalizedEmail.Contains(normalized)));
        }
        var total = await people.CountAsync(ct);
        var skipped = (page - 1L) * PageSize;
        return new OrganizationPeopleDto
        {
            People = skipped >= total ? [] : await ToDto(people.OrderBy(person => person.User.FullName).ThenBy(person => person.UserId).Skip((int)skipped).Take(PageSize)).ToListAsync(ct),
            Total = total,
            Page = page,
            PageSize = PageSize
        };
    }

    public async Task<OperationResult<OrganizationPersonDto>> GetPersonAsync(OrganizationAccess access, Guid applicationId, Guid userId, CancellationToken ct = default)
    {
        if (!await IsOfTheOrganizationAsync(access, applicationId, ct))
            return ApplicationNotFound<OrganizationPersonDto>();
        return await ToDto(PeopleOf(applicationId).Where(person => person.UserId == userId)).SingleOrDefaultAsync(ct) is { } found
            ? OperationResult<OrganizationPersonDto>.Success(found)
            : PersonNotFound<OrganizationPersonDto>();
    }

    public async Task<IReadOnlyList<OrganizationRoleDto>?> GetRolesAsync(OrganizationAccess access, Guid applicationId, CancellationToken ct = default)
    {
        if (!await IsOfTheOrganizationAsync(access, applicationId, ct))
            return null;
        var holders = HoldersIn(applicationId);
        return await RolesOf(applicationId).OrderBy(role => role.DisplayName).ThenBy(role => role.Id)
            .Select(role => new OrganizationRoleDto
            {
                Id = role.Id,
                Name = role.DisplayName,
                People = holders.Count(held => held.RoleId == role.Id),
                IsDefault = db.ApplicationRegistrationSettings.Any(registration => registration.ApplicationSystemId == applicationId && registration.DefaultRoleId == role.Id)
            })
            .ToListAsync(ct);
    }

    // --- People --------------------------------------------------------------------------------

    public async Task<OperationResult> RemoveAsync(OrganizationAccess access, Guid applicationId, Guid userId, CancellationToken ct = default)
    {
        var eventId = Guid.NewGuid();
        return WithoutData(await ChangeAsync(access, applicationId, async client =>
        {
            if (await PeopleOf(applicationId).SingleOrDefaultAsync(person => person.UserId == userId, ct) is not { } person)
                return await IsMadeAsync(eventId, ct) ? OperationResult<bool>.Success(true) : PersonNotFound<bool>();

            await entry.WithdrawAsync(client, userId, ct);
            Audit(eventId, "ORGANIZATION_PERSON_REMOVED", access, client, nameof(UserApplicationAccess), person.Id, new { applicationSystemId = applicationId, userId });
            await db.SaveChangesAsync(ct);
            return OperationResult<bool>.Success(true);
        }, ct));
    }

    public Task<OperationResult<OrganizationPersonDto>> SetRolesAsync(
        OrganizationAccess access, Guid applicationId, Guid userId, SetPersonRolesRequest request, CancellationToken ct = default) =>
        ChangeAsync(access, applicationId, async client =>
        {
            var who = PeopleOf(applicationId).Where(person => person.UserId == userId);
            if (await who.Select(person => (Guid?)person.Id).SingleOrDefaultAsync(ct) is not { } accessId)
                return PersonNotFound<OrganizationPersonDto>();
            var wanted = request.RoleIds!.Distinct().ToList();
            var roles = await RolesOf(applicationId).Where(role => wanted.Contains(role.Id)).ToListAsync(ct);
            if (roles.Count != wanted.Count)
                return RoleNotFound<OrganizationPersonDto>();

            var held = await db.UserRoles.Where(item => item.UserId == userId)
                .Join(db.Roles.Where(role => role.ApplicationSystemId == applicationId), item => item.RoleId, role => role.Id, (item, role) => new { Held = item, role.DisplayName })
                .ToListAsync(ct);
            var now = held.Select(item => item.Held.RoleId).ToHashSet();
            // Those that were asked for are not a conflict: an answer that was lost had arrived.
            if (!now.SetEquals(wanted))
            {
                if (!now.SetEquals(request.ExpectedRoleIds!))
                    return OperationResult<OrganizationPersonDto>.Failure("CONCURRENCY_CONFLICT", "Somebody else changed the roles of this person. Read them again.");
                db.UserRoles.RemoveRange(held.Select(item => item.Held).Where(item => !wanted.Contains(item.RoleId)));
                db.UserRoles.AddRange(wanted.Except(held.Select(item => item.Held.RoleId)).Select(roleId => new IdentityUserRole<Guid> { UserId = userId, RoleId = roleId }));
                Audit(Guid.NewGuid(), "ORGANIZATION_PERSON_ROLES_CHANGED", access, client, nameof(UserApplicationAccess), accessId, new
                {
                    applicationSystemId = applicationId,
                    userId,
                    from = held.Select(item => item.DisplayName).Order(StringComparer.Ordinal),
                    to = roles.Select(role => role.DisplayName).Order(StringComparer.Ordinal)
                });
                await db.SaveChangesAsync(ct);
                // Once they are saved, so that the client gets no new grant with the old ones behind those that end.
                await refreshTokens.RevokeApplicationGrantsAsync(applicationId, userId, ct);
            }
            return OperationResult<OrganizationPersonDto>.Success(await ToDto(who).SingleAsync(ct));
        }, ct);

    // --- Roles ---------------------------------------------------------------------------------

    public Task<OperationResult<OrganizationRoleDto>> CreateRoleAsync(
        OrganizationAccess access, Guid applicationId, CreateOrganizationRoleRequest request, CancellationToken ct = default)
    {
        var (id, name) = (Guid.NewGuid(), OrganizationRoleNames.Normalize(request.Name)!);
        return ChangeAsync(access, applicationId, async client =>
        {
            // As every role is stored, by a name that is unique in all of AuthCenter. The database compares it, as its index does.
            var storageName = $"{client.ApplicationSystem.Code}:{name}";
            var normalizedName = storageName.ToUpperInvariant();
            var same = await db.Roles.Where(role => role.NormalizedName == normalizedName).Select(role => (Guid?)role.Id).SingleOrDefaultAsync(ct);
            if (same is null)
            {
                if (await db.Roles.CountAsync(role => role.ApplicationSystemId == applicationId, ct) >= OrganizationRoleNames.MaxPerApplication)
                    return OperationResult<OrganizationRoleDto>.Failure("ROLE_LIMIT_REACHED", $"An application can have at most {OrganizationRoleNames.MaxPerApplication} roles.");
                db.Roles.Add(new ApplicationRole
                {
                    Id = id,
                    Name = storageName,
                    NormalizedName = normalizedName,
                    DisplayName = name,
                    ApplicationSystemId = applicationId,
                    IsActive = true,
                    ConcurrencyStamp = Guid.NewGuid().ToString(),
                    CreatedAt = clock.UtcNow
                });
                Audit(Guid.NewGuid(), "ORGANIZATION_ROLE_CREATED", access, client, nameof(ApplicationRole), id, new { applicationSystemId = applicationId, roleId = id, role = name });
                await db.SaveChangesAsync(ct);
            }
            // Its own id is that of an attempt before, whose answer was lost.
            else if (same != id)
            {
                return OperationResult<OrganizationRoleDto>.Failure("ROLE_EXISTS", "The application already has a role with this name.");
            }
            return OperationResult<OrganizationRoleDto>.Success(new OrganizationRoleDto { Id = id, Name = name });
        }, ct);
    }

    public async Task<OperationResult> DeleteRoleAsync(OrganizationAccess access, Guid applicationId, Guid roleId, CancellationToken ct = default)
    {
        var eventId = Guid.NewGuid();
        return WithoutData(await ChangeAsync(access, applicationId, async client =>
        {
            if (await RolesOf(applicationId).AsTracking().SingleOrDefaultAsync(role => role.Id == roleId, ct) is not { } role)
                return await IsMadeAsync(eventId, ct) ? OperationResult<bool>.Success(true) : RoleNotFound<bool>();

            var now = clock.UtcNow;
            if (await HoldersIn(applicationId).AnyAsync(held => held.RoleId == roleId, ct) ||
                await db.ApplicationRegistrationSettings.AnyAsync(registration => registration.DefaultRoleId == roleId, ct) ||
                await OrganizationInvitations.Pending(db, now).AnyAsync(invitation => invitation.RoleId == roleId, ct))
            {
                return OperationResult<bool>.Failure("ROLE_IN_USE", "Somebody has this role, or would get it by entering or by accepting an invitation.");
            }

            await OrganizationInvitations.ForgetRoleAsync(db, roleId, ct);
            db.Roles.Remove(role);
            Audit(eventId, "ORGANIZATION_ROLE_DELETED", access, client, nameof(ApplicationRole), roleId, new { applicationSystemId = applicationId, roleId, role = role.DisplayName });
            await db.SaveChangesAsync(ct);
            return OperationResult<bool>.Success(true);
        }, ct));
    }

    // --- Changes -------------------------------------------------------------------------------

    /// <summary>One change at a time to the people of the application and to their roles, while nobody enters it, leaves it or is given a code.</summary>
    private Task<OperationResult<T>> ChangeAsync<T>(
        OrganizationAccess access, Guid applicationId, Func<OAuthClient, Task<OperationResult<T>>> change, CancellationToken ct) =>
        changes.RunAsync(access, async () =>
        {
            var client = await db.OAuthClients.AsNoTracking().Include(item => item.ApplicationSystem)
                .SingleOrDefaultAsync(item => item.ApplicationSystemId == applicationId && item.ApplicationSystem.OrganizationId == access.OrganizationId, ct);
            if (client is null)
                return ApplicationNotFound<T>();
            await OrganizationLock.AcquireForPeopleOfApplicationAsync(db, applicationId, ct);
            return await change(client);
        }, ct);

    /// <summary>
    /// Whether an attempt before made the change and only the answer to its commit was lost. The id of its
    /// event is chosen before the attempts.
    /// </summary>
    private Task<bool> IsMadeAsync(Guid eventId, CancellationToken ct) => db.AuditLogs.AnyAsync(audit => audit.Id == eventId, ct);

    private void Audit(Guid eventId, string action, OrganizationAccess access, OAuthClient client, string entityName, Guid entityId, object metadata) =>
        db.AddAudit(action, access.OrganizationId, access.UserId, entityName, entityId, metadata, clock.UtcNow, client.ApplicationSystem.Code, eventId);

    private static OperationResult WithoutData(OperationResult<bool> result) =>
        result.IsSuccess ? OperationResult.Success() : OperationResult.Failure(result.ErrorCode, result.Message);

    private static OperationResult<T> ApplicationNotFound<T>() => OperationResult<T>.Failure("APPLICATION_NOT_FOUND", "Application not found in this organization.");
    private static OperationResult<T> PersonNotFound<T>() => OperationResult<T>.Failure("PERSON_NOT_FOUND", "This person is not in the application.");
    private static OperationResult<T> RoleNotFound<T>() => OperationResult<T>.Failure("ROLE_NOT_FOUND", "Role not found in this application.");

    // --- Data ----------------------------------------------------------------------------------

    private Task<bool> IsOfTheOrganizationAsync(OrganizationAccess access, Guid applicationId, CancellationToken ct) =>
        db.ApplicationSystems.AnyAsync(application => application.Id == applicationId && application.OrganizationId == access.OrganizationId, ct);

    private IQueryable<UserApplicationAccess> PeopleOf(Guid applicationId) =>
        ExternalApplications.People(db).AsNoTracking().Where(person => person.ApplicationSystemId == applicationId);

    /// <summary>Those that can be given, which are all that an organization's application has.</summary>
    private IQueryable<ApplicationRole> RolesOf(Guid applicationId) =>
        db.Roles.AsNoTracking().Where(role => role.ApplicationSystemId == applicationId && role.IsActive && !role.IsSystemRole);

    /// <summary>Who has which role, of the people who are in the application: an account that was deleted leaves its roles behind.</summary>
    private IQueryable<IdentityUserRole<Guid>> HoldersIn(Guid applicationId)
    {
        var people = PeopleOf(applicationId);
        return db.UserRoles.Where(held => people.Any(person => person.UserId == held.UserId));
    }

    private IQueryable<OrganizationPersonDto> ToDto(IQueryable<UserApplicationAccess> people) => people.Select(person => new OrganizationPersonDto
    {
        UserId = person.UserId,
        FullName = person.User.FullName,
        Email = person.User.Email ?? string.Empty,
        Roles = db.Roles
            .Where(role => role.ApplicationSystemId == person.ApplicationSystemId && role.IsActive && !role.IsSystemRole &&
                db.UserRoles.Any(held => held.UserId == person.UserId && held.RoleId == role.Id))
            .OrderBy(role => role.DisplayName)
            .Select(role => new PersonRoleDto { Id = role.Id, Name = role.DisplayName }).ToList(),
        JoinedAt = person.CreatedAt,
        LastEntryAt = person.LastEntryAt
    });
}

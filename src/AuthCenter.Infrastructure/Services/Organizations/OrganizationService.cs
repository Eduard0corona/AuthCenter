using System.Linq.Expressions;
using System.Text.Json;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses.Organizations;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services.Organizations;

public sealed class OrganizationService(
    AuthCenterDbContext db,
    IOrganizationAccessService authorization,
    IDateTimeProvider clock,
    IOptions<OrganizationSettings> options) : IOrganizationService
{
    private readonly OrganizationSettings _settings = options.Value;

    public async Task<OrganizationHomeDto> GetHomeAsync(Guid userId, CancellationToken ct = default)
    {
        var organizations = await db.OrganizationMembers.AsNoTracking()
            .Where(member => member.UserId == userId && member.Organization.Status != OrganizationStatus.Closed)
            .OrderBy(member => member.Organization.Name).ThenBy(member => member.OrganizationId)
            .Select(member => new OrganizationSummaryDto
            {
                Id = member.OrganizationId,
                Name = member.Organization.Name,
                Status = member.Organization.Status.ToString(),
                Role = member.Role.ToString()
            })
            .ToListAsync(ct);
        var refusal = await FindCreationRefusalAsync(userId, ct);
        return new OrganizationHomeDto
        {
            CanCreate = refusal is null,
            CreationBlockedCode = refusal?.Code,
            TermsVersion = _settings.TermsVersion,
            TermsUrl = _settings.TermsUrl,
            DataProcessingUrl = _settings.DataProcessingUrl,
            Organizations = organizations
        };
    }

    public Task<OperationResult<OrganizationDto>> CreateAsync(Guid userId, CreateOrganizationRequest request, CancellationToken ct = default) =>
        db.RunRetriableAsync(async () =>
        {
            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            await OrganizationLock.AcquireForPersonAsync(db, userId, ct);
            if (await FindCreationRefusalAsync(userId, ct) is { } refusal)
                return OperationResult<OrganizationDto>.Failure(refusal.Code, refusal.Message);
            if (!string.Equals(request.AcceptedTermsVersion, _settings.TermsVersion, StringComparison.Ordinal))
                return OperationResult<OrganizationDto>.Failure("TERMS_CHANGED", "The terms changed. Read and accept the current version.");

            var now = clock.UtcNow;
            var organization = new Organization
            {
                Id = Guid.NewGuid(),
                Name = request.Name.Trim(),
                Status = OrganizationStatus.Active,
                CreatedAt = now,
                CreatedByUserId = userId,
                AcceptedTermsVersion = _settings.TermsVersion!,
                AcceptedTermsAt = now
            };
            db.Organizations.Add(organization);
            db.OrganizationMembers.Add(new OrganizationMember
            {
                Id = Guid.NewGuid(),
                OrganizationId = organization.Id,
                UserId = userId,
                Role = OrganizationMemberRole.Administrator,
                CreatedAt = now
            });
            AddAudit("ORGANIZATION_CREATED", organization.Id, userId, nameof(Organization), organization.Id,
                new { organization.Name, organization.AcceptedTermsVersion });
            await db.SaveChangesAsync(ct);
            if (transaction is not null)
                await transaction.CommitAsync(ct);
            return OperationResult<OrganizationDto>.Success(ToDto(organization, OrganizationMemberRole.Administrator));
        });

    public async Task<OrganizationDto> GetAsync(OrganizationAccess access, CancellationToken ct = default) =>
        ToDto(await db.Organizations.AsNoTracking().SingleAsync(organization => organization.Id == access.OrganizationId, ct), access.Role);

    public async Task<IReadOnlyList<OrganizationMemberDto>> GetMembersAsync(OrganizationAccess access, CancellationToken ct = default) =>
        await db.OrganizationMembers.AsNoTracking()
            .Where(member => member.OrganizationId == access.OrganizationId)
            .OrderBy(member => member.User.FullName).ThenBy(member => member.UserId)
            .Select(ToMemberDto)
            .ToListAsync(ct);

    public Task<OperationResult<OrganizationMemberDto>> ChangeMemberAsync(
        OrganizationAccess access, Guid memberUserId, ChangeOrganizationMemberRequest request, CancellationToken ct = default) =>
        db.RunRetriableAsync(async () =>
        {
            var role = Enum.Parse<OrganizationMemberRole>(request.Role);
            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            await OrganizationLock.AcquireAsync(db, access.OrganizationId, ct);
            var current = await RecheckAdministratorAsync(access, ct);
            if (!current.IsSuccess)
                return OperationResult<OrganizationMemberDto>.Failure(current.ErrorCode, current.Message);

            if (await FindMemberAsync(access, memberUserId, ct) is not { } member)
                return OperationResult<OrganizationMemberDto>.Failure(MemberNotFound.Code, MemberNotFound.Message);
            if (request.Version.HasValue && request.Version.Value != member.Version)
                return OperationResult<OrganizationMemberDto>.Failure(VersionedUpdates.ConflictCode, "The member changed after it was loaded.");
            if (role != member.Role)
            {
                if (role != OrganizationMemberRole.Administrator && !await HasAnotherActiveAdministratorAsync(access, memberUserId, ct))
                    return OperationResult<OrganizationMemberDto>.Failure(LastAdministrator.Code, LastAdministrator.Message);

                AddAudit("ORGANIZATION_MEMBER_ROLE_CHANGED", access.OrganizationId, access.UserId, nameof(OrganizationMember), member.Id,
                    new { userId = memberUserId, from = member.Role.ToString(), to = role.ToString() });
                member.Role = role;
                await db.SaveChangesAsync(ct);
            }

            var changed = await db.OrganizationMembers.AsNoTracking()
                .Where(item => item.OrganizationId == access.OrganizationId && item.UserId == memberUserId)
                .Select(ToMemberDto)
                .SingleAsync(ct);
            if (transaction is not null)
                await transaction.CommitAsync(ct);
            return OperationResult<OrganizationMemberDto>.Success(changed);
        });

    public Task<OperationResult> RemoveMemberAsync(OrganizationAccess access, Guid memberUserId, CancellationToken ct = default) =>
        db.RunRetriableAsync(async () =>
        {
            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            await OrganizationLock.AcquireAsync(db, access.OrganizationId, ct);
            var current = await RecheckAdministratorAsync(access, ct);
            if (!current.IsSuccess)
                return OperationResult.Failure(current.ErrorCode, current.Message);

            if (await FindMemberAsync(access, memberUserId, ct) is not { } member)
                return OperationResult.Failure(MemberNotFound.Code, MemberNotFound.Message);
            if (member.Role == OrganizationMemberRole.Administrator && !await HasAnotherActiveAdministratorAsync(access, memberUserId, ct))
                return OperationResult.Failure(LastAdministrator.Code, LastAdministrator.Message);

            db.OrganizationMembers.Remove(member);
            AddAudit("ORGANIZATION_MEMBER_REMOVED", access.OrganizationId, access.UserId, nameof(OrganizationMember), member.Id,
                new { userId = memberUserId, role = member.Role.ToString() });
            await db.SaveChangesAsync(ct);
            if (transaction is not null)
                await transaction.CommitAsync(ct);
            return OperationResult.Success();
        });

    private static readonly (string Code, string Message) MemberNotFound =
        ("ORGANIZATION_MEMBER_NOT_FOUND", "Member not found in this organization.");
    private static readonly (string Code, string Message) LastAdministrator =
        ("LAST_ORGANIZATION_ADMINISTRATOR", "The organization needs another active administrator first.");

    /// <summary>Why this person cannot create an organization now, whatever its name and terms; null when they can.</summary>
    private async Task<(string Code, string Message)?> FindCreationRefusalAsync(Guid userId, CancellationToken ct)
    {
        if (!_settings.Enabled)
            return ("ORGANIZATIONS_DISABLED", "New organizations cannot be created at the moment.");
        if (!await db.Users.AnyAsync(user => user.Id == userId && user.EmailConfirmed, ct))
            return ("EMAIL_NOT_CONFIRMED", "Confirm your email before creating an organization.");

        var administered = await db.OrganizationMembers
            .Where(member => member.UserId == userId && member.Role == OrganizationMemberRole.Administrator
                && member.Organization.Status != OrganizationStatus.Closed)
            .Select(member => member.Organization.Status)
            .ToListAsync(ct);
        if (administered.Contains(OrganizationStatus.Suspended))
            return ("ORGANIZATION_CREATION_BLOCKED", "An administrator of a suspended organization cannot create another one.");
        if (administered.Count >= _settings.MaxPerPerson)
            return ("ORGANIZATION_LIMIT_REACHED", $"One person can administer at most {_settings.MaxPerPerson} organizations.");
        return null;
    }

    /// <summary>What the request was authorized with may have changed while it waited for the lock.</summary>
    private Task<OperationResult<OrganizationAccess>> RecheckAdministratorAsync(OrganizationAccess access, CancellationToken ct) =>
        authorization.CheckAsync(access.OrganizationId, access.UserId, OrganizationAccessLevel.Administrator, isChange: true, ct);

    // With the account, so that a deleted one is nobody's member here either, as in the list.
    private Task<OrganizationMember?> FindMemberAsync(OrganizationAccess access, Guid memberUserId, CancellationToken ct) =>
        db.OrganizationMembers.Include(member => member.User)
            .SingleOrDefaultAsync(member => member.OrganizationId == access.OrganizationId && member.UserId == memberUserId, ct);

    /// <summary>Only an administrator who can sign in counts.</summary>
    private Task<bool> HasAnotherActiveAdministratorAsync(OrganizationAccess access, Guid exceptUserId, CancellationToken ct) =>
        db.OrganizationMembers.AnyAsync(member => member.OrganizationId == access.OrganizationId && member.UserId != exceptUserId
            && member.Role == OrganizationMemberRole.Administrator && member.User.IsActive, ct);

    private void AddAudit(string action, Guid organizationId, Guid actorId, string entityName, Guid entityId, object metadata) =>
        db.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            Action = action,
            OrganizationId = organizationId,
            UserId = actorId,
            EntityName = entityName,
            EntityId = entityId.ToString(),
            MetadataJson = JsonSerializer.Serialize(metadata),
            CreatedAt = clock.UtcNow
        });

    private static OrganizationDto ToDto(Organization organization, OrganizationMemberRole role) => new()
    {
        Id = organization.Id,
        Name = organization.Name,
        Status = organization.Status.ToString(),
        StatusReason = organization.StatusReason,
        Role = role.ToString(),
        CreatedAt = organization.CreatedAt,
        Version = organization.Version
    };

    private static readonly Expression<Func<OrganizationMember, OrganizationMemberDto>> ToMemberDto = member => new OrganizationMemberDto
    {
        UserId = member.UserId,
        FullName = member.User.FullName,
        Email = member.User.Email ?? string.Empty,
        Role = member.Role.ToString(),
        IsActive = member.User.IsActive,
        JoinedAt = member.CreatedAt,
        Version = member.Version
    };
}

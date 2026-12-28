using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses;
using AuthCenter.Contracts.Responses.Organizations;
using AuthCenter.Domain.Common;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Settings;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services.Organizations;

public sealed class OrganizationAdministrationService(
    AuthCenterDbContext db,
    OrganizationStatusChanges statusChanges,
    ICurrentUserService currentUser,
    IEmailService email,
    ILookupNormalizer normalizer,
    IDateTimeProvider clock,
    IOptions<OidcSettings> oidc,
    ILogger<OrganizationAdministrationService> logger) : IOrganizationAdministrationService
{
    public async Task<PagedResult<OrganizationListItemDto>> GetAsync(OrganizationQuery query, CancellationToken ct = default)
    {
        var administrators = OrganizationMemberships.ActiveAdministrators(db);
        var organizations = db.Organizations.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(query.Status))
        {
            if (!Enum.TryParse<OrganizationStatus>(query.Status.Trim(), true, out var status) || !Enum.IsDefined(status))
                return PagedResult<OrganizationListItemDto>.Create([], 0, query.Page, query.PageSize);
            organizations = organizations.Where(organization => organization.Status == status);
        }
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim();
            var normalizedSearch = normalizer.NormalizeEmail(search);
            organizations = organizations.Where(organization => organization.Name.Contains(search) || organization.Members.Any(member =>
                member.User.NormalizedEmail != null && member.User.NormalizedEmail.Contains(normalizedSearch)));
        }
        if (query.WithoutAdministrator is { } without)
            organizations = organizations.Where(organization => administrators.Any(member => member.OrganizationId == organization.Id) != without);

        var total = await organizations.CountAsync(ct);
        var items = await organizations
            .OrderBy(organization => organization.Name).ThenBy(organization => organization.Id)
            .Skip(query.Skip)
            .Take(query.PageSize)
            .Select(organization => new OrganizationListItemDto
            {
                Id = organization.Id,
                Name = organization.Name,
                Status = organization.Status.ToString(),
                HasAdministrator = administrators.Any(member => member.OrganizationId == organization.Id),
                MemberCount = organization.Members.Count,
                ApplicationCount = db.ApplicationSystems.Count(application => application.OrganizationId == organization.Id),
                CreatedAt = organization.CreatedAt
            })
            .ToListAsync(ct);
        return PagedResult<OrganizationListItemDto>.Create(items, total, query.Page, query.PageSize);
    }

    public async Task<OrganizationDetailDto?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        if (await db.Organizations.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id, ct) is not { } organization)
            return null;
        var members = await db.OrganizationMembers.AsNoTracking()
            .Where(member => member.OrganizationId == id)
            .OrderBy(member => member.User.FullName).ThenBy(member => member.UserId)
            .Select(OrganizationMemberships.ToDto(db))
            .ToListAsync(ct);
        var domains = await db.OrganizationDomains.AsNoTracking()
            .Where(domain => domain.OrganizationId == id)
            .OrderBy(domain => domain.Name)
            .ToListAsync(ct);
        var applications = await db.ApplicationSystems.AsNoTracking()
            .Where(application => application.OrganizationId == id)
            .OrderBy(application => application.Name).ThenBy(application => application.Id)
            .Select(application => new OrganizationDetailApplicationDto { Id = application.Id, Code = application.Code, Name = application.Name, IsActive = application.IsActive, ProductionAt = application.ProductionAt.AsUtc() })
            .ToListAsync(ct);
        var now = clock.UtcNow;
        return new OrganizationDetailDto
        {
            Id = organization.Id,
            Name = organization.Name,
            Status = organization.Status.ToString(),
            HasAdministrator = await OrganizationMemberships.ActiveAdministrators(db).AnyAsync(member => member.OrganizationId == id, ct),
            MemberCount = members.Count,
            ApplicationCount = applications.Count,
            CreatedAt = organization.CreatedAt,
            StatusReason = organization.StatusReason,
            StatusChangedAt = organization.StatusChangedAt,
            AcceptedTermsVersion = organization.AcceptedTermsVersion,
            Members = members,
            Domains = domains.Select(domain => new OrganizationDetailDomainDto
            {
                Name = domain.Name, State = domain.State.ToString(), VerifiedAt = domain.VerifiedAt.AsUtc(), LostAt = domain.LostAt.AsUtc(),
                LosesOn = OrganizationDomains.LosesOn(domain, organization, now).AsUtc()
            }).ToList(),
            Applications = applications
        };
    }

    public Task<OperationResult<OrganizationDetailDto>> SuspendAsync(Guid id, string reason, CancellationToken ct = default) =>
        ChangeStatusAsync(id, OrganizationStatusChange.Suspension, reason, ct);

    public Task<OperationResult<OrganizationDetailDto>> ReactivateAsync(Guid id, string reason, CancellationToken ct = default) =>
        ChangeStatusAsync(id, OrganizationStatusChange.Reactivation, reason, ct);

    public Task<OperationResult<OrganizationDetailDto>> ReopenAsync(Guid id, string reason, CancellationToken ct = default) =>
        ChangeStatusAsync(id, OrganizationStatusChange.Reopening, reason, ct);

    private async Task<OperationResult<OrganizationDetailDto>> ChangeStatusAsync(Guid id, OrganizationStatusChange change, string reason, CancellationToken ct)
    {
        var result = await statusChanges.ApplyAsync(id, change, currentUser.UserId, reason.Trim(), authorizeAsync: null, ct);
        return result.IsSuccess
            ? OperationResult<OrganizationDetailDto>.Success((await GetByIdAsync(id, ct))!)
            : OperationResult<OrganizationDetailDto>.Failure(result.ErrorCode, result.Message);
    }

    public async Task<OperationResult<OrganizationDetailDto>> AppointAdministratorAsync(Guid id, string email, string reason, CancellationToken ct = default)
    {
        var appointed = await db.RunRetriableAsync(() => AppointAsync(id, normalizer.NormalizeEmail(email.Trim()), reason.Trim(), ct));
        if (!appointed.IsSuccess)
            return OperationResult<OrganizationDetailDto>.Failure(appointed.ErrorCode, appointed.Message);
        await NotifyTeamAsync(id, appointed.Data!);
        return OperationResult<OrganizationDetailDto>.Success((await GetByIdAsync(id, ct))!);
    }

    private sealed record Appointment(string OrganizationName, string PersonName, IReadOnlyList<(string Email, string Name)> Team);

    private async Task<OperationResult<Appointment>> AppointAsync(Guid id, string normalizedEmail, string reason, CancellationToken ct)
    {
        var personId = await db.Users.Where(user => user.NormalizedEmail == normalizedEmail).Select(user => (Guid?)user.Id).FirstOrDefaultAsync(ct);
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        // The person first, as when their account is deleted: see OrganizationLock.
        if (personId is { } candidate)
            await OrganizationLock.AcquireForPersonAsync(db, candidate, ct);
        await OrganizationLock.AcquireAsync(db, id, ct);

        if (await db.Organizations.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id, ct) is not { } organization)
            return OperationResult<Appointment>.Failure("ORGANIZATION_NOT_FOUND", "Organization not found.");
        if (organization.Status == OrganizationStatus.Closed)
            return OperationResult<Appointment>.Failure(OrganizationStatusChanges.InvalidStateCode, "The organization is closed. Reopen it first.");
        // Read again: the account may have changed while this waited. One answer for every cause.
        var person = await db.Users.AsNoTracking().SingleOrDefaultAsync(user =>
            user.Id == personId && user.NormalizedEmail == normalizedEmail && user.IsActive && user.EmailConfirmed, ct);
        if (person is null)
            return OperationResult<Appointment>.Failure("USER_NOT_ELIGIBLE", "The person needs an active AuthCenter account with a confirmed email.");

        // They could not sign in to the panel, and joining does not undo a withdrawal.
        if (await OrganizationMemberships.WithdrawnFromPanel(db).AnyAsync(access => access.UserId == person.Id, ct))
            return OperationResult<Appointment>.Failure("PANEL_ACCESS_WITHDRAWN", "The person's access to the organizations panel was withdrawn. Restore it first.");

        var member = await db.OrganizationMembers.SingleOrDefaultAsync(item => item.OrganizationId == id && item.UserId == person.Id, ct);
        if (member is { Role: OrganizationMemberRole.Administrator })
            return OperationResult<Appointment>.Failure("USER_ALREADY_ADMINISTRATOR", "The person is already an administrator of the organization.");
        var now = clock.UtcNow;
        var from = member?.Role.ToString();
        if (member is null)
        {
            member = new OrganizationMember { Id = Guid.NewGuid(), OrganizationId = id, UserId = person.Id, CreatedAt = now };
            db.OrganizationMembers.Add(member);
        }
        member.Role = OrganizationMemberRole.Administrator;
        db.AddAudit("ORGANIZATION_ADMINISTRATOR_APPOINTED", id, currentUser.UserId, nameof(OrganizationMember), member.Id, new { userId = person.Id, from, reason }, now);
        await db.SaveChangesAsync(ct);

        var team = await db.OrganizationMembers.AsNoTracking()
            .Where(item => item.OrganizationId == id && item.User.IsActive && item.User.Email != null)
            .Select(item => new { item.User.Email, item.User.FullName })
            .ToListAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return OperationResult<Appointment>.Success(new Appointment(organization.Name, person.FullName, team.Select(item => (item.Email!, item.FullName)).ToList()));
    }

    /// <summary>The appointment is already made: neither a failed email nor a caller that left undoes it or hides it.</summary>
    private async Task NotifyTeamAsync(Guid organizationId, Appointment appointment)
    {
        // The account's name is whatever the person wrote: a link in it would look like AuthCenter's own.
        var appointed = OrganizationNameRules.IsAllowed(appointment.PersonName)
            ? $"nombró a {appointment.PersonName} administrador"
            : "nombró un nuevo administrador";
        foreach (var (address, name) in appointment.Team)
        {
            try
            {
                await email.SendNotificationAsync(
                    address,
                    name,
                    $"Nuevo administrador de {appointment.OrganizationName}",
                    $"El administrador de AuthCenter {appointed} de la empresa «{appointment.OrganizationName}».",
                    $"{oidc.Value.NormalizedPublicOrigin}/empresas/",
                    "Abrir el panel de empresas",
                    EmailLanguage.Spanish,
                    CancellationToken.None);
            }
            catch (Exception exception)
            {
                // A message that could not be saved would be tried again with each of the next ones.
                db.ChangeTracker.Clear();
                logger.LogError(exception, "Could not queue the email about the new administrator of organization {OrganizationId}.", organizationId);
            }
        }
    }
}

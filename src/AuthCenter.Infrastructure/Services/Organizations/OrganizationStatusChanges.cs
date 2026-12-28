using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace AuthCenter.Infrastructure.Services.Organizations;

public enum OrganizationStatusChange
{
    Suspension,
    Reactivation,
    Closure,
    Reopening
}

/// <summary>
/// Changes the status of an organization and, with it, its applications: suspending or closing turns
/// them off and ends what their clients were granted; reactivating or reopening turns back on those
/// that the organization did not have off already, and has its proven domains checked again. All of it,
/// with its audit event, or nothing.
/// </summary>
public sealed class OrganizationStatusChanges(
    AuthCenterDbContext db,
    IRefreshTokenService refreshTokens,
    IMemoryCache cache,
    IDateTimeProvider clock)
{
    internal const string InvalidStateCode = "ORGANIZATION_STATE_INVALID";

    /// <param name="authorizeAsync">Checks again, once nothing else can change the organization, what the request was authorized with.</param>
    public async Task<OperationResult> ApplyAsync(
        Guid organizationId, OrganizationStatusChange change, Guid? actorId, string? reason, Func<Task<OperationResult>>? authorizeAsync, CancellationToken ct)
    {
        var changedCodes = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            return await db.RunRetriableAsync(async () =>
            {
                await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
                await OrganizationLock.AcquireAsync(db, organizationId, ct);
                if (authorizeAsync is not null && await authorizeAsync() is { IsSuccess: false } refusal)
                    return refusal;
                if (await db.Organizations.SingleOrDefaultAsync(item => item.Id == organizationId, ct) is not { } organization)
                    return OperationResult.Failure("ORGANIZATION_NOT_FOUND", "Organization not found.");
                if (!IsAllowed(change, organization.Status))
                    return OperationResult.Failure(InvalidStateCode, $"The organization is {organization.Status}, which does not allow this change.");

                var applications = await ChangeAsync(organization, change, actorId, reason, ct);
                changedCodes.UnionWith(applications.Select(application => application.Code));
                if (transaction is not null)
                    await transaction.CommitAsync(ct);
                return OperationResult.Success();
            });
        }
        finally
        {
            // Whatever the outcome: a commit that failed to answer may have been made.
            foreach (var code in changedCodes)
                cache.Remove($"app_settings:{code}");
            cache.Remove(OAuthClientService.CorsOriginsCacheKey);
        }
    }

    /// <summary>Suspending a closed one is allowed, so that closing first does not avoid being blocked.</summary>
    private static bool IsAllowed(OrganizationStatusChange change, OrganizationStatus status) => change switch
    {
        OrganizationStatusChange.Suspension => status is OrganizationStatus.Active or OrganizationStatus.Closed,
        OrganizationStatusChange.Reactivation => status is OrganizationStatus.Suspended,
        OrganizationStatusChange.Closure => status is OrganizationStatus.Active,
        OrganizationStatusChange.Reopening => status is OrganizationStatus.Closed,
        _ => throw new ArgumentOutOfRangeException(nameof(change), change, null)
    };

    private async Task<List<ApplicationSystem>> ChangeAsync(
        Organization organization, OrganizationStatusChange change, Guid? actorId, string? reason, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var turnsOff = change is OrganizationStatusChange.Suspension or OrganizationStatusChange.Closure;
        // Those already off keep their mark: suspending a closed one must not forget what closing turned off.
        var applications = await db.ApplicationSystems
            .Where(application => application.OrganizationId == organization.Id && (turnsOff ? application.IsActive : application.DeactivatedWithOrganization))
            .OrderBy(application => application.Code)
            .ToListAsync(ct);
        foreach (var application in applications)
        {
            application.IsActive = !turnsOff;
            application.DeactivatedWithOrganization = turnsOff;
            application.UpdatedAt = now;
        }

        if (!turnsOff)
            await OrganizationDomains.StartAgainAsync(db, organization.Id, now, ct);

        var from = organization.Status;
        organization.Status = change switch
        {
            OrganizationStatusChange.Suspension => OrganizationStatus.Suspended,
            OrganizationStatusChange.Closure => OrganizationStatus.Closed,
            _ => OrganizationStatus.Active
        };
        // The panel shows it while the organization is suspended; the audit keeps the reason of every change.
        organization.StatusReason = change == OrganizationStatusChange.Suspension ? reason : null;
        organization.StatusChangedAt = now;
        db.AddAudit(change switch
        {
            OrganizationStatusChange.Suspension => "ORGANIZATION_SUSPENDED",
            OrganizationStatusChange.Reactivation => "ORGANIZATION_REACTIVATED",
            OrganizationStatusChange.Closure => "ORGANIZATION_CLOSED",
            _ => "ORGANIZATION_REOPENED"
        }, organization.Id, actorId, nameof(Organization), organization.Id, new
        {
            reason,
            from = from.ToString(),
            to = organization.Status.ToString(),
            applications = applications.Select(application => application.Code)
        }, now);

        // The console may not change external applications, except here.
        using (ExternalApplicationWriteGuard.Allow())
        {
            await db.SaveChangesAsync(ct);
            if (turnsOff)
            {
                // Once they are off, so that no client gets a new grant behind the ones that end.
                foreach (var application in applications)
                    await refreshTokens.RevokeApplicationGrantsAsync(application.Id, ct);
            }
        }
        return applications;
    }
}

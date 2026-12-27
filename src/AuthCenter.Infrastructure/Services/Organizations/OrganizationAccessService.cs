using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services.Organizations;

public sealed class OrganizationAccessService(AuthCenterDbContext db) : IOrganizationAccessService
{
    public async Task<OperationResult<OrganizationAccess>> CheckAsync(
        Guid organizationId, Guid userId, OrganizationAccessLevel level, bool isChange, CancellationToken ct = default)
    {
        var membership = await db.OrganizationMembers.AsNoTracking()
            .Where(member => member.OrganizationId == organizationId && member.UserId == userId
                && member.Organization.Status != OrganizationStatus.Closed)
            .Select(member => new { member.Role, member.Organization.Status })
            .SingleOrDefaultAsync(ct);

        if (membership is null)
            return Failure("ORGANIZATION_NOT_FOUND", "Organization not found.");
        if (level == OrganizationAccessLevel.Administrator && membership.Role != OrganizationMemberRole.Administrator)
            return Failure("ORGANIZATION_ROLE_REQUIRED", "Only an administrator of the organization can do this.");
        if (isChange && membership.Status != OrganizationStatus.Active)
            return Failure("ORGANIZATION_SUSPENDED", "The organization is suspended and cannot be changed.");

        return OperationResult<OrganizationAccess>.Success(new OrganizationAccess(organizationId, userId, membership.Role));
    }

    private static OperationResult<OrganizationAccess> Failure(string code, string message) =>
        OperationResult<OrganizationAccess>.Failure(code, message);
}

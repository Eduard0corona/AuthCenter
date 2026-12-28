using AuthCenter.Application.Common;
using AuthCenter.Application.Models;

namespace AuthCenter.Application.Interfaces;

/// <summary>Decides what a person may do in an organization, from the database every time it is asked.</summary>
public interface IOrganizationAccessService
{
    /// <summary>
    /// ORGANIZATION_NOT_FOUND for whoever is not a member, for a closed organization and for one that
    /// does not exist, indistinguishable from each other; ORGANIZATION_ROLE_REQUIRED for a member
    /// without the role; ORGANIZATION_SUSPENDED for a change while the organization is suspended.
    /// </summary>
    Task<OperationResult<OrganizationAccess>> CheckAsync(
        Guid organizationId, Guid userId, OrganizationAccessLevel level, bool isChange, CancellationToken ct = default);
}

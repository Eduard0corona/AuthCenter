using AuthCenter.Application.Common;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses.OAuth;
using AuthCenter.Contracts.Responses.Organizations;

namespace AuthCenter.Application.Interfaces;

/// <summary>
/// The applications of an organization and how they connect to AuthCenter. The caller has already
/// been authorized; changes check it again under a lock. An application of another organization is
/// one that does not exist: null, or APPLICATION_NOT_FOUND.
/// </summary>
public interface IOrganizationApplicationService
{
    Task<OrganizationApplicationListDto> GetAsync(OrganizationAccess access, CancellationToken ct = default);
    Task<OrganizationApplicationDto?> GetByIdAsync(OrganizationAccess access, Guid applicationId, CancellationToken ct = default);

    /// <summary>Registers it with everything the SDK needs. The secret is returned here and never again.</summary>
    Task<OperationResult<CreatedOrganizationApplicationDto>> CreateAsync(OrganizationAccess access, CreateOrganizationApplicationRequest request, CancellationToken ct = default);
    Task<OperationResult<OrganizationApplicationDto>> UpdateAsync(OrganizationAccess access, Guid applicationId, UpdateOrganizationApplicationRequest request, CancellationToken ct = default);

    /// <summary>Who enters and how they sign in, from the next sign-in on: nobody who is in is taken out. ROLE_NOT_FOUND if the default role is not one of the application.</summary>
    Task<OperationResult<OrganizationApplicationDto>> UpdateAccessAsync(OrganizationAccess access, Guid applicationId, UpdateApplicationAccessRequest request, CancellationToken ct = default);

    /// <summary>In production, ADDRESS_NOT_IN_VERIFIED_DOMAIN names the new addresses that it does not admit.</summary>
    Task<OperationResult<OrganizationApplicationDto>> UpdateAppearanceAsync(OrganizationAccess access, Guid applicationId, UpdateApplicationAppearanceRequest request, CancellationToken ct = default);
    Task<OperationResult<OrganizationApplicationDto>> UpdateConnectionAsync(OrganizationAccess access, Guid applicationId, UpdateApplicationConnectionRequest request, CancellationToken ct = default);
    Task<OperationResult<RotateClientSecretResponse>> RotateSecretAsync(OrganizationAccess access, Guid applicationId, CancellationToken ct = default);

    /// <summary>
    /// Turning it off ends what it was granted, and nobody's session in AuthCenter. Turning it on is
    /// refused beyond the limit of active applications.
    /// </summary>
    Task<OperationResult<OrganizationApplicationDto>> SetActiveAsync(OrganizationAccess access, Guid applicationId, bool active, CancellationToken ct = default);

    /// <summary>
    /// Moves it from testing to production, for good, if every address uses HTTPS in a verified domain
    /// of the organization; otherwise APPLICATION_NOT_READY says which do not. One already in
    /// production stays as it is, whatever its connection.
    /// </summary>
    Task<OperationResult<OrganizationApplicationDto>> PromoteAsync(OrganizationAccess access, Guid applicationId, PromoteApplicationRequest request, CancellationToken ct = default);
}

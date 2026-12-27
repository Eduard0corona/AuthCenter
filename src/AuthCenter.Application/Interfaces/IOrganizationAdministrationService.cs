using AuthCenter.Application.Common;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses;
using AuthCenter.Contracts.Responses.Organizations;

namespace AuthCenter.Application.Interfaces;

/// <summary>
/// What AuthCenter's administrator does with the organizations, whatever their status. The changes
/// need a reason, which their audit event keeps.
/// </summary>
public interface IOrganizationAdministrationService
{
    Task<PagedResult<OrganizationListItemDto>> GetAsync(OrganizationQuery query, CancellationToken ct = default);
    Task<OrganizationDetailDto?> GetByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>Turns its applications off, ends what their clients were granted and leaves its panel read-only, with the reason in view.</summary>
    Task<OperationResult<OrganizationDetailDto>> SuspendAsync(Guid id, string reason, CancellationToken ct = default);

    /// <summary>Ends a suspension and turns back on only what it, or closing before it, turned off.</summary>
    Task<OperationResult<OrganizationDetailDto>> ReactivateAsync(Guid id, string reason, CancellationToken ct = default);

    /// <summary>Brings back one its own administrator closed, with the applications closing turned off.</summary>
    Task<OperationResult<OrganizationDetailDto>> ReopenAsync(Guid id, string reason, CancellationToken ct = default);

    /// <summary>Makes someone with an active, confirmed account an administrator, a member already or not, and tells the whole team.</summary>
    Task<OperationResult<OrganizationDetailDto>> AppointAdministratorAsync(Guid id, string email, string reason, CancellationToken ct = default);
}

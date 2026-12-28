using AuthCenter.Application.Common;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses.Organizations;

namespace AuthCenter.Application.Interfaces;

/// <summary>
/// What a person does with their organizations. Whoever calls the methods that take an
/// <see cref="OrganizationAccess"/> has already been authorized; changes check it again under a lock.
/// </summary>
public interface IOrganizationService
{
    Task<OrganizationHomeDto> GetHomeAsync(Guid userId, CancellationToken ct = default);
    Task<OperationResult<OrganizationDto>> CreateAsync(Guid userId, CreateOrganizationRequest request, CancellationToken ct = default);
    Task<OrganizationDto> GetAsync(OrganizationAccess access, CancellationToken ct = default);
    Task<IReadOnlyList<OrganizationMemberDto>> GetMembersAsync(OrganizationAccess access, CancellationToken ct = default);
    Task<OperationResult<OrganizationMemberDto>> ChangeMemberAsync(OrganizationAccess access, Guid memberUserId, ChangeOrganizationMemberRequest request, CancellationToken ct = default);
    Task<OperationResult> RemoveMemberAsync(OrganizationAccess access, Guid memberUserId, CancellationToken ct = default);

    /// <summary>
    /// Turns its applications off, ends what their clients were granted and hides it from its members.
    /// Only AuthCenter's administrator can reopen it.
    /// </summary>
    Task<OperationResult> CloseAsync(OrganizationAccess access, CancellationToken ct = default);
}

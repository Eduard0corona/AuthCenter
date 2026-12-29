using AuthCenter.Application.Common;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses.Organizations;

namespace AuthCenter.Application.Interfaces;

/// <summary>
/// The people of an organization's applications and the roles they have there. The caller has already been
/// authorized; changes check it again under a lock. What is of another organization, or of another
/// application, does not exist: APPLICATION_NOT_FOUND, PERSON_NOT_FOUND, ROLE_NOT_FOUND.
/// </summary>
public interface IOrganizationPeopleService
{
    /// <summary>Those who are in the application, by name; null if the organization does not have it. Whoever is only invited is not here.</summary>
    /// <param name="search">Part of the name or of the address; everybody if it is empty.</param>
    Task<OrganizationPeopleDto?> GetAsync(OrganizationAccess access, Guid applicationId, string? search, int page, CancellationToken ct = default);

    /// <summary>One of those who are in the application, as the list has them.</summary>
    Task<OperationResult<OrganizationPersonDto>> GetPersonAsync(OrganizationAccess access, Guid applicationId, Guid userId, CancellationToken ct = default);

    /// <summary>
    /// Takes the person out, with their roles, tokens and pending invitations to the application, and tells
    /// it. They do not enter again unless they are invited. Their session and other applications go on.
    /// </summary>
    Task<OperationResult> RemoveAsync(OrganizationAccess access, Guid applicationId, Guid userId, CancellationToken ct = default);

    /// <summary>
    /// Gives the person exactly these roles. The tokens that the application holds of them end, unless
    /// they had the same roles, so that the next ones tell it. CONCURRENCY_CONFLICT if their roles are not
    /// those that the request expected.
    /// </summary>
    Task<OperationResult<OrganizationPersonDto>> SetRolesAsync(OrganizationAccess access, Guid applicationId, Guid userId, SetPersonRolesRequest request, CancellationToken ct = default);

    /// <summary>By name; null if the organization does not have the application.</summary>
    Task<IReadOnlyList<OrganizationRoleDto>?> GetRolesAsync(OrganizationAccess access, Guid applicationId, CancellationToken ct = default);

    /// <summary>ROLE_EXISTS, whatever the case of its letters, and ROLE_LIMIT_REACHED.</summary>
    Task<OperationResult<OrganizationRoleDto>> CreateRoleAsync(OrganizationAccess access, Guid applicationId, CreateOrganizationRoleRequest request, CancellationToken ct = default);

    /// <summary>ROLE_IN_USE while somebody has it, or would get it by entering or by accepting an invitation.</summary>
    Task<OperationResult> DeleteRoleAsync(OrganizationAccess access, Guid applicationId, Guid roleId, CancellationToken ct = default);
}

using AuthCenter.Application.Common;
using AuthCenter.Contracts.Requests.Common;
using AuthCenter.Contracts.Requests.Users;
using AuthCenter.Contracts.Responses;
using AuthCenter.Contracts.Responses.Users;
using AuthCenter.Domain.Enums;

namespace AuthCenter.Application.Interfaces;

public interface IUserAccessService
{
    Task<PagedResult<UserDto>> GetAllUsersAsync(PaginationQuery pagination, CancellationToken ct = default);
    Task<PagedResult<UserDto>> GetAllUsersAsync(UserQuery query, CancellationToken ct = default);
    Task<UserDto?> GetUserByIdAsync(Guid userId, CancellationToken ct = default);
    Task<OperationResult<UserDto>> CreateUserAsync(CreateUserRequest request, CancellationToken ct = default);
    Task<OperationResult<UserDto>> InviteUserAsync(InviteUserRequest request, CancellationToken ct = default);
    Task<OperationResult<UserDto>> UpdateUserAsync(Guid userId, UpdateUserRequest request, CancellationToken ct = default);
    Task<OperationResult<UserDto>> SetDirectAccessAsync(Guid userId, SetUserDirectAccessRequest request, CancellationToken ct = default);
    /// <summary>
    /// Grants access to the application, or leaves it pending approval (<paramref name="isActive"/>
    /// false): then a request from <paramref name="pendingSource"/> waits for the application's owners.
    /// Pending access is approved through <see cref="IAccessGovernanceService.ApprovePendingAccessAsync"/>.
    /// </summary>
    Task<OperationResult> GrantAccessAsync(Guid userId, Guid applicationSystemId, bool isActive = true, CancellationToken ct = default,
        AccessRequestSource pendingSource = AccessRequestSource.Registration);
    Task<OperationResult> RevokeAccessAsync(Guid userId, Guid applicationSystemId, CancellationToken ct = default);
    Task<OperationResult> AssignRoleAsync(Guid userId, Guid roleId, CancellationToken ct = default);
    Task<OperationResult> RemoveRoleAsync(Guid userId, Guid roleId, CancellationToken ct = default);
    Task<OperationResult> ActivateUserAsync(Guid userId, CancellationToken ct = default);
    Task<OperationResult> DeactivateUserAsync(Guid userId, CancellationToken ct = default);
    Task<bool> HasActiveAccessAsync(Guid userId, Guid applicationSystemId, CancellationToken ct = default);
    Task<IList<string>> GetApplicationCodesForUserAsync(Guid userId, CancellationToken ct = default);
    Task<OperationResult> ForcePasswordChangeAsync(Guid userId, CancellationToken ct = default);
    Task<OperationResult> AdminDeleteUserAsync(Guid userId, CancellationToken ct = default);
    /// <summary>
    /// Whether deactivating or deleting the user would leave AuthCenter without a SuperAdmin. Callers
    /// that act on the answer hold the SuperAdmin invariant lock in the same transaction.
    /// </summary>
    Task<bool> IsLastEffectiveSuperAdminAsync(Guid userId, CancellationToken ct = default);
    /// <summary>Whether the signed-in user may hand out system roles, directly or through a group.</summary>
    Task<bool> CanAssignSystemRolesAsync(CancellationToken ct = default);
}

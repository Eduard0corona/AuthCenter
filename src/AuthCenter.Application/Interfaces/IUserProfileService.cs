using AuthCenter.Application.Common;
using AuthCenter.Contracts.Requests.Profiles;
using AuthCenter.Contracts.Responses.Profiles;

namespace AuthCenter.Application.Interfaces;

/// <summary>Who changes a profile, which decides the groups its rules may add the user to.</summary>
public enum ProfileChangeOrigin
{
    /// <summary>The signed-in user, with their own authority.</summary>
    User,

    /// <summary>A provisioning token of an application other than AuthCenter.</summary>
    ApplicationProvisioning,

    /// <summary>A provisioning token of AuthCenter itself.</summary>
    AuthCenterProvisioning
}

public interface IUserProfileService
{
    Task<IReadOnlyList<ProfileAttributeDefinitionDto>> GetSchemaAsync(bool includeInactive, CancellationToken ct = default);
    Task<OperationResult<ProfileAttributeDefinitionDto>> CreateDefinitionAsync(CreateProfileAttributeDefinitionRequest request, CancellationToken ct = default);
    Task<OperationResult<ProfileAttributeDefinitionDto>> UpdateDefinitionAsync(Guid definitionId, UpdateProfileAttributeDefinitionRequest request, CancellationToken ct = default);
    Task<OperationResult> DeactivateDefinitionAsync(Guid definitionId, CancellationToken ct = default);
    Task<OperationResult<UserProfileDto>> GetUserProfileAsync(Guid userId, CancellationToken ct = default);
    Task<OperationResult<UserProfileDto>> UpdateUserProfileAsync(Guid userId, UpdateUserProfileRequest request, CancellationToken ct = default);
    Task<OperationResult<UserProfileDto>> UpdateUserProfileFromSourceAsync(Guid userId, UpdateUserProfileRequest request, string sourceSystem, ProfileChangeOrigin origin, CancellationToken ct = default);
}

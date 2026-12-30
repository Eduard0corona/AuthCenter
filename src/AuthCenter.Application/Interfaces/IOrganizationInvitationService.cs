using AuthCenter.Application.Common;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses.Organizations;

namespace AuthCenter.Application.Interfaces;

/// <summary>
/// The invitations of an organization to its applications and to its team. An invitation is an email
/// and gives nothing until it is accepted. No answer tells whether the address has an account. The
/// caller has already been authorized; changes check it again under a lock. What is of another
/// organization does not exist: APPLICATION_NOT_FOUND, INVITATION_NOT_FOUND.
/// </summary>
public interface IOrganizationInvitationService
{
    /// <summary>Those to the team, the newest first. Neither the canceled ones nor those of who left.</summary>
    Task<IReadOnlyList<OrganizationInvitationDto>> GetTeamAsync(OrganizationAccess access, CancellationToken ct = default);

    /// <summary>The same for one application; null if the organization does not have it.</summary>
    Task<IReadOnlyList<OrganizationInvitationDto>?> GetApplicationAsync(OrganizationAccess access, Guid applicationId, CancellationToken ct = default);

    /// <summary>
    /// ALREADY_A_MEMBER, ALREADY_INVITED (to be sent again instead), MEMBER_LIMIT_REACHED counting those
    /// who are invited, INVITATION_RECIPIENT_LIMIT and INVITATION_LIMIT_REACHED.
    /// </summary>
    Task<OperationResult<OrganizationInvitationDto>> InviteToTeamAsync(OrganizationAccess access, InviteToTeamRequest request, CancellationToken ct = default);

    /// <summary>
    /// ALREADY_IN_APPLICATION, APPLICATION_INACTIVE, ROLE_NOT_FOUND, EMAIL_DOMAIN_NOT_ALLOWED, and those of the
    /// team but for its limit. Somebody whom the organization withdrew may be invited.
    /// </summary>
    Task<OperationResult<OrganizationInvitationDto>> InviteToApplicationAsync(OrganizationAccess access, Guid applicationId, InviteToApplicationRequest request, CancellationToken ct = default);

    /// <summary>
    /// Invites the same address to the same again, if it still may be invited: another invitation, with another
    /// link and term, takes the place of this one, pending or expired.
    /// </summary>
    Task<OperationResult<OrganizationInvitationDto>> ResendAsync(OrganizationAccess access, Guid invitationId, CancellationToken ct = default);

    /// <summary>Its link stops working. One that was accepted cannot be canceled.</summary>
    Task<OperationResult> CancelAsync(OrganizationAccess access, Guid invitationId, CancellationToken ct = default);
}

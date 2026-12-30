using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>The accounts that only people themselves govern, and that exist for the applications of organizations.</summary>
internal static class OrganizationOnlyAccounts
{
    /// <summary>
    /// Whether an account without a password may get one by recovering it: confirmed, with something of an
    /// organization, even if it ended, and with nothing that comes from outside them. One that a company's
    /// provider or directory created, or that has anything of an internal application, must not: the password
    /// would outlive its removal there.
    /// </summary>
    public static async Task<bool> MayGetPasswordAsync(AuthCenterDbContext db, Guid userId, CancellationToken ct)
    {
        // The panel is one more place of the organizations.
        var internalApplications = db.ApplicationSystems
            .Where(application => application.OrganizationId == null && application.Code != DomainConstants.SystemCodes.Organizations).Select(application => application.Id);
        // Also those of no application, which are AuthCenter's.
        var internalRoles = db.Roles
            .Where(role => role.ApplicationSystemId == null || internalApplications.Contains(role.ApplicationSystemId.Value)).Select(role => role.Id);
        return await db.Users.AnyAsync(user => user.Id == userId && user.IsActive && user.DeletedAt == null && user.EmailConfirmed && !user.IsExternalUser &&
            !db.ExternalIdentityProviders.Any(provider => provider.UserId == userId && provider.IsActive) &&
            !db.ScimResourceLinks.Any(link => link.ResourceId == userId) &&
            (user.ApplicationAccesses.Any(access => access.ApplicationSystem.OrganizationId != null) ||
                db.OrganizationMembers.Any(member => member.UserId == userId) ||
                db.OrganizationInvitations.Any(invitation => invitation.AcceptedByUserId == userId || invitation.NormalizedEmail == user.NormalizedEmail)) &&
            // Withdrawn or waiting for approval too: somebody there decides about them.
            !user.ApplicationAccesses.Any(access => internalApplications.Contains(access.ApplicationSystemId)) &&
            !db.UserRoles.Any(held => held.UserId == userId && internalRoles.Contains(held.RoleId)) &&
            !user.GroupMemberships.Any(membership =>
                membership.Group.ApplicationAssignments.Any(assignment => internalApplications.Contains(assignment.ApplicationSystemId)) ||
                membership.Group.RoleAssignments.Any(assignment => internalRoles.Contains(assignment.RoleId))), ct);
    }
}

using AuthCenter.Domain.Enums;

namespace AuthCenter.Domain.Entities;

/// <summary>
/// An organization asks somebody into one of its applications or into its team: exactly one of the two.
/// It gives nothing until whoever has that address accepts.
/// </summary>
public class OrganizationInvitation
{
    public const int EmailMaxLength = 256;
    public const int TokenHashLength = 64;

    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }

    /// <summary>The application it is for, and the role in it that accepting gives, if any.</summary>
    public Guid? ApplicationSystemId { get; set; }
    public Guid? RoleId { get; set; }

    /// <summary>What they will be in the team, when it is for the team.</summary>
    public OrganizationMemberRole? MemberRole { get; set; }

    /// <summary>
    /// As the organization wrote it. Empty once accepted, when the address is the person's and not the
    /// organization's, and in those that ended once they no longer count for the limits of a day.
    /// </summary>
    public string? Email { get; set; }
    public string? NormalizedEmail { get; set; }

    /// <summary>SHA-256 of the token, in hexadecimal. The token itself is only in the email.</summary>
    public string TokenHash { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public Guid InvitedByUserId { get; set; }

    public DateTime? AcceptedAt { get; set; }
    public Guid? AcceptedByUserId { get; set; }

    /// <summary>When it was canceled, replaced by another one or annulled.</summary>
    public DateTime? EndedAt { get; set; }

    public Organization Organization { get; set; } = null!;
    public ApplicationSystem? ApplicationSystem { get; set; }
    public ApplicationRole? Role { get; set; }
    public ApplicationUser? AcceptedBy { get; set; }

    /// <summary>What the organization sees of one that did not end.</summary>
    public OrganizationInvitationState StateAt(DateTime now) =>
        AcceptedAt is not null ? OrganizationInvitationState.Accepted : ExpiresAt > now ? OrganizationInvitationState.Pending : OrganizationInvitationState.Expired;
}

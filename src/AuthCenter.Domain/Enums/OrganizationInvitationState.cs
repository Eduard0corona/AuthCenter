namespace AuthCenter.Domain.Enums;

public enum OrganizationInvitationState
{
    /// <summary>Sent, and nobody accepted it yet.</summary>
    Pending,
    Accepted,

    /// <summary>Nobody accepted it in time.</summary>
    Expired
}

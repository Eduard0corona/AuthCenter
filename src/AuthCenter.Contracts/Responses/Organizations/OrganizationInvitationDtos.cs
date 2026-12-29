namespace AuthCenter.Contracts.Responses.Organizations;

/// <summary>
/// An invitation, as the organization sees it. It says nothing of whether the address had an account.
/// </summary>
public sealed class OrganizationInvitationDto
{
    public Guid Id { get; init; }

    /// <summary>The address it was sent to; once accepted, the one that the person has now.</summary>
    public string Email { get; init; } = string.Empty;

    /// <summary>Pending, Accepted or Expired.</summary>
    public string State { get; init; } = string.Empty;

    /// <summary>What accepting gives: Administrator or Reader in the team; in an application, the name of the role, or null if it has none or that role was deleted since.</summary>
    public string? Role { get; init; }
    public DateTime SentAt { get; init; }
    public DateTime ExpiresAt { get; init; }
    public DateTime? AcceptedAt { get; init; }
}

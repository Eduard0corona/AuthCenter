namespace AuthCenter.Domain.Entities;

/// <summary>A phone the user linked to approve sign-ins. Its browser holds the token this row stores hashed.</summary>
public class UserApprovalDevice
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>Where its notifications go; null once the push service says the subscription ended.</summary>
    public string? PushEndpoint { get; set; }
    public string? PushP256dh { get; set; }
    public string? PushAuth { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }

    public ApplicationUser User { get; set; } = null!;
}

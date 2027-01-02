namespace AuthCenter.Domain.Entities;

public class UserApplicationAccess
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid ApplicationSystemId { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public DateTime? RevokedAt { get; set; }

    /// <summary>The last time that the person entered this application; null if it is not known.</summary>
    public DateTime? LastEntryAt { get; set; }

    /// <summary>
    /// The domain of the last address of the organization of this application that the account had and changed:
    /// somebody who left the company does not stop being one of its people by changing their address. In ASCII.
    /// </summary>
    public string? FormerOrganizationDomain { get; set; }

    public ApplicationUser User { get; set; } = null!;
    public ApplicationSystem ApplicationSystem { get; set; } = null!;
}

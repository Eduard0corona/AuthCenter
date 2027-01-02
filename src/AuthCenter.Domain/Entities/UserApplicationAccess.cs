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
    /// The account had an address of the organization of this application, and has changed it since: somebody who
    /// left the company does not stop being one of its people by changing their address.
    /// </summary>
    public bool HadOrganizationAddress { get; set; }

    public ApplicationUser User { get; set; } = null!;
    public ApplicationSystem ApplicationSystem { get; set; } = null!;
}

using AuthCenter.Domain.Common;

namespace AuthCenter.Domain.Entities;

/// <summary>How the people of an organization sign in to its applications with its own identity provider.</summary>
public class OrganizationSignOn : IVersionedEntity
{
    /// <summary>Also the key: an organization has one.</summary>
    public Guid OrganizationId { get; set; }
    public long Version { get; set; }
    public bool IsActive { get; set; }

    /// <summary>Its people enter its applications only this way.</summary>
    public bool IsRequired { get; set; }

    /// <summary>The organization says that its provider already asks for a second factor: the answers do not always tell.</summary>
    public bool CountsAsSecondFactor { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime? ActivatedAt { get; set; }
}

using AuthCenter.Domain.Common;
using AuthCenter.Domain.Enums;

namespace AuthCenter.Domain.Entities;

/// <summary>A person's role in an organization. It grants no AuthCenter permission.</summary>
public class OrganizationMember : IVersionedEntity
{
    public Guid Id { get; set; }
    public long Version { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid UserId { get; set; }
    public OrganizationMemberRole Role { get; set; }
    public DateTime CreatedAt { get; set; }

    public Organization Organization { get; set; } = null!;
    public ApplicationUser User { get; set; } = null!;
}

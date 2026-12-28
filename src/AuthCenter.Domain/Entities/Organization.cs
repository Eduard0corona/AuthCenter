using AuthCenter.Domain.Common;
using AuthCenter.Domain.Enums;

namespace AuthCenter.Domain.Entities;

/// <summary>An external company that owns applications and manages its own members.</summary>
public class Organization : IVersionedEntity
{
    public const int TermsVersionMaxLength = 50;

    public Guid Id { get; set; }
    public long Version { get; set; }
    public string Name { get; set; } = string.Empty;
    public OrganizationStatus Status { get; set; }
    public string? StatusReason { get; set; }
    public DateTime? StatusChangedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public Guid CreatedByUserId { get; set; }
    public string AcceptedTermsVersion { get; set; } = string.Empty;
    public DateTime AcceptedTermsAt { get; set; }

    public ICollection<OrganizationMember> Members { get; set; } = new List<OrganizationMember>();
}

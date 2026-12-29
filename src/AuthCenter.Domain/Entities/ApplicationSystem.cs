using AuthCenter.Domain.Common;
namespace AuthCenter.Domain.Entities;

public class ApplicationSystem : IVersionedEntity
{
    public long Version { get; set; }

    public Guid Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    /// <summary>The organization that owns the application; null for an internal one.</summary>
    public Guid? OrganizationId { get; set; }

    /// <summary>Turned off by the organization's suspension or closure, so restoring it turns it back on.</summary>
    public bool DeactivatedWithOrganization { get; set; }

    /// <summary>When an organization's application stopped being in testing; null while it is.</summary>
    public DateTime? ProductionAt { get; set; }

    public ICollection<Permission> Permissions { get; set; } = new List<Permission>();
    public ICollection<UserApplicationAccess> UserApplicationAccesses { get; set; } = new List<UserApplicationAccess>();
    public ApplicationRegistrationSettings? RegistrationSettings { get; set; }
    public ApplicationBrandingSettings? BrandingSettings { get; set; }
    public ICollection<ApplicationRole> Roles { get; set; } = new List<ApplicationRole>();
    public ICollection<OAuthClient> OAuthClients { get; set; } = new List<OAuthClient>();
    public ICollection<GroupApplicationAssignment> GroupAssignments { get; set; } = new List<GroupApplicationAssignment>();
    public ICollection<ApplicationAccessPolicyRule> AccessPolicyRules { get; set; } = new List<ApplicationAccessPolicyRule>();
    public ICollection<ApplicationAccessPolicyVersion> AccessPolicyVersions { get; set; } = new List<ApplicationAccessPolicyVersion>();
}

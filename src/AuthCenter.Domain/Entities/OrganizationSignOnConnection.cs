using AuthCenter.Domain.Enums;

namespace AuthCenter.Domain.Entities;

/// <summary>
/// The identity provider of an organization: the one that works and, apart, the one being prepared,
/// so that changing it does not touch the first until the other was tried.
/// </summary>
public class OrganizationSignOnConnection
{
    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public bool IsLive { get; set; }
    public FederationProtocol Protocol { get; set; }
    public string Issuer { get; set; } = string.Empty;
    public string? ClientId { get; set; }
    public string? ProtectedClientSecret { get; set; }
    public string? SamlSingleSignOnUrl { get; set; }
    public string? SamlSigningCertificatePem { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>When a try with exactly this configuration worked, and the address that the provider gave.</summary>
    public DateTime? TestedAt { get; set; }
    public string? TestedEmail { get; set; }
}

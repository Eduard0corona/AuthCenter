namespace AuthCenter.Contracts.Responses.Organizations;

/// <summary>How the people of an organization sign in with its own identity provider.</summary>
public sealed class OrganizationSignOnDto
{
    /// <summary>Whether AuthCenter offers it at all. If not, nothing else is told.</summary>
    public bool IsAvailable { get; init; }

    /// <summary>Whether AuthCenter can take part in SAML, for which it needs a certificate of its own.</summary>
    public bool SamlAvailable { get; init; }
    public bool IsActive { get; init; }
    public bool IsRequired { get; init; }
    public bool CountsAsSecondFactor { get; init; }

    /// <summary>0 while nothing was ever saved.</summary>
    public long Version { get; init; }

    /// <summary>Only the addresses in one of these, or below it, count.</summary>
    public IReadOnlyList<string> VerifiedDomains { get; init; } = [];

    /// <summary>The one that works, or that worked until it was turned off.</summary>
    public SignOnConnectionDto? Live { get; init; }

    /// <summary>The one being prepared.</summary>
    public SignOnConnectionDto? Draft { get; init; }

    /// <summary>To copy at an OpenID Connect provider. Each organization has its own.</summary>
    public string? CallbackUrl { get; init; }

    /// <summary>To copy at a SAML provider.</summary>
    public string? SamlEntityId { get; init; }
    public string? SamlAcsUrl { get; init; }

    public IReadOnlyList<SignOnApplicationDto> Applications { get; init; } = [];
}

/// <summary>An identity provider, without its secret.</summary>
public sealed class SignOnConnectionDto
{
    public string Protocol { get; init; } = string.Empty;
    public string Issuer { get; init; } = string.Empty;
    public string? ClientId { get; init; }
    public bool HasClientSecret { get; init; }
    public string? SamlSingleSignOnUrl { get; init; }
    public DateTime? CertificateExpiresAt { get; init; }

    /// <summary>When a test with exactly this configuration worked, and the address that the provider gave.</summary>
    public DateTime? TestedAt { get; init; }
    public string? TestedEmail { get; init; }
}

public sealed class SignOnApplicationDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;

    /// <summary>Whether the people of the organization enter it without an invitation.</summary>
    public bool AdmitsOrganizationPeople { get; init; }
}

/// <summary>Who came from the provider, and whether they would enter.</summary>
public sealed class SignOnTestDto
{
    public bool Succeeded { get; init; }

    /// <summary>As the provider sent them; null if it did not, or did not get that far.</summary>
    public string? Email { get; init; }
    public string? Name { get; init; }

    /// <summary>Why it did not work.</summary>
    public string? ErrorCode { get; init; }
}

namespace AuthCenter.Contracts.Requests.Organizations;

/// <summary>The identity provider to prepare. It replaces the one that was being prepared, never the one that works.</summary>
public sealed class SaveSignOnConnectionRequest
{
    /// <summary>Oidc or Saml2. What belongs to the other one is ignored.</summary>
    public string Protocol { get; init; } = string.Empty;

    /// <summary>The issuer of an OpenID Connect provider, or the entity ID of a SAML one, as the provider writes it.</summary>
    public string Issuer { get; init; } = string.Empty;

    public string? ClientId { get; init; }

    /// <summary>Left out, the stored one stays, if the issuer and the client are the same.</summary>
    public string? ClientSecret { get; init; }

    public string? SamlSingleSignOnUrl { get; init; }

    /// <summary>Left out, the stored one stays, if the issuer is the same.</summary>
    public string? SamlSigningCertificatePem { get; init; }

    /// <summary>The version the caller loaded, 0 if there was nothing; when sent, what changed since then is not overwritten (409).</summary>
    public long? Version { get; init; }
}

/// <summary>How the identity provider of the organization is used: what is left out is off, or empty.</summary>
public sealed class SignOnOptionsRequest
{
    /// <summary>Its people enter its applications only this way.</summary>
    public bool IsRequired { get; init; }

    /// <summary>The organization says that its provider already asks for a second factor. AuthCenter does not check it.</summary>
    public bool CountsAsSecondFactor { get; init; }

    /// <summary>The applications that its people enter without an invitation. In the others they need one.</summary>
    public IReadOnlyList<Guid> AdmittingApplicationIds { get; init; } = [];

    /// <summary>The version the caller loaded; when sent, what changed since then is not overwritten (409).</summary>
    public long? Version { get; init; }
}

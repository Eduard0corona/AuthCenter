namespace AuthCenter.Contracts.Responses.OAuth;

public sealed class OAuthConsentGrantDto
{
    public Guid Id { get; init; }
    public string ClientId { get; init; } = string.Empty;
    public string ClientDisplayName { get; init; } = string.Empty;
    public string ApplicationCode { get; init; } = string.Empty;
    public string ApplicationName { get; init; } = string.Empty;

    /// <summary>Whose the application is; null for AuthCenter's own. Revoking the consent of an organization's leaves the application.</summary>
    public string? OrganizationName { get; init; }

    /// <summary>It lets in only invited people: whoever leaves it needs another invitation to come back.</summary>
    public bool NeedsInvitation { get; init; }
    public IReadOnlyList<string> Scopes { get; init; } = [];
    public DateTime GrantedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
}

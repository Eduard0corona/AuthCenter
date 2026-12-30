namespace AuthCenter.Contracts.Requests.Organizations;

/// <summary>Replaces how the sign-in of the application looks. The addresses use https, and in production a new one is in a verified domain.</summary>
public sealed class UpdateApplicationAppearanceRequest
{
    public string Name { get; init; } = string.Empty;

    /// <summary>As #RRGGBB, on which white text can be read.</summary>
    public string PrimaryColor { get; init; } = string.Empty;

    /// <summary>As #RRGGBB, on which the text of the pages can be read, and their links, of the primary colour darkened.</summary>
    public string BackgroundColor { get; init; } = string.Empty;

    /// <summary>Shown to whoever signs in only once the application is in production.</summary>
    public string? LogoUrl { get; init; }
    public string? SupportUrl { get; init; }
    public string? PrivacyUrl { get; init; }
    public string? TermsUrl { get; init; }

    /// <summary>The version the caller loaded; when sent, an application changed since then is not overwritten (409).</summary>
    public long? Version { get; init; }
}

namespace AuthCenter.Contracts.Responses.Organizations;

public sealed class OrganizationApplicationListDto
{
    public IReadOnlyList<OrganizationApplicationSummaryDto> Applications { get; init; } = [];

    /// <summary>How many people may have access to an application in testing.</summary>
    public int MaxPeopleInTesting { get; init; }

    /// <summary>How many applications the organization may have in all, those that are off included.</summary>
    public int MaxApplicationsIncludingInactive { get; init; }

    /// <summary>Whether the caller may register another one now. An administrator of an active organization may until its limits.</summary>
    public bool CanCreate { get; init; }
}

public class OrganizationApplicationSummaryDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;

    /// <summary>Web or Browser.</summary>
    public string Type { get; init; } = string.Empty;
    public bool IsActive { get; init; }
    public bool InTesting { get; init; }

    /// <summary>How many people have access to it.</summary>
    public int People { get; init; }
}

public sealed class OrganizationApplicationDto : OrganizationApplicationSummaryDto
{
    public string ClientId { get; init; } = string.Empty;

    /// <summary>The address of AuthCenter that the SDK is configured with; null when AuthCenter has none configured.</summary>
    public string? Authority { get; init; }
    public IReadOnlyList<string> Scopes { get; init; } = [];

    public ApplicationAccessDto Access { get; init; } = new();
    public ApplicationAppearanceDto Appearance { get; init; } = new();
    public IReadOnlyList<string> RedirectUris { get; init; } = [];
    public IReadOnlyList<string> PostLogoutRedirectUris { get; init; } = [];
    public IReadOnlyList<string> AllowedOrigins { get; init; } = [];
    public string? BackchannelLogoutUri { get; init; }
    public int MaxPeopleInTesting { get; init; }
    public DateTime CreatedAt { get; init; }

    /// <summary>When it went to production; null while it is in testing.</summary>
    public DateTime? ProductionAt { get; init; }

    /// <summary>
    /// The addresses that production does not admit now: in testing, what is missing to go; in
    /// production, those whose domain was lost, which keep working.
    /// </summary>
    public IReadOnlyList<ApplicationAddressProblemDto> ProductionProblems { get; init; } = [];

    /// <summary>Send it back when changing how people sign in or how it looks: both changes move it.</summary>
    public long Version { get; init; }

    /// <summary>Send it back when changing the connection. A new name and a new secret change it too.</summary>
    public long ConnectionVersion { get; init; }
}

/// <summary>How people sign in. A passkey is always admitted.</summary>
public sealed class ApplicationAccessDto
{
    /// <summary>Who enters: Open or InviteOnly.</summary>
    public string Entry { get; init; } = string.Empty;
    public bool AllowPassword { get; init; }
    public bool AllowEmailLink { get; init; }
    public bool RequireMfa { get; init; }

    /// <summary>Empty when any address may enter.</summary>
    public IReadOnlyList<string> EmailDomains { get; init; } = [];
    public Guid? DefaultRoleId { get; init; }
}

/// <summary>How the sign-in looks. The logo is here even in testing, when whoever signs in is not shown it.</summary>
public sealed class ApplicationAppearanceDto
{
    public string Name { get; init; } = string.Empty;
    public string PrimaryColor { get; init; } = string.Empty;
    public string BackgroundColor { get; init; } = string.Empty;
    public string? LogoUrl { get; init; }
    public string? SupportUrl { get; init; }
    public string? PrivacyUrl { get; init; }
    public string? TermsUrl { get; init; }
}

public sealed class ApplicationAddressProblemDto
{
    public string Address { get; init; } = string.Empty;

    /// <summary>NotHttps, or DomainNotVerified: it is in no verified domain of the organization.</summary>
    public string Reason { get; init; } = string.Empty;
}

public sealed class CreatedOrganizationApplicationDto
{
    public OrganizationApplicationDto Application { get; init; } = new();

    /// <summary>Shown only here; null for an application in the browser.</summary>
    public string? ClientSecret { get; init; }
}

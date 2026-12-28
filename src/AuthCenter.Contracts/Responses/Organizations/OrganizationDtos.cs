namespace AuthCenter.Contracts.Responses.Organizations;

/// <summary>Where the panel starts: the person's organizations, and whether they may create another.</summary>
public sealed class OrganizationHomeDto
{
    public bool CanCreate { get; init; }

    /// <summary>The error code that creating one would answer now, or null when nothing prevents it.</summary>
    public string? CreationBlockedCode { get; init; }
    public string? TermsVersion { get; init; }
    public string? TermsUrl { get; init; }
    public string? DataProcessingUrl { get; init; }
    public IReadOnlyList<OrganizationSummaryDto> Organizations { get; init; } = [];
}

public sealed class OrganizationSummaryDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;

    /// <summary>Active or Suspended.</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>The caller's role: Administrator or Reader.</summary>
    public string Role { get; init; } = string.Empty;
}

public sealed class OrganizationDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;

    /// <summary>Active or Suspended.</summary>
    public string Status { get; init; } = string.Empty;
    public string? StatusReason { get; init; }

    /// <summary>The caller's role: Administrator or Reader.</summary>
    public string Role { get; init; } = string.Empty;
    public DateTime CreatedAt { get; init; }
    public long Version { get; init; }
}

public sealed class OrganizationMemberDto
{
    public Guid UserId { get; init; }
    public string FullName { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;

    /// <summary>Administrator or Reader.</summary>
    public string Role { get; init; } = string.Empty;

    /// <summary>Whether the person's account is active.</summary>
    public bool IsActive { get; init; }

    /// <summary>
    /// Whether the person can sign in to the panel: their account is active and their access to it was
    /// not withdrawn. An administrator who cannot does not count as one.
    /// </summary>
    public bool CanOpenPanel { get; init; }
    public DateTime JoinedAt { get; init; }

    /// <summary>Send it back when changing the member: a change of an older version is rejected with 409.</summary>
    public long Version { get; init; }
}

/// <summary>An organization as AuthCenter's administrator sees it in the list.</summary>
public class OrganizationListItemDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;

    /// <summary>Active, Suspended or Closed.</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>Whether an administrator who can open the panel is left: see <see cref="OrganizationMemberDto.CanOpenPanel"/>.</summary>
    public bool HasAdministrator { get; init; }
    public int MemberCount { get; init; }
    public int ApplicationCount { get; init; }
    public DateTime CreatedAt { get; init; }
}

public sealed class OrganizationDetailDto : OrganizationListItemDto
{
    /// <summary>Why it is suspended; null in any other status.</summary>
    public string? StatusReason { get; init; }
    public DateTime? StatusChangedAt { get; init; }
    public string AcceptedTermsVersion { get; init; } = string.Empty;
    public IReadOnlyList<OrganizationMemberDto> Members { get; init; } = [];
    public IReadOnlyList<OrganizationDetailDomainDto> Domains { get; init; } = [];
    public IReadOnlyList<OrganizationDetailApplicationDto> Applications { get; init; } = [];
}

public sealed class OrganizationDetailDomainDto
{
    public string Name { get; init; } = string.Empty;

    /// <summary>Pending, Verified or Lost.</summary>
    public string State { get; init; } = string.Empty;
    public DateTime? VerifiedAt { get; init; }
    public DateTime? LostAt { get; init; }

    /// <summary>As in <see cref="OrganizationDomainDto.LosesOn"/>.</summary>
    public DateTime? LosesOn { get; init; }
}

public sealed class OrganizationDetailApplicationDto
{
    public Guid Id { get; init; }
    public string Code { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public bool IsActive { get; init; }

    /// <summary>Null while it is in testing.</summary>
    public DateTime? ProductionAt { get; init; }
}

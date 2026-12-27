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

    /// <summary>Whether the person's account is active. An inactive administrator does not count as one.</summary>
    public bool IsActive { get; init; }
    public DateTime JoinedAt { get; init; }

    /// <summary>Send it back when changing the member: a change of an older version is rejected with 409.</summary>
    public long Version { get; init; }
}

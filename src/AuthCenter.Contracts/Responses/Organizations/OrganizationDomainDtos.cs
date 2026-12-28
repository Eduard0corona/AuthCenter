namespace AuthCenter.Contracts.Responses.Organizations;

public sealed class OrganizationDomainListDto
{
    public IReadOnlyList<OrganizationDomainDto> Domains { get; init; } = [];

    /// <summary>Whether the caller may add another one now. An administrator of an active organization may until its limit.</summary>
    public bool CanAdd { get; init; }
}

public sealed class OrganizationDomainDto
{
    public Guid Id { get; init; }

    /// <summary>As browsers send it: in ASCII and lower case.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>The TXT record that proves the domain: its name and its value.</summary>
    public string RecordName { get; init; } = string.Empty;
    public string RecordValue { get; init; } = string.Empty;

    /// <summary>Pending, Verified or Lost: it was verified, and its record is no longer found.</summary>
    public string State { get; init; } = string.Empty;
    public DateTime? VerifiedAt { get; init; }
    public DateTime? LostAt { get; init; }

    /// <summary>
    /// How many checks in a row did not find the record of a verified domain. Those that nobody made while
    /// the organization was stopped for long count too.
    /// </summary>
    public int FailedChecks { get; init; }

    /// <summary>When AuthCenter looks for the record again on its own; null while the domain is pending.</summary>
    public DateTime? NextCheckAt { get; init; }

    /// <summary>When a verified domain with failed checks stops counting as proven if nothing changes; null if there is nothing to fear.</summary>
    public DateTime? LosesOn { get; init; }
}

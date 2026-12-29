namespace AuthCenter.Contracts.Responses.Organizations;

/// <summary>A page of the people who are in an application.</summary>
public sealed class OrganizationPeopleDto
{
    public IReadOnlyList<OrganizationPersonDto> People { get; init; } = [];

    /// <summary>In all the pages.</summary>
    public int Total { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
}

/// <summary>All that an organization may know of somebody: who they are and what they have in this application.</summary>
public sealed class OrganizationPersonDto
{
    public Guid UserId { get; init; }
    public string FullName { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public IReadOnlyList<PersonRoleDto> Roles { get; init; } = [];
    public DateTime JoinedAt { get; init; }

    /// <summary>To this application; null if none is known: they have not entered it yet, or not since it is recorded.</summary>
    public DateTime? LastEntryAt { get; init; }
}

public sealed class PersonRoleDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
}

public sealed class OrganizationRoleDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;

    /// <summary>How many of the people who are in the application have it.</summary>
    public int People { get; init; }

    /// <summary>Whether whoever enters without an invitation that says another gets it.</summary>
    public bool IsDefault { get; init; }
}

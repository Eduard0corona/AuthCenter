namespace AuthCenter.Contracts.Responses.Organizations;

/// <summary>What happened in an organization, the newest first, by pages.</summary>
public sealed class OrganizationActivityDto
{
    public IReadOnlyList<OrganizationActivityEventDto> Events { get; init; } = [];

    /// <summary>What to ask for to get the events before these; null if there are none.</summary>
    public string? Before { get; init; }
}

/// <summary>All that an organization sees of an event.</summary>
public sealed class OrganizationActivityEventDto
{
    public Guid Id { get; init; }
    public DateTime At { get; init; }

    /// <summary>One of a closed list, which may grow.</summary>
    public string Kind { get; init; } = string.Empty;

    /// <summary>False for a sign-in that failed.</summary>
    public bool Succeeded { get; init; }

    /// <summary>As it is called now; null if the event is not of one application.</summary>
    public string? ApplicationName { get; init; }

    /// <summary>Who did it; null if it was <see cref="Person"/>, or if it is not known who was trying to sign in as them.</summary>
    public ActivityPersonDto? Actor { get; init; }

    /// <summary>Whom it is about; null if it is about nobody, or about an invited address that may have no account.</summary>
    public ActivityPersonDto? Person { get; init; }

    /// <summary>
    /// The role that somebody got or was invited to, the roles they were left with, separated by commas, the
    /// role that was created or deleted, or the domain. In the team, a role is Administrator or Reader.
    /// </summary>
    public string? Detail { get; init; }
}

/// <summary>Somebody, as far as the organization may know who they are.</summary>
public sealed class ActivityPersonDto
{
    public const string Named = "Person";
    public const string Gone = "Gone";
    public const string AuthCenter = "AuthCenter";

    /// <summary>
    /// Person, the only one with a name; Gone, whoever left the application or deleted their
    /// account; or AuthCenter, its administrator or its own checks.
    /// </summary>
    public string Kind { get; init; } = string.Empty;
    public string? Name { get; init; }

    /// <summary>Only of whoever is in now: null for somebody the organization withdrew and for a former member of the team.</summary>
    public string? Email { get; init; }
}

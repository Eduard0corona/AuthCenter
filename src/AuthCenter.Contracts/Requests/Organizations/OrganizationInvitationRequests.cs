namespace AuthCenter.Contracts.Requests.Organizations;

public sealed class InviteToTeamRequest
{
    public string Email { get; init; } = string.Empty;

    /// <summary>Administrator or Reader.</summary>
    public string Role { get; init; } = string.Empty;
}

public sealed class InviteToApplicationRequest
{
    public string Email { get; init; } = string.Empty;

    /// <summary>One of the active roles of the application, which the person gets by accepting; none if it is left out.</summary>
    public Guid? RoleId { get; init; }
}

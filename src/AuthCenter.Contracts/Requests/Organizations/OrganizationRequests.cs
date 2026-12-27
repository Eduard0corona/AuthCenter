namespace AuthCenter.Contracts.Requests.Organizations;

public sealed class CreateOrganizationRequest
{
    public string Name { get; init; } = string.Empty;

    /// <summary>The version of the terms the person was shown; creating needs the current one.</summary>
    public string? AcceptedTermsVersion { get; init; }
}

public sealed class ChangeOrganizationMemberRequest
{
    /// <summary>Administrator or Reader.</summary>
    public string Role { get; init; } = string.Empty;

    /// <summary>The version the caller loaded; when sent, a member changed since then is not overwritten (409).</summary>
    public long? Version { get; init; }
}

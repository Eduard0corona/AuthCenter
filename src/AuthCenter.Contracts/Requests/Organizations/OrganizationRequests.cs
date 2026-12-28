using AuthCenter.Contracts.Requests.Common;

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

/// <summary>Suspending, reactivating or reopening an organization.</summary>
public sealed class ChangeOrganizationStatusRequest
{
    /// <summary>1 to 500 characters. That of a suspension is shown to the organization's members.</summary>
    public string Reason { get; init; } = string.Empty;
}

public sealed class AppointOrganizationAdministratorRequest
{
    /// <summary>Of an active account with that email confirmed.</summary>
    public string Email { get; init; } = string.Empty;

    /// <summary>1 to 500 characters, for the audit log.</summary>
    public string Reason { get; init; } = string.Empty;
}

public sealed class OrganizationQuery : PaginationQuery
{
    /// <summary>Part of the organization's name or of the email of any of its members.</summary>
    public string? Search { get; init; }

    /// <summary>Active, Suspended or Closed.</summary>
    public string? Status { get; init; }

    /// <summary>True for those without an administrator who can open the panel; false for the others.</summary>
    public bool? WithoutAdministrator { get; init; }
}

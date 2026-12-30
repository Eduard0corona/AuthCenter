namespace AuthCenter.Contracts.Responses.Auth;

/// <summary>What an invitation offers to whoever holds its link, before anybody accepts it.</summary>
public sealed class InvitationOfferDto
{
    public string OrganizationName { get; init; } = string.Empty;

    /// <summary>Null when it is to the team of the organization.</summary>
    public string? ApplicationName { get; init; }

    /// <summary>The application to sign in to: that of the invitation or, for the team, the organizations panel.</summary>
    public string ApplicationCode { get; init; } = string.Empty;

    /// <summary><c>Administrator</c> or <c>Reader</c>, when it is to the team.</summary>
    public string? MemberRole { get; init; }
    public string Email { get; init; } = string.Empty;

    /// <summary>What the application may ask for of the person, which accepting gives it.</summary>
    public IReadOnlyList<string> Scopes { get; init; } = [];

    /// <summary>AuthCenter has not checked whose the application is.</summary>
    public bool InTesting { get; init; }

    /// <summary>
    /// The proven domain of the organization that covers the address of the application. Null in testing,
    /// in production if that domain was lost, and when it is to the team.
    /// </summary>
    public string? VerifiedDomain { get; init; }

    /// <summary>The host of that address, in ASCII, as browsers show it. Empty when it is to the team.</summary>
    public string RedirectHost { get; init; } = string.Empty;

    /// <summary>
    /// What the address has: <c>None</c> or <c>Unconfirmed</c> (nobody proved that it is theirs), and they
    /// register; <c>NeedsRecovery</c>, and they reset its password; <c>NeedsAdministrator</c>, which has no
    /// password to reset, so they ask AuthCenter's administrator; or <c>Ready</c>, and they sign in.
    /// </summary>
    public string Account { get; init; } = string.Empty;

    /// <summary>
    /// Whether a <c>Ready</c> account has a password to sign in with. One that a company's provider or directory
    /// created may have none.
    /// </summary>
    public bool HasPassword { get; init; }

    /// <summary>Whether a <c>Ready</c> account without one may make it by recovering it, where a password lets them in.</summary>
    public bool CanGetPassword { get; init; }

    /// <summary>Whether registering takes a password.</summary>
    public bool AsksPassword { get; init; }

    /// <summary>
    /// Whoever is signed in has the account of the address, so they can accept, whatever
    /// <see cref="Account"/> says: accepting also confirms it.
    /// </summary>
    public bool IsSignedIn { get; init; }

    /// <summary>The person who is signed in accepted it already.</summary>
    public bool IsAccepted { get; init; }

    /// <summary>Where they go then, as when they accepted it.</summary>
    public AcceptedInvitationDto? Accepted { get; init; }
}

public sealed class AcceptedInvitationDto
{
    /// <summary>Where to go to use the application, when it was to one.</summary>
    public string? ApplicationUrl { get; init; }

    /// <summary>The organization whose team they joined, when it was to the team.</summary>
    public Guid? OrganizationId { get; init; }
}

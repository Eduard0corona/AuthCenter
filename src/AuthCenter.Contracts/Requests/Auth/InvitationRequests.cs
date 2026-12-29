namespace AuthCenter.Contracts.Requests.Auth;

/// <summary>The invitation of an emailed link, to see what it offers or to accept it.</summary>
public sealed class InvitationRequest
{
    public string Token { get; init; } = string.Empty;
}

/// <summary>Creates the account of the invited address, or takes back one that nobody confirmed.</summary>
public sealed class RegisterInvitedRequest
{
    public string Token { get; init; } = string.Empty;
    public string FullName { get; init; } = string.Empty;

    /// <summary>When the offer says that it asks for one; otherwise it is ignored.</summary>
    public string? Password { get; init; }
}

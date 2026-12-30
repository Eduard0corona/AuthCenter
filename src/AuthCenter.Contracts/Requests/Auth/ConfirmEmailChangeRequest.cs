namespace AuthCenter.Contracts.Requests.Auth;

/// <summary>The link of the email, and that the account is theirs: its password, or the open session of the caller.</summary>
public class ConfirmEmailChangeRequest
{
    public Guid UserId { get; init; }
    public string NewEmail { get; init; } = string.Empty;
    public string Token { get; init; } = string.Empty;
    public string? Password { get; init; }
}

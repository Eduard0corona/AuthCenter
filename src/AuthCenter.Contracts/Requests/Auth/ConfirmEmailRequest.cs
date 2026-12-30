namespace AuthCenter.Contracts.Requests.Auth;

/// <summary>
/// The link of the email, and that the account is theirs: its password, the open session of the caller, or
/// a new password, which takes the account from whoever may have created it before.
/// </summary>
public class ConfirmEmailRequest
{
    public string Email { get; init; } = string.Empty;
    public string Token { get; init; } = string.Empty;
    public string? Password { get; init; }
    public string? NewPassword { get; init; }
}

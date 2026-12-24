namespace AuthCenter.Contracts.Responses.Auth;

public sealed class PairingCodeResponse
{
    public string Code { get; init; } = string.Empty;

    /// <summary>Seconds the code lasts.</summary>
    public int ExpiresIn { get; init; }
}

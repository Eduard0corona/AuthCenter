namespace AuthCenter.Contracts.Requests.Auth;

public sealed class BeginPhonePairingRequest
{
    public string Code { get; init; } = string.Empty;

    /// <summary>Confirm with a passkey the account already has on the phone instead of creating one.</summary>
    public bool UseExistingPasskey { get; init; }
}

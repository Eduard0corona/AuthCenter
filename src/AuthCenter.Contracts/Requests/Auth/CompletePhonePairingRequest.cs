namespace AuthCenter.Contracts.Requests.Auth;

public sealed class CompletePhonePairingRequest
{
    public string Code { get; init; } = string.Empty;
    public bool UseExistingPasskey { get; init; }
    public string CredentialJson { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public PushSubscriptionDto Subscription { get; init; } = new();
}

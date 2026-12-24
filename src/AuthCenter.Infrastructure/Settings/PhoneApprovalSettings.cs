namespace AuthCenter.Infrastructure.Settings;

/// <summary>
/// Approving a sign-in from a linked phone. It is off, and nothing offers it, until the VAPID key pair
/// that identifies this server to the push services is configured.
/// </summary>
public sealed class PhoneApprovalSettings
{
    private static readonly string[] KnownPushHosts =
        ["fcm.googleapis.com", "*.push.apple.com", "updates.push.services.mozilla.com", "*.notify.windows.com"];

    /// <summary>How a push service can contact the operator: a <c>mailto:</c> or <c>https:</c> address.</summary>
    public string VapidSubject { get; init; } = string.Empty;

    /// <summary>Uncompressed P-256 public key, base64url. Browsers subscribe with it.</summary>
    public string VapidPublicKey { get; init; } = string.Empty;

    /// <summary>P-256 private key, base64url.</summary>
    public string VapidPrivateKey { get; init; } = string.Empty;

    /// <summary>Hosts notifications may be sent to, replacing the known push services when set.</summary>
    public string[] AllowedPushHosts { get; init; } = [];

    public bool IsConfigured => !string.IsNullOrWhiteSpace(VapidPublicKey) && !string.IsNullOrWhiteSpace(VapidPrivateKey);
    public IReadOnlyList<string> PushHosts => AllowedPushHosts.Length > 0 ? AllowedPushHosts : KnownPushHosts;
}

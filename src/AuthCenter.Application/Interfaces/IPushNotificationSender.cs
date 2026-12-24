namespace AuthCenter.Application.Interfaces;

public enum PushDeliveryResult
{
    Delivered,

    /// <summary>The push service no longer knows the subscription: it will never work again.</summary>
    SubscriptionGone,
    Failed
}

/// <summary>A browser's push subscription. The endpoint is a secret address: whoever holds it can write to it.</summary>
public sealed record PushTarget(string Endpoint, string P256dh, string Auth);

/// <summary>Sends encrypted notifications to browsers through their push service (RFC 8030, 8291 and 8292).</summary>
public interface IPushNotificationSender
{
    /// <summary>Whether the address, which the browser supplies, belongs to a known push service.</summary>
    bool IsAllowedEndpoint(string? endpoint);

    /// <summary>Never throws for a failed delivery: the notification is a convenience, not the only way in.</summary>
    Task<PushDeliveryResult> SendAsync(PushTarget target, string payloadJson, TimeSpan timeToLive, CancellationToken ct = default);
}

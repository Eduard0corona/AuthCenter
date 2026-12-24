namespace AuthCenter.Contracts.Requests.Auth;

/// <summary>Where a browser receives its notifications, as its push service issued it.</summary>
public sealed class PushSubscriptionDto
{
    public string Endpoint { get; init; } = string.Empty;
    public string P256dh { get; init; } = string.Empty;
    public string Auth { get; init; } = string.Empty;
}

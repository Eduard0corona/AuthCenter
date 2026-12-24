namespace AuthCenter.Contracts.Responses.Auth;

public sealed class ApprovalDevicesDto
{
    /// <summary>False when this server cannot send notifications: there is nothing to offer.</summary>
    public bool Configured { get; init; }
    public IReadOnlyList<ApprovalDeviceDto> Devices { get; init; } = [];
}

public sealed class ApprovalDeviceDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public DateTime CreatedAt { get; init; }
    public DateTime? LastUsedAt { get; init; }
    public bool NotificationsEnabled { get; init; }
}

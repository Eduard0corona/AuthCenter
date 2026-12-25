namespace AuthCenter.Contracts.Responses.Auth;

public sealed class PhoneApprovalStartedDto
{
    /// <summary>Shown only where the user is signing in; the phone never receives it.</summary>
    public int Number { get; init; }

    /// <summary>Seconds the request lasts.</summary>
    public int ExpiresIn { get; init; }
}

/// <summary>What a phone knows about itself.</summary>
public sealed class PhoneStateDto
{
    public bool Linked { get; init; }
    public string? Name { get; init; }
    public string? Email { get; init; }
    public bool NotificationsEnabled { get; init; }

    /// <summary>The key browsers subscribe with; null when this server cannot send notifications.</summary>
    public string? VapidPublicKey { get; init; }
    public PendingSignInDto? Request { get; init; }
}

public sealed class PendingSignInDto
{
    public Guid Id { get; init; }
    public string ApplicationName { get; init; } = string.Empty;
    public string? UserAgent { get; init; }
    public string? IpAddress { get; init; }
    public DateTime CreatedAt { get; init; }

    /// <summary>Seconds left to answer.</summary>
    public int ExpiresIn { get; init; }
}

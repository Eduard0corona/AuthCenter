namespace AuthCenter.Contracts.Requests.Organizations;

/// <summary>Replaces how people sign in to the application: what is left out is off, or empty.</summary>
public sealed class UpdateApplicationAccessRequest
{
    /// <summary>Who enters: Open, whoever has an account, or InviteOnly.</summary>
    public string Entry { get; init; } = string.Empty;

    /// <summary>This or the emailed link, at least one. Without passwords nobody creates an account by themselves.</summary>
    public bool AllowPassword { get; init; }
    public bool AllowEmailLink { get; init; }
    public bool RequireMfa { get; init; }

    /// <summary>The domains of the addresses that may enter or be invited, at most 20; empty for any. Whoever is already in stays.</summary>
    public IReadOnlyList<string> EmailDomains { get; init; } = [];

    /// <summary>A role of the application, for whoever enters without another one.</summary>
    public Guid? DefaultRoleId { get; init; }

    /// <summary>The version the caller loaded; when sent, an application changed since then is not overwritten (409).</summary>
    public long? Version { get; init; }
}

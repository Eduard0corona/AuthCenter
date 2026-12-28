namespace AuthCenter.Contracts.Requests.Organizations;

public sealed class CreateOrganizationApplicationRequest
{
    public string Name { get; init; } = string.Empty;

    /// <summary>Web, with a server that keeps the secret, or Browser, without one.</summary>
    public string Type { get; init; } = string.Empty;

    /// <summary>Where the application is; its addresses for signing in and out are proposed from it.</summary>
    public string Url { get; init; } = string.Empty;
}

public sealed class UpdateOrganizationApplicationRequest
{
    public string Name { get; init; } = string.Empty;

    /// <summary>Who enters: Open, whoever has an account, or InviteOnly.</summary>
    public string Entry { get; init; } = string.Empty;

    /// <summary>The version the caller loaded; when sent, an application changed since then is not overwritten (409).</summary>
    public long? Version { get; init; }
}

/// <summary>Replaces every address of the connection. At most 20 of each kind.</summary>
public sealed class UpdateApplicationConnectionRequest
{
    /// <summary>Where people return after signing in; at least one.</summary>
    public IReadOnlyList<string> RedirectUris { get; init; } = [];

    /// <summary>Where they return after signing out.</summary>
    public IReadOnlyList<string> PostLogoutRedirectUris { get; init; } = [];

    /// <summary>Browser origins (scheme://host[:port]) that may call the token endpoint.</summary>
    public IReadOnlyList<string> AllowedOrigins { get; init; } = [];

    /// <summary>Where AuthCenter tells the application that a session ended: https, and not on localhost.</summary>
    public string? BackchannelLogoutUri { get; init; }

    /// <summary>The <c>ConnectionVersion</c> the caller loaded; when sent, a connection changed since then is not overwritten (409).</summary>
    public long? Version { get; init; }
}

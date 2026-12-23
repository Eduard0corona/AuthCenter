namespace AuthCenter.Infrastructure.Settings;

public class GitHubAuthSettings
{
    public string ClientId { get; init; } = string.Empty;

    /// <summary>
    /// Client secret of the GitHub application. AuthCenter needs it to ask GitHub whether an access
    /// token was issued to this application; without it GitHub sign-in stays off.
    /// </summary>
    public string ClientSecret { get; init; } = string.Empty;
}

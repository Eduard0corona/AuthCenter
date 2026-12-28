namespace AuthCenter.Contracts.Responses.OAuth;

public class OAuthInteractionResponse
{
    public string ClientId { get; init; } = string.Empty;
    public string ClientDisplayName { get; init; } = string.Empty;
    public string ApplicationCode { get; init; } = string.Empty;
    public string ApplicationName { get; init; } = string.Empty;
    public IList<string> Scopes { get; init; } = [];
    public bool RequiresConsent { get; init; }

    /// <summary>The current session is too old for the request (prompt=login or max_age).</summary>
    public bool RequiresReauthentication { get; init; }

    /// <summary>What to tell people about the application of an organization; null for AuthCenter's own.</summary>
    public ExternalInteractionResponse? External { get; init; }

    public DateTime ExpiresAt { get; init; }
}

public sealed class ExternalInteractionResponse
{
    /// <summary>Who gets the person's data.</summary>
    public string OrganizationName { get; init; } = string.Empty;

    /// <summary>Whom the page asks. Their acceptance has to name them.</summary>
    public Guid PersonId { get; init; }

    /// <summary>The person's address now, which is the one the application would get: their session may remember an older one.</summary>
    public string? Email { get; init; }

    /// <summary>AuthCenter has not checked whose the application is.</summary>
    public bool InTesting { get; init; }

    /// <summary>Accepting gives the person access; they have none yet.</summary>
    public bool IsFirstEntry { get; init; }

    /// <summary>Why accepting would not work now: APPLICATION_TEST_LIMIT_REACHED or EMAIL_NOT_CONFIRMED.</summary>
    public string? BlockedCode { get; init; }
}

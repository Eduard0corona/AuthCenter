using AuthCenter.Contracts.Responses.Federation;

namespace AuthCenter.Contracts.Responses.OAuth;

public class OAuthInteractionResponse
{
    public string ClientId { get; init; } = string.Empty;
    public string ClientDisplayName { get; init; } = string.Empty;
    public string ApplicationCode { get; init; } = string.Empty;
    public string ApplicationName { get; init; } = string.Empty;
    public IList<string> Scopes { get; init; } = [];
    public bool RequiresConsent { get; init; }

    /// <summary>The current session does not serve for the request: it is too old (prompt=login or max_age), or not one that the application takes.</summary>
    public bool RequiresReauthentication { get; init; }

    /// <summary>
    /// The one to sign in again with, because the organization of the application requires its own of this person.
    /// Null when it does not, or when they came with it.
    /// </summary>
    public FederationProviderSummary? RequiredProvider { get; init; }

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

    /// <summary>
    /// The proven domain of the organization that covers the address the person goes back to. Null in
    /// testing, and in production if that domain was lost.
    /// </summary>
    public string? VerifiedDomain { get; init; }

    /// <summary>The host of that address, in ASCII, as browsers show it.</summary>
    public string RedirectHost { get; init; } = string.Empty;

    /// <summary>Accepting gives the person access; they have none yet.</summary>
    public bool IsFirstEntry { get; init; }

    /// <summary>Why accepting would not work now: APPLICATION_TEST_LIMIT_REACHED or EMAIL_NOT_CONFIRMED.</summary>
    public string? BlockedCode { get; init; }
}

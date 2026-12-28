using System.Text.Json.Serialization;

namespace AuthCenter.Contracts.Requests.OAuth;

public class CompleteAuthorizationRequest
{
    private readonly bool _consent = true;

    public string? InteractionId { get; init; }

    /// <summary>
    /// What the person answered. Left out, it counts as accepting for the applications of AuthCenter;
    /// for those of an organization it is no answer.
    /// </summary>
    public bool Consent
    {
        get => _consent;
        init => (_consent, IsAnswered) = (value, true);
    }

    /// <summary>Whether the request says <see cref="Consent"/>.</summary>
    [JsonIgnore]
    public bool IsAnswered { get; private init; }

    /// <summary>Whom the page asked. An organization's application needs it: another account may have signed in since.</summary>
    public Guid? PersonId { get; init; }
}

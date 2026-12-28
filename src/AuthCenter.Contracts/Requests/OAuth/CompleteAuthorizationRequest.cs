namespace AuthCenter.Contracts.Requests.OAuth;

public class CompleteAuthorizationRequest
{
    public string? InteractionId { get; init; }

    /// <summary>
    /// What the person answered. Left out, it counts as accepting for the applications of AuthCenter;
    /// for those of an organization it is no answer.
    /// </summary>
    public bool? Consent { get; init; }
}

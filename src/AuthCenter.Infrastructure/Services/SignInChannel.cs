namespace AuthCenter.Infrastructure.Services;

/// <summary>
/// Where the request signs people in from. The applications of an organization are only entered from
/// the hosted login, whose session stays in AuthCenter; the JSON API would hand their tokens over
/// without the person having accepted anything.
/// </summary>
public sealed class SignInChannel
{
    /// <summary>Only the hosted login's own controller turns it on.</summary>
    public bool IsHostedLogin { get; set; }
}

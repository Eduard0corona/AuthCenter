namespace AuthCenter.Contracts.Requests.Organizations;

public sealed class PromoteApplicationRequest
{
    /// <summary>The <c>ConnectionVersion</c> the caller saw. Required, because there is no way back: addresses changed since then are not promoted (409).</summary>
    public long? ConnectionVersion { get; init; }
}

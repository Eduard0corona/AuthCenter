namespace AuthCenter.Contracts.Requests.Organizations;

/// <summary>What the caller saw. Both are required, because there is no way back: what changed since then is not promoted (409).</summary>
public sealed class PromoteApplicationRequest
{
    /// <summary>The <c>ConnectionVersion</c>, of its addresses.</summary>
    public long? ConnectionVersion { get; init; }

    /// <summary>The <c>Version</c>, of how people sign in and how it looks.</summary>
    public long? Version { get; init; }
}

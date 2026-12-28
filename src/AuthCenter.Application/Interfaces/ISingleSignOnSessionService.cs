using AuthCenter.Application.Common;

namespace AuthCenter.Application.Interfaces;

/// <summary>
/// Ends hosted-login single sign-on sessions together with everything they authorized: the
/// session record, the OAuth grants it produced and a back-channel logout notification to every
/// client that received tokens through it.
/// </summary>
public interface ISingleSignOnSessionService
{
    Task<OperationResult> EndSessionAsync(Guid userId, Guid sessionId, string reason, CancellationToken ct = default);

    /// <summary>
    /// Ends what the client of an organization's application holds from these sessions of the person: its
    /// refresh tokens and unredeemed codes. The sessions go on. With <paramref name="notify"/> it is told
    /// once, of the person, unless each of the sessions ended and told it already; without it, because the
    /// client asked for it. Does nothing if the client was not in them.
    /// </summary>
    Task EndClientAsync(Guid userId, IReadOnlyCollection<Guid> sessionIds, Guid oauthClientId, bool notify, CancellationToken ct = default);
}

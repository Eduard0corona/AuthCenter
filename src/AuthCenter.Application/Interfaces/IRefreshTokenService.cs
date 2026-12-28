using AuthCenter.Application.Models;
using AuthCenter.Domain.Entities;

namespace AuthCenter.Application.Interfaces;

public interface IRefreshTokenService
{
    Task<RefreshToken> CreateAsync(Guid userId, string applicationCode, string tokenHash, string? ipAddress, string? userAgent, AuthenticationContext? authentication = null, CancellationToken ct = default);
    Task<RefreshToken?> FindByHashAsync(string tokenHash, CancellationToken ct = default);

    /// <summary>
    /// Joins a new hosted-login sign-in to the single sign-on session the browser already holds.
    /// The same account re-authenticating keeps that session, and the sid clients know, with the
    /// new authentication time and methods; another account signing in ends the previous session.
    /// Returns the session the browser continues with.
    /// </summary>
    Task<Guid> ContinueBrowserSessionAsync(Guid? currentSessionId, Guid userId, Guid newSessionId, CancellationToken ct = default);
    Task<RefreshToken?> FindByIdAsync(Guid tokenId, CancellationToken ct = default);
    Task<IReadOnlyList<RefreshToken>> GetActiveSessionsAsync(Guid userId, CancellationToken ct = default);
    Task RevokeAsync(RefreshToken token, string? replacedByHash, CancellationToken ct = default);
    Task<bool> TryRotateAsync(
        RefreshToken token,
        Guid replacementTokenId,
        string replacementTokenHash,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default);
    Task RevokeAllForUserAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Ends every session of the user, and the application grants, except this session and the grants it authorized.</summary>
    Task RevokeOthersForUserAsync(Guid userId, Guid keepSessionId, CancellationToken ct = default);
    Task RevokeAllForUserAsync(Guid userId, string applicationCode, CancellationToken ct = default);

    /// <summary>
    /// Ends the client grants of an organization's application, whoever they are of, and tells its clients. The
    /// browser's AuthCenter session is not touched, even if it was opened from that application. Call
    /// it in the transaction that turns the application off.
    /// </summary>
    Task RevokeApplicationGrantsAsync(Guid applicationSystemId, CancellationToken ct = default);

    /// <summary>
    /// The same for one person, whatever session the grants came from. The application is told now, and
    /// not again when those sessions end. Call it in the transaction that takes the person's access away.
    /// </summary>
    Task RevokeApplicationGrantsAsync(Guid applicationSystemId, Guid userId, CancellationToken ct = default);

    /// <summary>
    /// Ends the grants that one client got from these sessions of the person, without telling it. Call it in
    /// the transaction that forgets that the client was in them.
    /// </summary>
    Task RevokeSessionGrantsAsync(Guid userId, IReadOnlyCollection<Guid> sessionIds, Guid oauthClientId, CancellationToken ct = default);
}

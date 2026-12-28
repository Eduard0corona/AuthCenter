using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services;

public sealed class SingleSignOnSessionService : ISingleSignOnSessionService
{
    private readonly AuthCenterDbContext _db;
    private readonly BackchannelLogoutQueue _backchannel;
    private readonly IRefreshTokenService _refreshTokens;
    private readonly IAuditService _audit;
    private readonly IDateTimeProvider _clock;

    public SingleSignOnSessionService(
        AuthCenterDbContext db, BackchannelLogoutQueue backchannel, IRefreshTokenService refreshTokens, IAuditService audit, IDateTimeProvider clock)
    {
        _db = db;
        _backchannel = backchannel;
        _refreshTokens = refreshTokens;
        _audit = audit;
        _clock = clock;
    }

    public async Task<OperationResult> EndSessionAsync(Guid userId, Guid sessionId, string reason, CancellationToken ct = default)
    {
        var session = await _db.RefreshTokens.FirstOrDefaultAsync(
            token => token.Id == sessionId && token.UserId == userId && token.OAuthClientId == null, ct);
        if (session is null)
            return OperationResult.Failure("SESSION_NOT_FOUND", "Session not found.");
        if (session.RevokedAt is not null)
            return OperationResult.Failure("SESSION_ALREADY_REVOKED", "Session is already revoked.");

        var now = _clock.UtcNow;
        session.RevokedAt = now;

        // The application grants the session authorized end with it: their refresh tokens would
        // otherwise keep the user signed in to those applications after signing out here.
        var grants = await _db.RefreshTokens
            .Where(token => token.UserId == userId && token.SessionId == sessionId && token.OAuthClientId != null && token.RevokedAt == null)
            .ToListAsync(ct);
        foreach (var grant in grants)
            grant.RevokedAt = now;

        var notified = await _backchannel.EnqueueAsync(userId, [sessionId], null, ct);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return OperationResult.Failure("SESSION_ALREADY_REVOKED", "Session is already revoked.");
        }

        await _audit.LogAsync(
            "SSO_SESSION_ENDED",
            userId: userId,
            entityName: "Session",
            entityId: sessionId.ToString(),
            metadata: new { reason, revokedGrants = grants.Count, notifiedClients = notified },
            ct: ct);
        return OperationResult.Success();
    }

    public Task EndClientAsync(Guid userId, Guid sessionId, Guid oauthClientId, CancellationToken ct = default) =>
        _db.RunRetriableAsync(async () =>
        {
            var application = await _db.OAuthClients.Where(client => client.Id == oauthClientId).Select(client => client.ApplicationSystem).AsNoTracking().SingleAsync(ct);
            await using var transaction = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
            // Not while the client is given a code: it would be left with it, and nobody would know that it was in the session.
            await OrganizationLock.AcquireForPeopleOfApplicationAsync(_db, application.Id, ct);
            var participation = await _db.SingleSignOnSessionClients
                .SingleOrDefaultAsync(item => item.UserId == userId && item.SessionId == sessionId && item.OAuthClientId == oauthClientId, ct);
            // It had signed out already, or never got anything. The organization is not told that somebody who was not in it tried.
            if (participation is null)
                return false;

            await _backchannel.EnqueueAsync(userId, [sessionId], application.Id, ct);
            // Told now, and not again when the session ends.
            _db.SingleSignOnSessionClients.Remove(participation);
            _db.AddAudit("APPLICATION_SIGNED_OUT", application.OrganizationId!.Value, userId, "Session", sessionId, new { applicationSystemId = application.Id }, _clock.UtcNow, application.Code);
            await _db.SaveChangesAsync(ct);
            await _refreshTokens.RevokeSessionGrantsAsync(userId, sessionId, oauthClientId, ct);
            if (transaction is not null)
                await transaction.CommitAsync(ct);
            return true;
        });
}

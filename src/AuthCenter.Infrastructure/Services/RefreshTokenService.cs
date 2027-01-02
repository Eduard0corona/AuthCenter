using AuthCenter.Application.Models;
using AuthCenter.Application.Interfaces;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services;

public class RefreshTokenService : IRefreshTokenService
{
    /// <summary>
    /// How long what an organization's identity provider said is good for, in the browser and in its
    /// applications: the most that somebody it no longer vouches for stays in. Only it starts another.
    /// </summary>
    public static readonly TimeSpan OrganizationSessionLifetime = TimeSpan.FromHours(24);

    private readonly AuthCenterDbContext _db;
    private readonly IDateTimeProvider _dateTimeProvider;
    private readonly BackchannelLogoutQueue _backchannel;
    private readonly JwtSettings _jwtSettings;

    public RefreshTokenService(
        AuthCenterDbContext db,
        IDateTimeProvider dateTimeProvider,
        BackchannelLogoutQueue backchannel,
        IOptions<JwtSettings> jwtSettings)
    {
        _db = db;
        _dateTimeProvider = dateTimeProvider;
        _backchannel = backchannel;
        _jwtSettings = jwtSettings.Value;
    }

    public async Task<RefreshToken> CreateAsync(Guid userId, string applicationCode, string tokenHash, string? ipAddress, string? userAgent, AuthenticationContext? authentication = null, CancellationToken ct = default)
    {
        var context = authentication ?? AuthenticationContext.Password;
        var now = _dateTimeProvider.UtcNow;
        var expiresAt = now.AddDays(_jwtSettings.RefreshTokenDays);
        if (context.OrganizationId is not null)
        {
            // Whoever forgot it must not give another day: only the answer of the provider starts one.
            var end = context.OrganizationSessionEndsAt ?? throw new ArgumentException("The session of an organization has an end.", nameof(authentication));
            expiresAt = end < expiresAt ? end : expiresAt;
        }
        var token = new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            ApplicationCode = applicationCode,
            TokenHash = tokenHash,
            CreatedAt = now,
            ExpiresAt = expiresAt,
            IpAddress = ipAddress,
            UserAgent = userAgent,
            AuthenticatedAt = now,
            AuthenticationMethods = context.MethodsValue,
            AssuranceLevel = (int)context.Assurance,
            OrganizationId = context.OrganizationId
        };
        _db.RefreshTokens.Add(token);
        await _db.SaveChangesAsync(ct);
        return token;
    }

    public async Task<Guid> ContinueBrowserSessionAsync(Guid? currentSessionId, Guid userId, Guid newSessionId, CancellationToken ct = default)
    {
        if (currentSessionId is not { } currentId || currentId == newSessionId)
            return newSessionId;

        var now = _dateTimeProvider.UtcNow;
        var sessions = await _db.RefreshTokens
            .Where(token => (token.Id == currentId || token.Id == newSessionId) && token.OAuthClientId == null)
            .ToListAsync(ct);
        var current = sessions.FirstOrDefault(token => token.Id == currentId && token.RevokedAt == null && token.ExpiresAt > now);
        var fresh = sessions.FirstOrDefault(token => token.Id == newSessionId && token.UserId == userId && token.RevokedAt == null);
        if (current is null || fresh is null)
            return newSessionId;

        if (current.UserId != userId)
        {
            // Another account signed in on this browser, so the previous account's session ends.
            current.RevokedAt = now;
            await _db.SaveChangesAsync(ct);
            return newSessionId;
        }

        // The same account re-authenticated (prompt=login, max_age, step-up): the session and its
        // sid stay, and the latest authentication defines auth_time, amr and acr from now on.
        // The credentials of the earlier sign-ins end here: FirstPartySessionCheck refuses those issued for
        // another application or before AuthenticatedAt, which revoking by ApplicationCode no longer reaches.
        current.AuthenticatedAt = fresh.AuthenticatedAt;
        current.AuthenticationMethods = fresh.AuthenticationMethods;
        current.AssuranceLevel = fresh.AssuranceLevel;
        current.ApplicationCode = fresh.ApplicationCode;
        // Also when it is null: whoever signs in by their own means is no longer confined to an organization.
        current.OrganizationId = fresh.OrganizationId;
        current.IpAddress = fresh.IpAddress;
        current.UserAgent = fresh.UserAgent;
        // One that an organization opened ends when it says, whatever the browser had before.
        if (fresh.OrganizationId is not null || fresh.ExpiresAt > current.ExpiresAt)
            current.ExpiresAt = fresh.ExpiresAt;
        fresh.RevokedAt = now;
        await _db.SaveChangesAsync(ct);
        return current.Id;
    }

    public Task<RefreshToken?> FindByHashAsync(string tokenHash, CancellationToken ct = default) =>
        _db.RefreshTokens
            .Include(rt => rt.User)
            .FirstOrDefaultAsync(rt => rt.TokenHash == tokenHash, ct);

    public Task<RefreshToken?> FindByIdAsync(Guid tokenId, CancellationToken ct = default) =>
        _db.RefreshTokens.FirstOrDefaultAsync(rt => rt.Id == tokenId, ct);

    public async Task<IReadOnlyList<RefreshToken>> GetActiveSessionsAsync(Guid userId, CancellationToken ct = default) =>
        await _db.RefreshTokens
            .Where(rt => rt.UserId == userId && rt.RevokedAt == null && rt.ExpiresAt > _dateTimeProvider.UtcNow)
            .AsNoTracking()
            .ToListAsync(ct);

    public async Task RevokeAsync(RefreshToken token, string? replacedByHash, CancellationToken ct = default)
    {
        token.RevokedAt = _dateTimeProvider.UtcNow;
        token.ReplacedByTokenHash = replacedByHash;
        await _db.SaveChangesAsync(ct);
    }

    public async Task<bool> TryRotateAsync(
        RefreshToken token,
        Guid replacementTokenId,
        string replacementTokenHash,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default)
    {
        var now = _dateTimeProvider.UtcNow;
        token.RevokedAt = now;
        token.ReplacedByTokenHash = replacementTokenHash;

        _db.RefreshTokens.Add(new RefreshToken
        {
            Id = replacementTokenId,
            UserId = token.UserId,
            ApplicationCode = token.ApplicationCode,
            TokenHash = replacementTokenHash,
            // Finds the current token of the session from any earlier one, however many rotations ago.
            TokenFamilyId = token.TokenFamilyId ?? token.Id,
            CreatedAt = now,
            ExpiresAt = token.OrganizationId is null ? now.AddDays(_jwtSettings.RefreshTokenDays) : token.ExpiresAt,
            IpAddress = ipAddress,
            UserAgent = userAgent,
            OrganizationId = token.OrganizationId,
            // A rotation continues the same authentication; it does not re-authenticate the user.
            AuthenticatedAt = token.AuthenticatedAt ?? token.CreatedAt,
            AuthenticationMethods = token.AuthenticationMethods,
            AssuranceLevel = token.AssuranceLevel
        });

        try
        {
            // EF wraps the update and insert in one transaction. RevokedAt is a concurrency token,
            // so only the request that observes the active token can commit a replacement.
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            foreach (var entry in _db.ChangeTracker.Entries<RefreshToken>().ToList())
                entry.State = EntityState.Detached;
            return false;
        }
    }

    public Task RevokeAllForUserAsync(Guid userId, CancellationToken ct = default) => RevokeForUserAsync(userId, null, ct);

    public Task RevokeOthersForUserAsync(Guid userId, Guid keepSessionId, CancellationToken ct = default) => RevokeForUserAsync(userId, keepSessionId, ct);

    private async Task RevokeForUserAsync(Guid userId, Guid? keepSessionId, CancellationToken ct)
    {
        // Every single sign-on session that ends tells the clients signed in through it.
        var sessions = await ActiveSessionsAsync(userId, ct);
        if (await _backchannel.EnqueueAsync(userId, sessions.Select(session => session.Id).Where(id => id != keepSessionId).ToList(), null, ct) > 0)
            await _db.SaveChangesAsync(ct);

        var now = _dateTimeProvider.UtcNow;
        var ending = _db.RefreshTokens.Where(rt => rt.UserId == userId && rt.RevokedAt == null);
        if (keepSessionId is { } keep)
            ending = ending.Where(rt => rt.Id != keep && (rt.SessionId == null || rt.SessionId != keep));
        if (_db.Database.IsRelational())
        {
            await ending.ExecuteUpdateAsync(setters => setters.SetProperty(rt => rt.RevokedAt, now), ct);
            return;
        }

        var tokens = await ending.ToListAsync(ct);

        foreach (var token in tokens)
            token.RevokedAt = now;

        await _db.SaveChangesAsync(ct);
    }

    public async Task RevokeAllForUserAsync(Guid userId, string applicationCode, CancellationToken ct = default)
    {
        // Sessions last used for this application end completely; the user's other sessions only
        // lose this application's grants, so only its clients are told about those.
        var sessions = await ActiveSessionsAsync(userId, ct);
        var application = await _db.ApplicationSystems.AsNoTracking()
            .Where(application => application.Code == applicationCode)
            .Select(application => new { application.Id, IsExternal = application.OrganizationId != null })
            .FirstOrDefaultAsync(ct);
        var queued = await _backchannel.EnqueueAsync(
            userId, sessions.Where(session => session.ApplicationCode == applicationCode).Select(session => session.Id).ToList(), null, ct);
        if (application is not null)
        {
            var others = sessions.Where(session => session.ApplicationCode != applicationCode).Select(session => session.Id).ToList();
            queued += application.IsExternal
                ? await _backchannel.EnqueueForApplicationAsync(application.Id, userId, others, ct)
                : await _backchannel.EnqueueAsync(userId, others, application.Id, ct);
        }
        if (queued > 0)
            await _db.SaveChangesAsync(ct);

        var now = _dateTimeProvider.UtcNow;
        if (_db.Database.IsRelational())
        {
            await _db.RefreshTokens
                .Where(rt => rt.UserId == userId && rt.ApplicationCode == applicationCode && rt.RevokedAt == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(rt => rt.RevokedAt, now), ct);
            return;
        }

        var tokens = await _db.RefreshTokens
            .Where(rt => rt.UserId == userId && rt.ApplicationCode == applicationCode && rt.RevokedAt == null)
            .ToListAsync(ct);

        foreach (var token in tokens)
            token.RevokedAt = now;

        await _db.SaveChangesAsync(ct);
    }

    public async Task RevokeApplicationGrantsAsync(Guid applicationSystemId, CancellationToken ct = default)
    {
        if (await _backchannel.EnqueueForApplicationAsync(applicationSystemId, null, null, ct) > 0)
            await _db.SaveChangesAsync(ct);

        var clientIds = await ClientIdsAsync(applicationSystemId, ct);
        await EndGrantsAsync(
            _db.OAuthAuthorizationCodes.Where(code => code.OAuthClient.ApplicationSystemId == applicationSystemId),
            _db.RefreshTokens.Where(token => token.OAuthClientId != null && clientIds.Contains(token.OAuthClientId)), ct);
    }

    public async Task RevokeApplicationGrantsAsync(Guid applicationSystemId, Guid userId, CancellationToken ct = default)
    {
        await _backchannel.EnqueueForApplicationAsync(applicationSystemId, userId, null, ct);
        _db.SingleSignOnSessionClients.RemoveRange(await _db.SingleSignOnSessionClients
            .Where(item => item.UserId == userId && item.OAuthClient.ApplicationSystemId == applicationSystemId).ToListAsync(ct));
        await _db.SaveChangesAsync(ct);

        var clientIds = await ClientIdsAsync(applicationSystemId, ct);
        await EndGrantsAsync(
            _db.OAuthAuthorizationCodes.Where(code => code.UserId == userId && code.OAuthClient.ApplicationSystemId == applicationSystemId),
            _db.RefreshTokens.Where(token => token.UserId == userId && token.OAuthClientId != null && clientIds.Contains(token.OAuthClientId)), ct);
    }

    public Task RevokeSessionGrantsAsync(Guid userId, IReadOnlyCollection<Guid> sessionIds, Guid oauthClientId, CancellationToken ct = default) => EndGrantsAsync(
        _db.OAuthAuthorizationCodes.Where(code => code.UserId == userId && code.SessionId != null && sessionIds.Contains(code.SessionId.Value) && code.OAuthClientId == oauthClientId),
        _db.RefreshTokens.Where(token => token.UserId == userId && token.SessionId != null && sessionIds.Contains(token.SessionId.Value) &&
            _db.OAuthClients.Any(client => client.Id == oauthClientId && client.ClientId == token.OAuthClientId)), ct);

    private Task<List<string>> ClientIdsAsync(Guid applicationSystemId, CancellationToken ct) =>
        _db.OAuthClients.Where(client => client.ApplicationSystemId == applicationSystemId).Select(client => client.ClientId).ToListAsync(ct);

    /// <summary>Ends, of these, the codes that were not redeemed and the refresh tokens that are active.</summary>
    private async Task EndGrantsAsync(IQueryable<OAuthAuthorizationCode> codes, IQueryable<RefreshToken> tokens, CancellationToken ct)
    {
        var now = _dateTimeProvider.UtcNow;
        codes = codes.Where(code => !code.IsUsed && code.ExpiresAt > now);
        tokens = tokens.Where(token => token.RevokedAt == null);
        if (_db.Database.IsRelational())
        {
            // The codes first: this waits for whoever is exchanging one, and then sees the token they got.
            await codes.ExecuteUpdateAsync(setters => setters.SetProperty(code => code.IsUsed, true), ct);
            // While any is left, however many a pass revoked: one that waits for a token being rotated
            // then finds it revoked, and may already be past the place where its replacement appeared.
            do
            {
                await tokens.ExecuteUpdateAsync(setters => setters.SetProperty(token => token.RevokedAt, now), ct);
            }
            while (await tokens.AnyAsync(ct));
            return;
        }

        foreach (var code in await codes.ToListAsync(ct))
            code.IsUsed = true;
        foreach (var token in await tokens.ToListAsync(ct))
            token.RevokedAt = now;
        await _db.SaveChangesAsync(ct);
    }

    private async Task<List<(Guid Id, string ApplicationCode)>> ActiveSessionsAsync(Guid userId, CancellationToken ct)
    {
        var now = _dateTimeProvider.UtcNow;
        var rows = await _db.RefreshTokens.AsNoTracking()
            .Where(token => token.UserId == userId && token.OAuthClientId == null && token.RevokedAt == null && token.ExpiresAt > now)
            .Select(token => new { token.Id, token.ApplicationCode })
            .ToListAsync(ct);
        return rows.Select(row => (row.Id, row.ApplicationCode)).ToList();
    }
}

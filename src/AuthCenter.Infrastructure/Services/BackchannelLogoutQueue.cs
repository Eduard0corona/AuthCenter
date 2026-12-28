using System.Text.Json;
using System.Text.Json.Serialization;
using AuthCenter.Application.Interfaces;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services;

/// <summary>
/// Queues OpenID Connect back-channel logout notifications in the outbox: one per client that received
/// tokens through an ending session, or one per person whom an organization's application loses. The
/// logout token itself is minted each time a delivery is attempted, so a retry never sends an expired token.
/// </summary>
public sealed class BackchannelLogoutQueue
{
    /// <summary>The type of the notices of AuthCenter's own applications.</summary>
    internal const string MessageType = "backchannel-logout.v1";
    /// <summary>Followed by the organization, whose notices are delivered apart from everything else.</summary>
    internal const string OrganizationMessageTypePrefix = "backchannel-logout.org.v1:";
    internal const string ProtectionPurpose = "AuthCenter.Outbox.BackchannelLogout.v1";
    internal const string HttpClientName = "BackchannelLogout";
    /// <summary>For the applications of an organization, which chooses the address: never into a private network.</summary>
    internal const string OrganizationHttpClientName = "OrganizationBackchannelLogout";
    internal const int MaximumAttempts = 10;
    /// <summary>A notice of an organization is not worth more: the session that the SDK keeps lasts 8 hours.</summary>
    internal static readonly TimeSpan OrganizationNoticeLifetime = TimeSpan.FromHours(12);

    private readonly AuthCenterDbContext _db;
    private readonly IDataProtector _protector;
    private readonly IDateTimeProvider _clock;

    public BackchannelLogoutQueue(AuthCenterDbContext db, IDataProtectionProvider protection, IDateTimeProvider clock)
    {
        _db = db;
        _protector = protection.CreateProtector(ProtectionPurpose);
        _clock = clock;
    }

    /// <summary>
    /// Adds, without saving, a notification for every active client with a back-channel logout URI
    /// that received tokens through one of the sessions, optionally only the clients of one application.
    /// </summary>
    public async Task<int> EnqueueAsync(Guid userId, IReadOnlyCollection<Guid> sessionIds, Guid? applicationSystemId, CancellationToken ct)
    {
        if (sessionIds.Count == 0)
            return 0;

        var targets = await _db.SingleSignOnSessionClients.AsNoTracking()
            .Where(item => item.UserId == userId &&
                sessionIds.Contains(item.SessionId) &&
                item.OAuthClient.IsActive &&
                item.OAuthClient.BackchannelLogoutUri != null &&
                (applicationSystemId == null || item.OAuthClient.ApplicationSystemId == applicationSystemId))
            .Select(item => new { item.OAuthClient.ApplicationSystem.OrganizationId, item.OAuthClient.ClientId, item.UserId, item.SessionId })
            .ToListAsync(ct);
        foreach (var target in targets)
            Add(target.OrganizationId, new Payload(target.ClientId, target.UserId, target.SessionId));
        return targets.Count;
    }

    /// <summary>
    /// Adds, without saving, one notification per person for the clients of an organization's application,
    /// whoever signed in to them, or only this person and the sessions given. It names no session: theirs
    /// goes on, and a client that was told of it could refuse them when they come back. A session that was
    /// signed out already told them; one that only expired did not.
    /// </summary>
    public async Task<int> EnqueueForApplicationAsync(Guid applicationSystemId, Guid? userId, IReadOnlyCollection<Guid>? sessionIds, CancellationToken ct)
    {
        var participations = _db.SingleSignOnSessionClients.AsNoTracking()
            .Where(item => item.OAuthClient.ApplicationSystemId == applicationSystemId && (userId == null || item.UserId == userId));
        if (sessionIds is not null)
            participations = participations.Where(item => sessionIds.Contains(item.SessionId));
        var people = await participations
            .Where(item => item.OAuthClient.IsActive &&
                item.OAuthClient.BackchannelLogoutUri != null &&
                _db.RefreshTokens.Any(session => session.Id == item.SessionId && (session.RevokedAt == null ||
                    // Replaced is not signed out: the session went on in the other tokens of its family, until
                    // the last one was revoked. Without any, how it went on was not recorded: it is told.
                    session.ReplacedByTokenHash != null && (
                        _db.RefreshTokens.Any(token => token.TokenFamilyId == (session.TokenFamilyId ?? session.Id) && token.OAuthClientId == null && token.RevokedAt == null) ||
                        !_db.RefreshTokens.Any(token => token.TokenFamilyId == (session.TokenFamilyId ?? session.Id) && token.OAuthClientId == null && token.Id != session.Id)))))
            .Select(item => new { item.OAuthClient.ApplicationSystem.OrganizationId, item.OAuthClient.ClientId, item.UserId })
            .Distinct()
            .ToListAsync(ct);
        foreach (var person in people)
            Add(person.OrganizationId, new Payload(person.ClientId, person.UserId));
        return people.Count;
    }

    private void Add(Guid? organizationId, Payload payload)
    {
        var now = _clock.UtcNow;
        _db.OutboxMessages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            Type = organizationId is { } organization ? $"{OrganizationMessageTypePrefix}{organization:N}" : MessageType,
            ProtectedPayload = _protector.Protect(JsonSerializer.Serialize(payload)),
            CreatedAt = now,
            NextAttemptAt = now
        });
    }

    internal Payload Read(OutboxMessage message) =>
        JsonSerializer.Deserialize<Payload>(_protector.Unprotect(message.ProtectedPayload))
        ?? throw new InvalidOperationException("Back-channel logout payload is empty.");

    /// <param name="SessionId">Left empty when every session of the person in the client ends.</param>
    internal sealed record Payload(string ClientId, Guid UserId, Guid SessionId = default)
    {
        /// <summary>The session that the logout token names, if any.</summary>
        [JsonIgnore]
        public Guid? EndedSessionId => SessionId == Guid.Empty ? null : SessionId;
    }
}

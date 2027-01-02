using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Domain.Common;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Organizations;
using AuthCenter.Infrastructure.Settings;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services;

/// <summary>
/// Joining has three steps: an offer for whoever proved a first factor, its acceptance, and the
/// access itself, granted only when the session is issued. Until then nothing but short-lived
/// state exists, so a sign-in left halfway leaves no access behind.
/// </summary>
public sealed class ApplicationJoinService : IApplicationJoinService
{
    internal const string OfferPurpose = "application_join";
    private const string AcceptedPurpose = "application_join_accepted";
    private readonly IDbContextFactory<AuthCenterDbContext> _dbFactory;
    private readonly ITransientStateStore _state;
    private readonly IUserAccessService _access;
    private readonly IDateTimeProvider _clock;
    private readonly MfaSettings _mfa;
    private readonly OrganizationSettings _organizations;
    private readonly ExternalApplicationEntry _entry;
    private readonly SignInChannel _channel;

    public ApplicationJoinService(
        IDbContextFactory<AuthCenterDbContext> dbFactory,
        ITransientStateStore state,
        IUserAccessService access,
        IDateTimeProvider clock,
        IOptions<MfaSettings> mfa,
        IOptions<OrganizationSettings> organizations,
        ExternalApplicationEntry entry,
        SignInChannel channel)
    {
        _dbFactory = dbFactory;
        _state = state;
        _access = access;
        _clock = clock;
        _mfa = mfa.Value;
        _organizations = organizations.Value;
        _entry = entry;
        _channel = channel;
    }

    public async Task<JoinCheck> CheckAsync(ApplicationUser user, ApplicationSystem application, AuthenticationContext authentication, CancellationToken ct = default)
    {
        if (application.OrganizationId is not null)
        {
            // Before anything else, so that the API answers the same to those with access and without it.
            if (!_channel.IsHostedLogin)
                return new JoinCheck(false, null);
            var signIn = await _entry.CheckSignInAsync(user.Id, application.Id, ct, authentication.OrganizationId);
            return new JoinCheck(signIn.IsAllowed, null, signIn.NeedsConfirmedEmail);
        }
        if (await _access.HasActiveAccessAsync(user.Id, application.Id, ct))
            return new JoinCheck(true, null);
        if (application.Code != DomainConstants.SystemCodes.Organizations)
            return new JoinCheck(false, null);

        // An acceptance does not outweigh having lost the right to join since then.
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            if (!await CanJoinAsync(db, user.Id, application.Id, ct))
                return new JoinCheck(false, null);
        }

        // Only read: the rest of this sign-in needs it until the session is issued.
        if (await _state.GetAsync(AcceptedPurpose, AcceptedKey(user.Id, application.Id), ct) is not null)
            return new JoinCheck(true, null);

        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        await _state.SetAsync(OfferPurpose, token, JsonSerializer.Serialize(new PendingOffer(user.Id, application.Id, application.Code, authentication, CredentialMark.Of(user))), Expiry(), ct);
        return new JoinCheck(false, token);
    }

    public async Task<JoinSummary?> DescribeAsync(string joinToken, CancellationToken ct = default)
    {
        if (!LooksLikeToken(joinToken) || Parse(await _state.GetAsync(OfferPurpose, joinToken, ct)) is not { } offer)
            return null;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var application = await db.ApplicationSystems.Where(item => item.Id == offer.ApplicationSystemId).Select(item => item.Name).FirstOrDefaultAsync(ct);
        var email = await db.Users.Where(item => item.Id == offer.UserId).Select(item => item.Email).FirstOrDefaultAsync(ct);
        return application is null || email is null ? null : new JoinSummary(application, email);
    }

    public async Task<JoinOffer?> AcceptAsync(string joinToken, CancellationToken ct = default)
    {
        if (!LooksLikeToken(joinToken) || Parse(await _state.TakeAsync(OfferPurpose, joinToken, ct)) is not { } offer)
            return null;
        await _state.SetAsync(AcceptedPurpose, AcceptedKey(offer.UserId, offer.ApplicationSystemId), "accepted", Expiry(), ct);
        return new JoinOffer(offer.UserId, offer.ApplicationCode, offer.Authentication, offer.CredentialMark);
    }

    public async Task AcceptInvitedAsync(Guid userId, ApplicationSystem application, CancellationToken ct = default)
    {
        if (application.Code == DomainConstants.SystemCodes.Organizations)
            await _state.SetAsync(AcceptedPurpose, AcceptedKey(userId, application.Id), "accepted", Expiry(), ct);
    }

    public async Task CompleteAsync(Guid userId, Guid applicationSystemId, CancellationToken ct = default)
    {
        if (await _state.TakeAsync(AcceptedPurpose, AcceptedKey(userId, applicationSystemId), ct) is null)
            return;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        if (!await CanJoinAsync(db, userId, applicationSystemId, ct))
            return;

        // The access and its audit entry are one unit of work: neither exists without the other.
        var access = new UserApplicationAccess
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            ApplicationSystemId = applicationSystemId,
            IsActive = true,
            CreatedAt = _clock.UtcNow
        };
        db.UserApplicationAccesses.Add(access);
        db.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            Action = "APPLICATION_JOINED",
            UserId = userId,
            ApplicationCode = DomainConstants.SystemCodes.Organizations,
            EntityName = nameof(UserApplicationAccess),
            EntityId = access.Id.ToString(),
            TraceId = Activity.Current?.TraceId.ToHexString(),
            CreatedAt = _clock.UtcNow
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Someone else recorded this person's access first (granted, or withdrawn). That record
            // stands, and the caller reads what it says.
            db.ChangeTracker.Clear();
            if (!await HasAccessRecordAsync(db, userId, applicationSystemId, ct))
                throw;
        }
    }

    /// <summary>
    /// The panel only, while it is open; a person in good standing whom nobody gave or withdrew
    /// access before; and already in an organization, invited to the team of one, or with self-service
    /// on and an email of the domains that registering in the panel accepts.
    /// </summary>
    private async Task<bool> CanJoinAsync(AuthCenterDbContext db, Guid userId, Guid applicationSystemId, CancellationToken ct)
    {
        var panel = await db.ApplicationSystems
            .Where(item => item.Id == applicationSystemId
                && item.Code == DomainConstants.SystemCodes.Organizations
                && item.IsActive
                && item.RegistrationSettings != null
                && item.RegistrationSettings.RegistrationMode == ApplicationRegistrationMode.Open)
            .Select(item => new { item.RegistrationSettings!.AllowedEmailDomains })
            .FirstOrDefaultAsync(ct);
        if (panel is null)
            return false;
        var email = await db.Users
            .Where(item => item.Id == userId && item.IsActive && item.DeletedAt == null && item.EmailConfirmed)
            .Select(item => item.Email)
            .FirstOrDefaultAsync(ct);
        if (email is null || await HasAccessRecordAsync(db, userId, applicationSystemId, ct))
            return false;
        return (_organizations.Enabled && EmailDomains.IsAllowed(email, panel.AllowedEmailDomains))
            || await db.OrganizationMembers.AnyAsync(item => item.UserId == userId && item.Organization.Status != OrganizationStatus.Closed, ct)
            || await OrganizationInvitations.PendingFor(db, userId, _clock.UtcNow)
                .AnyAsync(item => item.ApplicationSystemId == null && item.Organization.Status == OrganizationStatus.Active, ct);
    }

    // Any record counts: a revoked or pending one is a decision that joining must not undo.
    private static Task<bool> HasAccessRecordAsync(AuthCenterDbContext db, Guid userId, Guid applicationSystemId, CancellationToken ct) =>
        db.UserApplicationAccesses.AnyAsync(item => item.UserId == userId && item.ApplicationSystemId == applicationSystemId, ct);

    private DateTime Expiry() => _clock.UtcNow.AddSeconds(_mfa.MfaTokenExpirySeconds * 2);

    private static string AcceptedKey(Guid userId, Guid applicationSystemId) => $"{userId:N}|{applicationSystemId:N}";

    private static bool LooksLikeToken(string? token) => !string.IsNullOrWhiteSpace(token) && token.Length <= 100;

    private static PendingOffer? Parse(string? json) => json is null ? null : JsonSerializer.Deserialize<PendingOffer>(json);

    private sealed record PendingOffer(Guid UserId, Guid ApplicationSystemId, string ApplicationCode, AuthenticationContext Authentication, string? CredentialMark = null);
}

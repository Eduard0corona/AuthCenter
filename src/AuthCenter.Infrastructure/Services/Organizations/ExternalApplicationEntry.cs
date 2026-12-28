using System.Text.Json;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Domain.Common;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Settings;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <param name="HasAccess">False for whoever may sign in only to be asked, at consent, whether they enter.</param>
/// <param name="NeedsConfirmedEmail">Not allowed, but only until they confirm their address.</param>
public sealed record SignInCheck(bool IsAllowed, bool HasAccess, bool NeedsConfirmedEmail);

/// <summary>Who may enter an organization's application by accepting to, the only place that lets them in, and the way out.</summary>
public sealed class ExternalApplicationEntry(
    AuthCenterDbContext db, IUserAccessService userAccess, IRefreshTokenService refreshTokens, IDateTimeProvider clock, IOptions<OrganizationSettings> settings)
{
    public const string LimitReachedCode = "APPLICATION_TEST_LIMIT_REACHED";
    public const string EmailNotConfirmedCode = "EMAIL_NOT_CONFIRMED";
    public const string AccessDeniedCode = "ACCESS_DENIED";

    /// <summary>
    /// Whether somebody who proved who they are may have a session towards the application, which
    /// gives no access by itself. An internal one asks for the access. An organization's also lets in
    /// whoever could enter it, or could if there were room, and asks everybody for a confirmed address.
    /// </summary>
    public async Task<SignInCheck> CheckSignInAsync(Guid userId, Guid applicationSystemId, CancellationToken ct)
    {
        if (await userAccess.HasActiveAccessAsync(userId, applicationSystemId, ct))
        {
            var isUnconfirmed = await db.ApplicationSystems.AnyAsync(application => application.Id == applicationSystemId && application.OrganizationId != null, ct)
                && !await db.Users.AnyAsync(user => user.Id == userId && user.EmailConfirmed, ct);
            return new SignInCheck(!isUnconfirmed, true, isUnconfirmed);
        }
        var eligibility = await CheckAsync(userId, applicationSystemId, ct);
        return new SignInCheck(eligibility is EntryEligibility.Open or EntryEligibility.Full, false, eligibility == EntryEligibility.EmailNotConfirmed);
    }

    /// <summary>Whether somebody without access could enter by accepting. NotOpen for internal applications.</summary>
    public async Task<EntryEligibility> CheckAsync(Guid userId, Guid applicationSystemId, CancellationToken ct)
    {
        var application = await db.ApplicationSystems.AsNoTracking().Include(item => item.RegistrationSettings)
            .SingleOrDefaultAsync(item => item.Id == applicationSystemId, ct);
        if (application is not { OrganizationId: not null, IsActive: true, RegistrationSettings: { RegistrationMode: ApplicationRegistrationMode.Open } registration })
            return EntryEligibility.NotOpen;

        // Any record of access counts: a withdrawn one is a decision that accepting must not undo.
        var person = await db.Users
            .Where(user => user.Id == userId && user.IsActive && user.DeletedAt == null && !user.ApplicationAccesses.Any(access => access.ApplicationSystemId == applicationSystemId))
            .Select(user => new { user.Email, user.EmailConfirmed })
            .SingleOrDefaultAsync(ct);
        if (person?.Email is null || !EmailDomains.IsAllowed(person.Email, registration.AllowedEmailDomains))
            return EntryEligibility.NotOpen;
        if (!person.EmailConfirmed)
            return EntryEligibility.EmailNotConfirmed;

        return ExternalApplications.IsInTesting(application) &&
            await ExternalApplications.People(db).CountAsync(access => access.ApplicationSystemId == applicationSystemId, ct) >= settings.Value.MaxPeopleInTesting
                ? EntryEligibility.Full
                : EntryEligibility.Open;
    }

    /// <summary>The reason to give somebody who could enter, but not now; null if there is none to give.</summary>
    public static string? BlockedCode(EntryEligibility? eligibility) => eligibility switch
    {
        EntryEligibility.Full => LimitReachedCode,
        EntryEligibility.EmailNotConfirmed => EmailNotConfirmedCode,
        _ => null
    };

    /// <summary>
    /// Grants the access and its default role, and records the consent, or tells why not. Does
    /// nothing to somebody who already has access. Only for a person who has just accepted to give
    /// the application these scopes.
    /// </summary>
    public Task<OperationResult> EnterAsync(Guid userId, OAuthClient client, IReadOnlyCollection<string> scopes, CancellationToken ct) =>
        db.RunRetriableAsync(async () =>
        {
            var applicationId = client.ApplicationSystemId;
            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            // One at a time from the count to the commit, or two people would take the last place.
            await OrganizationLock.AcquireForPeopleOfApplicationAsync(db, applicationId, ct);
            if (await userAccess.HasActiveAccessAsync(userId, applicationId, ct))
                return OperationResult.Success();
            switch (await CheckAsync(userId, applicationId, ct))
            {
                case EntryEligibility.Open:
                    break;
                case EntryEligibility.Full:
                    return OperationResult.Failure(LimitReachedCode, "The application is in testing and has as many people as it may.");
                case EntryEligibility.EmailNotConfirmed:
                    return OperationResult.Failure(EmailNotConfirmedCode, "Confirm your email address to enter this application.");
                default:
                    return OperationResult.Failure(AccessDeniedCode, "You do not have access to this application.");
            }

            var now = clock.UtcNow;
            var entered = new UserApplicationAccess { Id = Guid.NewGuid(), UserId = userId, ApplicationSystemId = applicationId, IsActive = true, CreatedAt = now };
            db.UserApplicationAccesses.Add(entered);
            if (await DefaultRoleAsync(userId, applicationId, ct) is { } roleId)
                db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = userId, RoleId = roleId });
            await ConsentAsync(userId, client.Id, scopes, now, ct);
            db.AddAudit("APPLICATION_JOINED", client.ApplicationSystem.OrganizationId!.Value, userId, nameof(UserApplicationAccess), entered.Id,
                new { applicationSystemId = applicationId, scopes }, now, client.ApplicationSystem.Code);
            await db.SaveChangesAsync(ct);
            if (transaction is not null)
                await transaction.CommitAsync(ct);
            return OperationResult.Success();
        });

    /// <summary>
    /// Takes away everything of the person in the application, and what the application holds of them:
    /// access, roles, consent, tokens and codes. Their session and their other applications go on.
    /// Somebody the organization withdrew keeps that record, so that they cannot enter again by themselves.
    /// </summary>
    public Task LeaveAsync(Guid userId, OAuthClient client, CancellationToken ct) =>
        db.RunRetriableAsync(async () =>
        {
            var applicationId = client.ApplicationSystemId;
            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            await OrganizationLock.AcquireForPeopleOfApplicationAsync(db, applicationId, ct);
            var access = await db.UserApplicationAccesses.SingleOrDefaultAsync(item => item.UserId == userId && item.ApplicationSystemId == applicationId && item.IsActive, ct);
            var consent = await db.OAuthConsentGrants.SingleOrDefaultAsync(item => item.UserId == userId && item.OAuthClientId == client.Id, ct);
            // They had just left, in another tab or with a second click.
            if (access is null && consent is null)
                return false;

            var organizationId = client.ApplicationSystem.OrganizationId!.Value;
            if (access is not null)
            {
                db.UserApplicationAccesses.Remove(access);
                db.AddAudit("APPLICATION_LEFT", organizationId, userId, nameof(UserApplicationAccess), access.Id,
                    new { applicationSystemId = applicationId }, clock.UtcNow, client.ApplicationSystem.Code);
            }
            else
            {
                db.AddAudit("OAUTH_CONSENT_REVOKED", organizationId, userId, nameof(OAuthConsentGrant), consent!.Id,
                    new { applicationSystemId = applicationId }, clock.UtcNow, client.ApplicationSystem.Code);
            }
            if (consent is not null)
                db.OAuthConsentGrants.Remove(consent);
            db.UserRoles.RemoveRange(await db.UserRoles
                .Where(held => held.UserId == userId && db.Roles.Any(role => role.Id == held.RoleId && role.ApplicationSystemId == applicationId)).ToListAsync(ct));
            await db.SaveChangesAsync(ct);
            // Once the access is gone, so that the client gets no new grant behind the ones that end.
            await refreshTokens.RevokeApplicationGrantsAsync(applicationId, userId, ct);
            if (transaction is not null)
                await transaction.CommitAsync(ct);
            return true;
        });

    /// <summary>The role that the application gives to whoever enters, unless they hold it or it cannot be given.</summary>
    private Task<Guid?> DefaultRoleAsync(Guid userId, Guid applicationId, CancellationToken ct) => db.Roles
        .Where(role => role.ApplicationSystemId == applicationId && role.IsActive && !role.IsSystemRole
            && db.ApplicationRegistrationSettings.Any(registration => registration.ApplicationSystemId == applicationId && registration.DefaultRoleId == role.Id)
            && !db.UserRoles.Any(held => held.UserId == userId && held.RoleId == role.Id))
        .Select(role => (Guid?)role.Id)
        .SingleOrDefaultAsync(ct);

    /// <summary>Exactly what they accept now: a consent from an access they lost does not come back with the new one.</summary>
    private async Task ConsentAsync(Guid userId, Guid clientId, IReadOnlyCollection<string> scopes, DateTime now, CancellationToken ct)
    {
        var consent = await db.OAuthConsentGrants.SingleOrDefaultAsync(item => item.UserId == userId && item.OAuthClientId == clientId, ct);
        if (consent is null)
            db.OAuthConsentGrants.Add(consent = new OAuthConsentGrant { Id = Guid.NewGuid(), UserId = userId, OAuthClientId = clientId });
        consent.ScopesJson = JsonSerializer.Serialize(scopes.Order(StringComparer.Ordinal));
        (consent.GrantedAt, consent.UpdatedAt) = (now, now);
    }
}

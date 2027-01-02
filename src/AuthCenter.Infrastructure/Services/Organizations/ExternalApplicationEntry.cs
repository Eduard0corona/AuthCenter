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

/// <summary>
/// Who may enter an organization's application by accepting to, because it is open, because they are invited
/// or because its own provider vouches for them, the only place that lets them in, and the ways out: leaving and being withdrawn.
/// </summary>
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
    /// <param name="provedByOrganizationId">The organization whose identity provider proved it, if one did.</param>
    public async Task<SignInCheck> CheckSignInAsync(Guid userId, Guid applicationSystemId, CancellationToken ct, Guid? provedByOrganizationId = null)
    {
        if (await userAccess.HasActiveAccessAsync(userId, applicationSystemId, ct))
        {
            var isUnconfirmed = await db.ApplicationSystems.AnyAsync(application => application.Id == applicationSystemId && application.OrganizationId != null, ct)
                && !await db.Users.AnyAsync(user => user.Id == userId && user.EmailConfirmed, ct);
            return new SignInCheck(!isUnconfirmed, true, isUnconfirmed);
        }
        var eligibility = await CheckAsync(userId, applicationSystemId, ct, provedByOrganizationId);
        return new SignInCheck(eligibility is EntryEligibility.Open or EntryEligibility.Full, false, eligibility == EntryEligibility.EmailNotConfirmed);
    }

    /// <summary>Whether somebody without access could enter by accepting. NotOpen for internal applications.</summary>
    /// <param name="provedByOrganizationId">As in <see cref="CheckSignInAsync"/>.</param>
    public async Task<EntryEligibility> CheckAsync(Guid userId, Guid applicationSystemId, CancellationToken ct, Guid? provedByOrganizationId = null) =>
        await CheckAsync(userId, applicationSystemId, await InvitationsTo(applicationSystemId, userId, clock.UtcNow).AnyAsync(ct), provedByOrganizationId, ct);

    /// <summary>
    /// Whether the application of an organization may admit somebody who has no account and whom its provider
    /// vouches for: it is open, it lets the people of the organization in without invitation, or they have one.
    /// </summary>
    internal async Task<bool> AdmitsNewcomerAsync(string? normalizedEmail, ApplicationSystem application, CancellationToken ct)
    {
        var registration = await db.ApplicationRegistrationSettings.AsNoTracking()
            .Where(item => item.ApplicationSystemId == application.Id).Select(item => new { item.RegistrationMode, item.AdmitsOrganizationPeople, item.AllowedEmailDomains }).SingleOrDefaultAsync(ct);
        return registration is not null && normalizedEmail is not null && EmailDomains.IsAllowed(normalizedEmail, registration.AllowedEmailDomains) &&
            (registration.RegistrationMode == ApplicationRegistrationMode.Open || registration.AdmitsOrganizationPeople || await OrganizationInvitations.Pending(db, clock.UtcNow)
                .AnyAsync(invitation => invitation.ApplicationSystemId == application.Id && invitation.NormalizedEmail == normalizedEmail, ct));
    }

    /// <summary>Those to the application that this person may accept now. Only whoever proved the address is told that it is invited.</summary>
    private IQueryable<OrganizationInvitation> InvitationsTo(Guid applicationSystemId, Guid userId, DateTime now) =>
        OrganizationInvitations.PendingFor(db, userId, now).Where(invitation => invitation.ApplicationSystemId == applicationSystemId);

    private async Task<EntryEligibility> CheckAsync(Guid userId, Guid applicationSystemId, bool isInvited, Guid? provedByOrganizationId, CancellationToken ct)
    {
        var application = await db.ApplicationSystems.AsNoTracking().Include(item => item.RegistrationSettings)
            .SingleOrDefaultAsync(item => item.Id == applicationSystemId, ct);
        if (application is not { OrganizationId: not null, IsActive: true, RegistrationSettings: { } registration })
            return EntryEligibility.NotOpen;
        if (!isInvited && registration.RegistrationMode != ApplicationRegistrationMode.Open &&
            !(registration.AdmitsOrganizationPeople && await IsOfOrganizationAsync(application, provedByOrganizationId, ct)))
            return EntryEligibility.NotOpen;

        // Any record of access counts: a withdrawn one is a decision that accepting must not undo, unless
        // the organization, whose decision it was, invites them again.
        var person = await db.Users
            .Where(user => user.Id == userId && user.IsActive && user.DeletedAt == null &&
                !user.ApplicationAccesses.Any(access => access.ApplicationSystemId == applicationSystemId && (access.IsActive || !isInvited)))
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

    /// <summary>
    /// Whether the organization of the application proved who they are, and still has its provider on: the
    /// sessions that it opened outlive turning it off, and would go on bringing people in.
    /// </summary>
    private async Task<bool> IsOfOrganizationAsync(ApplicationSystem application, Guid? provedByOrganizationId, CancellationToken ct) =>
        provedByOrganizationId is { } opener && opener == application.OrganizationId &&
        await OrganizationSignOnRules.LiveAsync(db, settings.Value, opener, ct) is not null;

    /// <summary>The reason to give somebody who could enter, but not now; null if there is none to give.</summary>
    public static string? BlockedCode(EntryEligibility? eligibility) => eligibility switch
    {
        EntryEligibility.Full => LimitReachedCode,
        EntryEligibility.EmailNotConfirmed => EmailNotConfirmedCode,
        _ => null
    };

    /// <summary>
    /// Grants the access and its role, and records the consent, or tells why not. Does nothing to
    /// somebody who already has access. Only for a person who has just accepted to give the application
    /// these scopes. If they are invited, entering accepts the invitation too.
    /// </summary>
    /// <param name="provedByOrganizationId">As in <see cref="CheckSignInAsync"/>.</param>
    public Task<OperationResult> EnterAsync(Guid userId, OAuthClient client, IReadOnlyCollection<string> scopes, CancellationToken ct, Guid? provedByOrganizationId = null) =>
        EnterAsync(userId, client, scopes, invitationId: null, provedByOrganizationId, ct);

    /// <summary>
    /// The same for a person who has just accepted this invitation, and with it to give the application all
    /// that it may ask for. Somebody who is already in only gets its role.
    /// </summary>
    internal Task<OperationResult> AcceptAsync(Guid userId, OAuthClient client, Guid invitationId, CancellationToken ct) =>
        EnterAsync(userId, client, ExternalApplications.Scopes(client.ClientType), invitationId, provedByOrganizationId: null, ct);

    private Task<OperationResult> EnterAsync(Guid userId, OAuthClient client, IReadOnlyCollection<string> scopes, Guid? invitationId, Guid? provedByOrganizationId, CancellationToken ct) =>
        db.RunRetriableAsync(async () =>
        {
            var applicationId = client.ApplicationSystemId;
            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            // One at a time from the count to the commit, or two people would take the last place.
            await OrganizationLock.AcquireForPeopleOfApplicationAsync(db, applicationId, ct);
            var wasIn = await userAccess.HasActiveAccessAsync(userId, applicationId, ct);
            if (wasIn && invitationId is null)
                return OperationResult.Success();

            var now = clock.UtcNow;
            OrganizationInvitation? invitation;
            do
            {
                invitation = await InvitationsTo(applicationId, userId, now).AsNoTracking()
                    .Where(item => invitationId == null || item.Id == invitationId)
                    .OrderByDescending(item => item.CreatedAt).FirstOrDefaultAsync(ct);
                if (invitationId is not null && invitation is null)
                {
                    // Accepted a moment ago with another click, or no longer theirs to accept.
                    return wasIn && await db.OrganizationInvitations.AnyAsync(item => item.Id == invitationId && item.AcceptedByUserId == userId, ct)
                        ? OperationResult.Success()
                        : InvitationAcceptance.NotAvailable();
                }
                // With this same one: another that arrives meanwhile would let them in and stay pending.
                if (!wasIn && Refusal(await CheckAsync(userId, applicationId, isInvited: invitation is not null, provedByOrganizationId, ct)) is { } refusal)
                    return refusal;
            }
            // It was canceled or sent again since it was read: without it, they may not be allowed in.
            while (invitation is not null && !await OrganizationInvitations.TryAcceptAsync(db, invitation.Id, userId, now, ct));

            var access = await db.UserApplicationAccesses.SingleOrDefaultAsync(item => item.UserId == userId && item.ApplicationSystemId == applicationId, ct);
            var held = await db.UserRoles
                .Where(item => item.UserId == userId && db.Roles.Any(role => role.Id == item.RoleId && role.ApplicationSystemId == applicationId))
                .ToListAsync(ct);
            var role = await RoleToGiveAsync(applicationId, invitation?.RoleId, orDefault: !wasIn, ct);
            var roleId = role?.Id;
            if (access is null)
            {
                access = new UserApplicationAccess { Id = Guid.NewGuid(), UserId = userId, ApplicationSystemId = applicationId, IsActive = true, CreatedAt = now };
                db.UserApplicationAccesses.Add(access);
            }
            else if (!wasIn)
            {
                // A withdrawn person begins again, with nothing of what they had.
                (access.IsActive, access.CreatedAt, access.RevokedAt, access.LastEntryAt, access.FormerOrganizationDomain) = (true, now, null, null, null);
                db.UserRoles.RemoveRange(held.Where(item => item.RoleId != roleId));
            }
            var isNewRole = roleId is not null && !held.Exists(item => item.RoleId == roleId);
            if (isNewRole)
                db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = userId, RoleId = roleId!.Value });
            await ConsentAsync(userId, client.Id, scopes, now, ct);
            if (invitation is not null)
                await OrganizationInvitations.EndAcceptedBeforeAsync(db, invitation, userId, now, ct);
            db.AddAudit("APPLICATION_JOINED", client.ApplicationSystem.OrganizationId!.Value, userId, nameof(UserApplicationAccess), access.Id,
                new { applicationSystemId = applicationId, scopes, invitationId = invitation?.Id, roleId, role = role?.DisplayName, wasIn }, now, client.ApplicationSystem.Code);
            await db.SaveChangesAsync(ct);
            // The tokens that the application holds do not have the role.
            if (wasIn && isNewRole)
                await refreshTokens.RevokeApplicationGrantsAsync(applicationId, userId, ct);
            if (transaction is not null)
                await transaction.CommitAsync(ct);
            return OperationResult.Success();
        });

    private static OperationResult? Refusal(EntryEligibility eligibility) => eligibility switch
    {
        EntryEligibility.Open => null,
        EntryEligibility.Full => OperationResult.Failure(LimitReachedCode, "The application is in testing and has as many people as it may."),
        EntryEligibility.EmailNotConfirmed => OperationResult.Failure(EmailNotConfirmedCode, "Confirm your email address to enter this application."),
        _ => OperationResult.Failure(AccessDeniedCode, "You do not have access to this application.")
    };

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
            // Not that of an account that was deleted meanwhile, which is told already.
            var access = await ExternalApplications.People(db).SingleOrDefaultAsync(item => item.UserId == userId && item.ApplicationSystemId == applicationId, ct);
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
            await EndWithoutAccessAsync(userId, client, ct);
            if (transaction is not null)
                await transaction.CommitAsync(ct);
            return true;
        });

    /// <summary>
    /// The organization takes the person out: as leaving, but the record of their access stays, inactive, so
    /// that they do not enter again by themselves, and their pending invitations to the application end.
    /// Only for whoever is in it, inside a transaction that holds the lock of its people.
    /// </summary>
    internal async Task WithdrawAsync(OAuthClient client, Guid userId, CancellationToken ct)
    {
        var (applicationId, now) = (client.ApplicationSystemId, clock.UtcNow);
        var access = await db.UserApplicationAccesses.SingleAsync(item => item.UserId == userId && item.ApplicationSystemId == applicationId && item.IsActive, ct);
        (access.IsActive, access.RevokedAt) = (false, now);
        await OrganizationInvitations.EndPendingAsync(db, OrganizationInvitations.Pending(db, now).Where(invitation => invitation.ApplicationSystemId == applicationId), userId, now, ct);
        await EndWithoutAccessAsync(userId, client, ct);
    }

    /// <summary>Ends what is left of somebody whose access has just been taken away, and saves both.</summary>
    private async Task EndWithoutAccessAsync(Guid userId, OAuthClient client, CancellationToken ct)
    {
        var applicationId = client.ApplicationSystemId;
        db.OAuthConsentGrants.RemoveRange(await db.OAuthConsentGrants.Where(item => item.UserId == userId && item.OAuthClientId == client.Id).ToListAsync(ct));
        db.UserRoles.RemoveRange(await db.UserRoles
            .Where(held => held.UserId == userId && db.Roles.Any(role => role.Id == held.RoleId && role.ApplicationSystemId == applicationId)).ToListAsync(ct));
        await db.SaveChangesAsync(ct);
        // Once the access is gone, so that the client gets no new grant behind the ones that end.
        await refreshTokens.RevokeApplicationGrantsAsync(applicationId, userId, ct);
    }

    /// <summary>The role of the invitation or, for whoever enters without one, that of the application; none that cannot be given.</summary>
    private async Task<ApplicationRole?> RoleToGiveAsync(Guid applicationId, Guid? invitedRoleId, bool orDefault, CancellationToken ct)
    {
        var defaultRoleId = orDefault
            ? await db.ApplicationRegistrationSettings
                .Where(registration => registration.ApplicationSystemId == applicationId)
                .Select(registration => registration.DefaultRoleId).SingleOrDefaultAsync(ct)
            : null;
        var given = await db.Roles.AsNoTracking()
            .Where(role => (role.Id == invitedRoleId || role.Id == defaultRoleId) && role.ApplicationSystemId == applicationId && role.IsActive && !role.IsSystemRole)
            .ToListAsync(ct);
        return given.Find(role => role.Id == invitedRoleId) ?? given.Find(role => role.Id == defaultRoleId);
    }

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

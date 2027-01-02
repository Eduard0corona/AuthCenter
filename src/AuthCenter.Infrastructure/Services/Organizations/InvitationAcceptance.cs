using System.Security.Cryptography;
using System.Text;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Responses.Auth;
using AuthCenter.Domain.Common;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>What there is behind the invited address, for whoever has the link.</summary>
internal enum InvitedAccountState
{
    None,

    /// <summary>Nobody proved that the address is theirs. Registering gives the account to whoever has the link.</summary>
    Unconfirmed,

    /// <summary>Nor this one, but somebody gave it something: only recovering its password opens it.</summary>
    NeedsRecovery,

    /// <summary>The same, but it has no password to recover: only AuthCenter's administrator can give it one.</summary>
    NeedsAdministrator,
    Ready
}

/// <summary>
/// What the link of an invitation offers, and accepting it. The token proves who may ask: whoever holds
/// it received the email. To anybody else there is one answer, whatever became of the invitation.
/// </summary>
public sealed class InvitationAcceptance(
    AuthCenterDbContext db,
    ExternalApplicationEntry entry,
    IUserAccessService userAccess,
    IDateTimeProvider clock,
    OpenSession session,
    IOptions<OrganizationSettings> options)
{
    private const string NotAvailableCode = "INVITATION_NOT_AVAILABLE";
    private const string NotAvailableMessage = "This invitation is not available.";

    internal static OperationResult NotAvailable() => OperationResult.Failure(NotAvailableCode, NotAvailableMessage);
    private static OperationResult<T> NotAvailable<T>() => OperationResult<T>.Failure(NotAvailableCode, NotAvailableMessage);

    /// <param name="Application">The one to sign in to: that of the invitation, or the panel.</param>
    /// <param name="Account">The one with the invited address, if there is any.</param>
    internal sealed record Offer(OrganizationInvitation Invitation, ApplicationSystem Application, ApplicationUser? Account, InvitedAccountState State)
    {
        public bool IsToTeam => Invitation.ApplicationSystemId is null;
    }

    /// <summary>What the link offers, without changing anything. Failure: INVITATION_NOT_AVAILABLE or INVITATION_EXPIRED.</summary>
    public async Task<OperationResult<InvitationOfferDto>> DescribeAsync(string token, Guid? signedInUserId, CancellationToken ct)
    {
        if (await FindAsync(token, ct) is not { } invitation)
            return NotAvailable<InvitationOfferDto>();
        if (!ServesFor(invitation))
            signedInUserId = null;
        if (invitation.AcceptedAt is not null)
        {
            if (signedInUserId is not { } userId || !await IsAcceptedByAsync(invitation, userId, ct))
                return NotAvailable<InvitationOfferDto>();
            var person = await db.Users.AsNoTracking().SingleAsync(user => user.Id == userId, ct);
            var accepted = new Offer(invitation, (await ApplicationOfAsync(invitation, ct))!, person, InvitedAccountState.Ready);
            return OperationResult<InvitationOfferDto>.Success(await ToDtoAsync(accepted, signedInUserId, ct));
        }
        var offered = await OfferAsync(invitation, ct);
        return offered.IsSuccess
            ? OperationResult<InvitationOfferDto>.Success(await ToDtoAsync(offered.Data!, signedInUserId, ct))
            : OperationResult<InvitationOfferDto>.Failure(offered.ErrorCode, offered.Message);
    }

    /// <summary>
    /// Gives the person what the invitation offers. Accepting again what they accepted is the same success.
    /// To the team it only gives the membership: whoever cannot open the panel, nor join it, cannot accept.
    /// </summary>
    public async Task<OperationResult<AcceptedInvitationDto>> AcceptAsync(string token, Guid userId, CancellationToken ct)
    {
        if (await FindAsync(token, ct) is not { } invitation)
            return NotAvailable<AcceptedInvitationDto>();
        if (!ServesFor(invitation))
            return SignInFirst();
        if (!await IsAcceptedByAsync(invitation, userId, ct))
        {
            var offered = await OfferAsync(invitation, ct);
            if (!offered.IsSuccess)
                return OperationResult<AcceptedInvitationDto>.Failure(offered.ErrorCode, offered.Message);
            if (offered.Data!.Account is not { } account || account.Id != userId)
                return OperationResult<AcceptedInvitationDto>.Failure("INVITATION_FOR_ANOTHER_ACCOUNT", "This invitation is for another email address.");
            if (!account.EmailConfirmed)
            {
                // With the session of an organization, whoever runs its provider would be the one to say that the account is theirs.
                if (session.OrganizationId is not null)
                    return SignInFirst();
                await ConfirmAddressAsync(userId, invitation, ct);
            }
            // Once the address is confirmed, without which the provider does not open the account.
            if (invitation.ApplicationSystemId is not null && session.OrganizationId is null &&
                await OrganizationSignOnRules.IsRequiredAsync(db, options.Value, invitation.OrganizationId, userId, ct))
                return OperationResult<AcceptedInvitationDto>.Failure(OrganizationSignOnRules.ProviderRequiredCode, OrganizationSignOnRules.ProviderRequiredMessage);

            var accepted = invitation.ApplicationSystemId is { } invitedTo
                ? await entry.AcceptAsync(userId, await ClientAsync(invitedTo, ct), invitation.Id, ct)
                : await JoinTeamAsync(userId, invitation, ct);
            if (!accepted.IsSuccess)
            {
                return accepted.ErrorCode == ExternalApplicationEntry.AccessDeniedCode
                    ? NotAvailable<AcceptedInvitationDto>()
                    : OperationResult<AcceptedInvitationDto>.Failure(accepted.ErrorCode, accepted.Message);
            }
        }
        return OperationResult<AcceptedInvitationDto>.Success(
            Accepted(invitation, invitation.ApplicationSystemId is { } applicationId ? await ClientAsync(applicationId, ct) : null));
    }

    private static OperationResult<AcceptedInvitationDto> SignInFirst() =>
        OperationResult<AcceptedInvitationDto>.Failure("LOGIN_REQUIRED", "Sign in to your account to accept this invitation.");

    /// <summary>
    /// One that an organization's provider opened only accepts for its applications. For the rest nobody is
    /// signed in, its own team included: that is given to the person, not to whoever runs the provider.
    /// </summary>
    private bool ServesFor(OrganizationInvitation invitation) =>
        session.OrganizationId is not { } opener || (invitation.ApplicationSystemId is not null && invitation.OrganizationId == opener);

    private static AcceptedInvitationDto Accepted(OrganizationInvitation invitation, OAuthClient? client) => client is null
        ? new() { OrganizationId = invitation.OrganizationId }
        : new() { ApplicationUrl = ExternalApplications.EntryAddress(client) };

    /// <summary>The pending invitation of the token and the account it is for, for whoever is about to register. The caller changes nothing if this fails.</summary>
    internal async Task<OperationResult<Offer>> FindOfferAsync(string token, CancellationToken ct) =>
        await FindAsync(token, ct) is { AcceptedAt: null } invitation ? await OfferAsync(invitation, ct) : NotAvailable<Offer>();

    /// <summary>Whether whoever registers for it would get a session that does not open it: they enter only with the provider of the organization.</summary>
    internal async Task<bool> RequiresProviderAsync(Offer offer, CancellationToken ct) =>
        !offer.IsToTeam && await OrganizationSignOnRules.IsRequiredAsync(db, options.Value, offer.Invitation.OrganizationId, offer.Invitation.Email, ct);

    /// <summary>
    /// The session proves the account and the link its address, so they lose nothing of what they had. It
    /// is true whatever becomes of the invitation, which is accepted afterwards.
    /// </summary>
    private Task<bool> ConfirmAddressAsync(Guid userId, OrganizationInvitation invitation, CancellationToken ct) => db.RunRetriableAsync(async () =>
    {
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        var unconfirmed = db.Users.Where(user => user.Id == userId && user.IsActive && !user.EmailConfirmed && user.NormalizedEmail == invitation.NormalizedEmail);
        // With another concurrency stamp, or whoever read the account before would write the old value back.
        var stamp = Guid.NewGuid().ToString();
        if (db.Database.IsRelational())
        {
            if (await unconfirmed.ExecuteUpdateAsync(setters => setters
                .SetProperty(user => user.EmailConfirmed, true).SetProperty(user => user.ConcurrencyStamp, stamp), ct) == 0)
                return false;
        }
        else
        {
            if (await unconfirmed.SingleOrDefaultAsync(ct) is not { } account)
                return false;
            (account.EmailConfirmed, account.ConcurrencyStamp) = (true, stamp);
        }
        db.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            Action = "EMAIL_CONFIRMED",
            UserId = userId,
            EntityName = nameof(OrganizationInvitation),
            EntityId = invitation.Id.ToString(),
            CreatedAt = clock.UtcNow
        });
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return true;
    });

    private Task<OperationResult> JoinTeamAsync(Guid userId, OrganizationInvitation invitation, CancellationToken ct) => db.RunRetriableAsync(async () =>
    {
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        await OrganizationLock.AcquireForPersonAsync(db, userId, ct);
        await OrganizationLock.AcquireAsync(db, invitation.OrganizationId, ct);

        // Everything again: it may have changed while this waited.
        var now = clock.UtcNow;
        var member = await db.OrganizationMembers.SingleOrDefaultAsync(item => item.OrganizationId == invitation.OrganizationId && item.UserId == userId, ct);
        if (!await OrganizationInvitations.PendingFor(db, userId, now).AnyAsync(item => item.Id == invitation.Id && item.Organization.Status == OrganizationStatus.Active, ct))
        {
            return member is not null && await db.OrganizationInvitations.AnyAsync(item => item.Id == invitation.Id && item.AcceptedByUserId == userId, ct)
                ? OperationResult.Success()
                : NotAvailable();
        }
        if (await PanelForAsync(userId, ct) is null)
            return NotAvailable();
        if (member is null && await db.OrganizationMembers.CountAsync(item => item.OrganizationId == invitation.OrganizationId, ct) >= options.Value.MaxMembers)
            return OperationResult.Failure("MEMBER_LIMIT_REACHED", $"A team can have at most {options.Value.MaxMembers} people.");
        if (!await OrganizationInvitations.TryAcceptAsync(db, invitation.Id, userId, now, ct))
            return NotAvailable();

        var role = invitation.MemberRole!.Value;
        if (member is null)
        {
            member = new OrganizationMember { Id = Guid.NewGuid(), OrganizationId = invitation.OrganizationId, UserId = userId, Role = role, CreatedAt = now };
            db.OrganizationMembers.Add(member);
            db.AddAudit("ORGANIZATION_MEMBER_JOINED", invitation.OrganizationId, userId, nameof(OrganizationMember), member.Id,
                new { userId, role = role.ToString(), invitationId = invitation.Id }, now);
        }
        else if (role == OrganizationMemberRole.Administrator && member.Role != role)
        {
            // They came in some other way since. An invitation takes nothing away.
            db.AddAudit("ORGANIZATION_MEMBER_ROLE_CHANGED", invitation.OrganizationId, userId, nameof(OrganizationMember), member.Id,
                new { userId, from = member.Role.ToString(), to = role.ToString(), invitationId = invitation.Id }, now);
            member.Role = role;
        }
        await OrganizationInvitations.EndAcceptedBeforeAsync(db, invitation, userId, now, ct);
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return OperationResult.Success();
    });

    // --- What it offers ------------------------------------------------------------------------

    private async Task<OrganizationInvitation?> FindAsync(string? token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 100)
            return null;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        return await db.OrganizationInvitations.AsNoTracking().Include(item => item.Organization).SingleOrDefaultAsync(item => item.TokenHash == hash, ct);
    }

    /// <summary>One that nobody accepted, if whoever has the address could accept it now.</summary>
    private async Task<OperationResult<Offer>> OfferAsync(OrganizationInvitation invitation, CancellationToken ct)
    {
        if (invitation.AcceptedAt is not null || invitation.EndedAt is not null || await ApplicationOfAsync(invitation, ct) is not { } application)
            return NotAvailable<Offer>();
        if (invitation.StateAt(clock.UtcNow) == OrganizationInvitationState.Expired)
            return OperationResult<Offer>.Failure("INVITATION_EXPIRED", "This invitation expired. Ask for another one.");

        var account = await db.Users.AsNoTracking().SingleOrDefaultAsync(user => user.NormalizedEmail == invitation.NormalizedEmail, ct);
        var isOpenToThem = account is not { IsActive: false } && (invitation.ApplicationSystemId is null
            ? await PanelForAsync(account?.Id, ct) is not null
            // They stop whoever is new: somebody who is in, and changed their address, gets the role that it gives.
            : EmailDomains.IsAllowed(invitation.Email!, application.RegistrationSettings?.AllowedEmailDomains) ||
                (account is not null && await userAccess.HasActiveAccessAsync(account.Id, application.Id, ct)));
        if (!isOpenToThem)
            return NotAvailable<Offer>();
        var state = account switch
        {
            null => InvitedAccountState.None,
            { EmailConfirmed: true } => InvitedAccountState.Ready,
            _ when !await UnconfirmedAccount.WasGivenSomethingAsync(db, account.Id, ct) => InvitedAccountState.Unconfirmed,
            // What recovering the password asks for.
            { HasLocalPassword: true, IsExternalUser: false } => InvitedAccountState.NeedsRecovery,
            _ => InvitedAccountState.NeedsAdministrator
        };
        return OperationResult<Offer>.Success(new Offer(invitation, application, account, state));
    }

    /// <summary>The application to sign in to, unless it is off or the organization is not active.</summary>
    private async Task<ApplicationSystem?> ApplicationOfAsync(OrganizationInvitation invitation, CancellationToken ct)
    {
        if (invitation.Organization.Status != OrganizationStatus.Active)
            return null;
        var active = db.ApplicationSystems.AsNoTracking().Include(item => item.RegistrationSettings)
            .Where(item => item.IsActive && item.RegistrationSettings != null);
        return invitation.ApplicationSystemId is { } applicationId
            ? await active.SingleOrDefaultAsync(item => item.Id == applicationId, ct)
            : await active.SingleOrDefaultAsync(item => item.Code == DomainConstants.SystemCodes.Organizations, ct);
    }

    /// <summary>
    /// The panel, if this person (or, without one, somebody new) has it or could join it with this
    /// invitation, by the rules of <see cref="ApplicationJoinService"/>: joining undoes no withdrawal.
    /// </summary>
    private async Task<ApplicationSystem?> PanelForAsync(Guid? userId, CancellationToken ct)
    {
        var panel = await db.ApplicationSystems.AsNoTracking().Include(item => item.RegistrationSettings)
            .SingleOrDefaultAsync(item => item.Code == DomainConstants.SystemCodes.Organizations && item.IsActive, ct);
        if (panel is null || (userId is { } holder && await userAccess.HasActiveAccessAsync(holder, panel.Id, ct)))
            return panel;
        return panel.RegistrationSettings?.RegistrationMode == ApplicationRegistrationMode.Open &&
            !await db.UserApplicationAccesses.AnyAsync(access => access.UserId == userId && access.ApplicationSystemId == panel.Id, ct)
                ? panel
                : null;
    }

    /// <summary>Whether they accepted it and are still there, with somewhere to go.</summary>
    private async Task<bool> IsAcceptedByAsync(OrganizationInvitation invitation, Guid userId, CancellationToken ct) => invitation.AcceptedByUserId == userId &&
        await ApplicationOfAsync(invitation, ct) is not null &&
        (invitation.ApplicationSystemId is { } applicationId
            ? await userAccess.HasActiveAccessAsync(userId, applicationId, ct)
            : await db.OrganizationMembers.AnyAsync(member => member.OrganizationId == invitation.OrganizationId && member.UserId == userId, ct));

    private Task<OAuthClient> ClientAsync(Guid applicationId, CancellationToken ct) =>
        db.OAuthClients.AsNoTracking().Include(client => client.ApplicationSystem).SingleAsync(client => client.ApplicationSystemId == applicationId, ct);

    private async Task<InvitationOfferDto> ToDtoAsync(Offer offer, Guid? signedInUserId, CancellationToken ct)
    {
        var client = offer.IsToTeam ? null : await ClientAsync(offer.Application.Id, ct);
        var address = client is null ? null : ExternalApplications.ReturnAddress(client);
        var inTesting = ExternalApplications.IsInTesting(offer.Application);
        return new()
        {
            OrganizationName = offer.Invitation.Organization.Name,
            ApplicationName = client is null ? null : offer.Application.Name,
            ApplicationCode = offer.Application.Code,
            MemberRole = offer.Invitation.MemberRole?.ToString(),
            Email = offer.Invitation.Email ?? offer.Account?.Email ?? string.Empty,
            Scopes = client is null ? [] : ExternalApplications.Scopes(client.ClientType),
            InTesting = inTesting,
            VerifiedDomain = address is null || inTesting
                ? null
                : ProductionRules.DomainOf(address, await OrganizationDomains.VerifiedAsync(db, offer.Invitation.OrganizationId, ct)),
            RedirectHost = address is null ? string.Empty : new Uri(address).IdnHost,
            Account = offer.State.ToString(),
            HasPassword = offer is { State: InvitedAccountState.Ready, Account.HasLocalPassword: true },
            CanGetPassword = offer is { State: InvitedAccountState.Ready, Account: { HasLocalPassword: false } account, Application.RegistrationSettings.AllowPasswordLogin: true } &&
                await OrganizationOnlyAccounts.MayGetPasswordAsync(db, account.Id, ct),
            AsksPassword = offer.State == InvitedAccountState.Unconfirmed ||
                (offer.State == InvitedAccountState.None && offer.Application.RegistrationSettings!.AllowPasswordLogin),
            IsSignedIn = signedInUserId is not null && offer.Account?.Id == signedInUserId,
            IsAccepted = offer.Invitation.AcceptedAt is not null,
            Accepted = offer.Invitation.AcceptedAt is null ? null : Accepted(offer.Invitation, client)
        };
    }
}

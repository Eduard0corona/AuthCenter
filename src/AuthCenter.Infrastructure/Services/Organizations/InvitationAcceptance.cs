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

/// <summary>
/// What the link of an invitation offers, and accepting it. The token proves who may ask: whoever holds
/// it received the email. To anybody else there is one answer, whatever became of the invitation.
/// </summary>
public sealed class InvitationAcceptance(
    AuthCenterDbContext db,
    ExternalApplicationEntry entry,
    IUserAccessService userAccess,
    IDateTimeProvider clock,
    IOptions<OrganizationSettings> options)
{
    private const string NotAvailableCode = "INVITATION_NOT_AVAILABLE";
    private const string NotAvailableMessage = "This invitation is not available.";

    internal static OperationResult NotAvailable() => OperationResult.Failure(NotAvailableCode, NotAvailableMessage);
    private static OperationResult<T> NotAvailable<T>() => OperationResult<T>.Failure(NotAvailableCode, NotAvailableMessage);

    /// <param name="Application">The one to sign in to: that of the invitation, or the panel.</param>
    /// <param name="Account">The one with the invited address, if there is any.</param>
    internal sealed record Offer(OrganizationInvitation Invitation, ApplicationSystem Application, ApplicationUser? Account)
    {
        public bool IsToTeam => Invitation.ApplicationSystemId is null;
    }

    /// <summary>What the link offers, without changing anything. Failure: INVITATION_NOT_AVAILABLE or INVITATION_EXPIRED.</summary>
    public async Task<OperationResult<InvitationOfferDto>> DescribeAsync(string token, Guid? signedInUserId, CancellationToken ct)
    {
        if (await FindAsync(token, ct) is not { } invitation)
            return NotAvailable<InvitationOfferDto>();
        if (invitation.AcceptedAt is not null)
        {
            return signedInUserId is { } userId && await IsAcceptedByAsync(invitation, userId, ct)
                ? OperationResult<InvitationOfferDto>.Success(await ToDtoAsync(
                    new Offer(invitation, (await ApplicationOfAsync(invitation, ct))!, await db.Users.AsNoTracking().SingleAsync(user => user.Id == userId, ct)), ct))
                : NotAvailable<InvitationOfferDto>();
        }
        var offered = await OfferAsync(invitation, ct);
        return offered.IsSuccess
            ? OperationResult<InvitationOfferDto>.Success(await ToDtoAsync(offered.Data!, ct))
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
        if (!await IsAcceptedByAsync(invitation, userId, ct))
        {
            var offered = await OfferAsync(invitation, ct);
            if (!offered.IsSuccess)
                return OperationResult<AcceptedInvitationDto>.Failure(offered.ErrorCode, offered.Message);
            if (offered.Data!.Account is not { EmailConfirmed: true } account || account.Id != userId)
                return OperationResult<AcceptedInvitationDto>.Failure("INVITATION_FOR_ANOTHER_ACCOUNT", "This invitation is for another email address.");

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
        return OperationResult<AcceptedInvitationDto>.Success(invitation.ApplicationSystemId is { } applicationId
            ? new() { ApplicationUrl = ExternalApplications.EntryAddress(await ClientAsync(applicationId, ct)) }
            : new() { OrganizationId = invitation.OrganizationId });
    }

    /// <summary>The pending invitation of the token and the account it is for, for whoever is about to register. The caller changes nothing if this fails.</summary>
    internal async Task<OperationResult<Offer>> FindOfferAsync(string token, CancellationToken ct) =>
        await FindAsync(token, ct) is { AcceptedAt: null } invitation ? await OfferAsync(invitation, ct) : NotAvailable<Offer>();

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
            db.OrganizationMembers.Add(member = new OrganizationMember { Id = Guid.NewGuid(), OrganizationId = invitation.OrganizationId, UserId = userId, Role = role, CreatedAt = now });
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
            : EmailDomains.IsAllowed(invitation.Email!, application.RegistrationSettings?.AllowedEmailDomains));
        return isOpenToThem ? OperationResult<Offer>.Success(new Offer(invitation, application, account)) : NotAvailable<Offer>();
    }

    /// <summary>The application to sign in to, unless it is off or the organization is not active.</summary>
    private Task<ApplicationSystem?> ApplicationOfAsync(OrganizationInvitation invitation, CancellationToken ct) => invitation.Organization.Status != OrganizationStatus.Active
        ? Task.FromResult<ApplicationSystem?>(null)
        : db.ApplicationSystems.AsNoTracking().Include(item => item.RegistrationSettings)
            .Where(item => item.IsActive && item.RegistrationSettings != null)
            .SingleOrDefaultAsync(item => invitation.ApplicationSystemId == null ? item.Code == DomainConstants.SystemCodes.Organizations : item.Id == invitation.ApplicationSystemId, ct);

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

    private async Task<InvitationOfferDto> ToDtoAsync(Offer offer, CancellationToken ct)
    {
        var account = offer.Account switch { null => "None", { EmailConfirmed: false } => "Unconfirmed", _ => "Ready" };
        return new InvitationOfferDto
        {
            OrganizationName = offer.Invitation.Organization.Name,
            ApplicationName = offer.IsToTeam ? null : offer.Application.Name,
            ApplicationCode = offer.Application.Code,
            MemberRole = offer.Invitation.MemberRole?.ToString(),
            Email = offer.Invitation.Email ?? offer.Account?.Email ?? string.Empty,
            Scopes = offer.IsToTeam ? [] : ExternalApplications.Scopes((await ClientAsync(offer.Application.Id, ct)).ClientType),
            InTesting = ExternalApplications.IsInTesting(offer.Application),
            Account = account,
            AsksPassword = account != "Ready" && offer.Application.RegistrationSettings!.AllowPasswordLogin,
            IsAccepted = offer.Invitation.AcceptedAt is not null
        };
    }
}

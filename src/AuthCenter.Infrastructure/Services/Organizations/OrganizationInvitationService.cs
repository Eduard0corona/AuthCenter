using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses.Organizations;
using AuthCenter.Domain.Common;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Settings;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services.Organizations;

public sealed class OrganizationInvitationService(
    AuthCenterDbContext db,
    OrganizationChanges changes,
    IEmailService email,
    ILookupNormalizer normalizer,
    IDateTimeProvider clock,
    IOptions<OrganizationSettings> options,
    IOptions<OidcSettings> oidc) : IOrganizationInvitationService
{
    /// <summary>
    /// Whatever the organization may send in a day, nobody has to receive more than this from it. Counted by
    /// the address as it is written, not by mailbox: ana+1@ and ana+2@ are two, wherever they arrive.
    /// </summary>
    private const int MaxPerRecipientPerDay = 3;

    private static readonly CultureInfo Spanish = CultureInfo.GetCultureInfo("es");
    private static readonly (string Code, string Message) NotFound = ("INVITATION_NOT_FOUND", "Invitation not found in this organization.");

    private readonly OrganizationSettings _settings = options.Value;

    /// <summary>What somebody is invited to: an application, with a role in it or without one, or the team.</summary>
    private sealed record Destination(Guid? ApplicationId, Guid? RoleId, OrganizationMemberRole? MemberRole);

    public Task<IReadOnlyList<OrganizationInvitationDto>> GetTeamAsync(OrganizationAccess access, CancellationToken ct = default) =>
        ListAsync(Shown(access).Where(invitation => invitation.ApplicationSystemId == null), ct);

    public async Task<IReadOnlyList<OrganizationInvitationDto>?> GetApplicationAsync(OrganizationAccess access, Guid applicationId, CancellationToken ct = default) =>
        await db.ApplicationSystems.AnyAsync(application => application.Id == applicationId && application.OrganizationId == access.OrganizationId, ct)
            ? await ListAsync(Shown(access).Where(invitation => invitation.ApplicationSystemId == applicationId), ct)
            : null;

    public Task<OperationResult<OrganizationInvitationDto>> InviteToTeamAsync(OrganizationAccess access, InviteToTeamRequest request, CancellationToken ct = default) =>
        SendOnceAsync(access, id => InviteAsync(access, id, new(null, null, Enum.Parse<OrganizationMemberRole>(request.Role)), request.Email.Trim(), replaced: null, ct), ct);

    public Task<OperationResult<OrganizationInvitationDto>> InviteToApplicationAsync(
        OrganizationAccess access, Guid applicationId, InviteToApplicationRequest request, CancellationToken ct = default) =>
        SendOnceAsync(access, id => InviteAsync(access, id, new(applicationId, request.RoleId, null), request.Email.Trim(), replaced: null, ct), ct);

    public Task<OperationResult<OrganizationInvitationDto>> ResendAsync(OrganizationAccess access, Guid invitationId, CancellationToken ct = default) =>
        SendOnceAsync(access, id => ChangeAsync(access, invitationId, invitation =>
            InviteAsync(access, id, new(invitation.ApplicationSystemId, invitation.RoleId, invitation.MemberRole), invitation.Email!, invitation, ct), ct), ct);

    public async Task<OperationResult> CancelAsync(OrganizationAccess access, Guid invitationId, CancellationToken ct = default)
    {
        // Chosen here, so that a second attempt knows whether it was the first one that canceled it.
        var now = clock.UtcNow;
        var result = await changes.RunAsync(access, async () =>
            await db.OrganizationInvitations.AnyAsync(item => item.Id == invitationId && item.OrganizationId == access.OrganizationId && item.EndedAt == now, ct)
                ? OperationResult<bool>.Success(true)
                : await ChangeAsync(access, invitationId, async invitation =>
                {
                    if (!await OrganizationInvitations.TryEndAsync(db, invitation.Id, now, ct))
                        return AlreadyIn<bool>(invitation.ApplicationSystemId);
                    Audit("ORGANIZATION_INVITATION_CANCELED", access, invitation, invitation.ApplicationSystem?.Code, invitation.Role?.DisplayName, replaced: null, now);
                    await db.SaveChangesAsync(ct);
                    return OperationResult<bool>.Success(true);
                }, ct), ct);
        return result.IsSuccess ? OperationResult.Success() : OperationResult.Failure(result.ErrorCode, result.Message, result.Details);
    }

    /// <summary>
    /// Sends one invitation, whose id is chosen before the attempts: if the answer to the commit is lost, the
    /// next attempt finds it made, and it is the success that it was.
    /// </summary>
    private Task<OperationResult<OrganizationInvitationDto>> SendOnceAsync(
        OrganizationAccess access, Func<Guid, Task<OperationResult<OrganizationInvitationDto>>> send, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        return changes.RunAsync(access, async () =>
        {
            var made = await db.OrganizationInvitations.AsNoTracking().Include(item => item.Role)
                .SingleOrDefaultAsync(item => item.Id == id && item.OrganizationId == access.OrganizationId, ct);
            return made is null ? await send(id) : OperationResult<OrganizationInvitationDto>.Success(ToDto(made, made.Email, made.Role?.DisplayName, clock.UtcNow));
        }, ct);
    }

    /// <summary>
    /// Saves the invitation and its email, which are one thing. Nothing here may depend on whether the
    /// address has an account, but for who is already in, whom the organization sees in its lists.
    /// </summary>
    /// <param name="replaced">The one whose place it takes, when it is sent again.</param>
    private async Task<OperationResult<OrganizationInvitationDto>> InviteAsync(
        OrganizationAccess access, Guid id, Destination to, string address, OrganizationInvitation? replaced, CancellationToken ct)
    {
        var normalized = normalizer.NormalizeEmail(address);
        ApplicationSystem? application = null;
        string? roleName = null;
        if (to.ApplicationId is { } applicationId)
        {
            application = await db.ApplicationSystems.AsNoTracking().Include(item => item.RegistrationSettings)
                .SingleOrDefaultAsync(item => item.Id == applicationId && item.OrganizationId == access.OrganizationId, ct);
            if (application is null)
                return Failure("APPLICATION_NOT_FOUND", "Application not found in this organization.");
            if (!application.IsActive)
                return Failure("APPLICATION_INACTIVE", "The application is off. Activate it first.");
            if (to.RoleId is { } roleId)
            {
                roleName = await db.Roles
                    .Where(role => role.Id == roleId && role.ApplicationSystemId == applicationId && role.IsActive && !role.IsSystemRole)
                    .Select(role => role.DisplayName).SingleOrDefaultAsync(ct);
                if (roleName is null)
                    return Failure("ROLE_NOT_FOUND", "Role not found in this application.");
            }
            if (!EmailDomains.IsAllowed(address, application.RegistrationSettings?.AllowedEmailDomains))
                return Failure("EMAIL_DOMAIN_NOT_ALLOWED", "The application does not accept addresses of this domain.");
        }
        var isIn = to.ApplicationId is null
            ? await db.OrganizationMembers.AnyAsync(member => member.OrganizationId == access.OrganizationId && member.User.NormalizedEmail == normalized, ct)
            : await ExternalApplications.People(db).AnyAsync(person => person.ApplicationSystemId == to.ApplicationId && person.User.NormalizedEmail == normalized, ct);
        if (isIn)
            return AlreadyIn<OrganizationInvitationDto>(to.ApplicationId);

        var now = clock.UtcNow;
        var replacedId = replaced?.Id;
        var others = await db.OrganizationInvitations
            .Where(invitation => invitation.OrganizationId == access.OrganizationId && invitation.ApplicationSystemId == to.ApplicationId && invitation.NormalizedEmail == normalized
                && invitation.AcceptedAt == null && invitation.EndedAt == null && invitation.Id != replacedId)
            .ToListAsync(ct);
        if (others.Exists(invitation => invitation.StateAt(now) == OrganizationInvitationState.Pending))
            return Failure("ALREADY_INVITED", "This address already has an invitation. Send it again instead.");
        if (to.ApplicationId is null && await TeamSizeAsync(access, replacedId, now, ct) >= _settings.MaxMembers)
            return Failure("MEMBER_LIMIT_REACHED", $"A team can have at most {_settings.MaxMembers} people, those who are invited included.");

        var since = now - OrganizationInvitations.CountedFor;
        var today = db.OrganizationInvitations.Where(invitation => invitation.OrganizationId == access.OrganizationId && invitation.CreatedAt > since);
        if (await today.CountAsync(invitation => invitation.NormalizedEmail == normalized, ct) >= MaxPerRecipientPerDay)
            return Failure("INVITATION_RECIPIENT_LIMIT", $"The same address can be sent at most {MaxPerRecipientPerDay} invitations a day.");
        if (await today.CountAsync(ct) >= _settings.MaxInvitationsPerDay)
            return Failure("INVITATION_LIMIT_REACHED", $"An organization can send at most {_settings.MaxInvitationsPerDay} invitations a day.");

        // Those that expired too: the new one is what the organization sees of this address.
        foreach (var old in replaced is null ? others : others.Append(replaced))
        {
            if (!await OrganizationInvitations.TryEndAsync(db, old.Id, now, ct))
                return AlreadyIn<OrganizationInvitationDto>(to.ApplicationId);
        }
        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var invitation = new OrganizationInvitation
        {
            Id = id,
            OrganizationId = access.OrganizationId,
            ApplicationSystemId = to.ApplicationId,
            RoleId = to.RoleId,
            MemberRole = to.MemberRole,
            Email = address,
            NormalizedEmail = normalized,
            TokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))),
            CreatedAt = now,
            ExpiresAt = now + OrganizationInvitations.Lifetime,
            InvitedByUserId = access.UserId
        };
        db.OrganizationInvitations.Add(invitation);
        Audit("ORGANIZATION_INVITATION_SENT", access, invitation, application?.Code, roleName, replacedId, now);
        await SendAsync(invitation, address, token, application?.Name, ct);
        await db.SaveChangesAsync(ct);
        return OperationResult<OrganizationInvitationDto>.Success(ToDto(invitation, address, roleName, now));
    }

    private async Task SendAsync(OrganizationInvitation invitation, string address, string token, string? applicationName, CancellationToken ct)
    {
        var organization = await db.Organizations.Where(item => item.Id == invitation.OrganizationId).Select(item => item.Name).SingleAsync(ct);
        // The day in which it expires where it is latest, twelve hours behind: before that day it works everywhere.
        var day = invitation.ExpiresAt.AddHours(-12).ToString("d 'de' MMMM 'de' yyyy", Spanish);
        await email.SendNotificationAsync(
            address,
            // AuthCenter must not let it be seen that it knows the person, and the address is the
            // organization's to write: it could carry a message that the email would sign.
            toName: null,
            $"{organization} te invita a {applicationName ?? "su equipo"}",
            $"Para aceptar, abre el enlace antes del {day}. Si no esperabas esta invitación, ignora este mensaje: no pasa nada hasta que alguien la acepte.",
            $"{oidc.Value.NormalizedPublicOrigin}/invitacion?token={token}",
            "Ver la invitación",
            EmailLanguage.Spanish,
            ct);
    }

    /// <summary>Whoever is in the team or may be by accepting, but for the invitation that is sent again.</summary>
    private async Task<int> TeamSizeAsync(OrganizationAccess access, Guid? replacedId, DateTime now, CancellationToken ct) =>
        await db.OrganizationMembers.CountAsync(member => member.OrganizationId == access.OrganizationId, ct) +
        await OrganizationInvitations.Pending(db, now).CountAsync(invitation =>
            invitation.OrganizationId == access.OrganizationId && invitation.ApplicationSystemId == null && invitation.Id != replacedId, ct);

    // --- Changes -------------------------------------------------------------------------------

    /// <summary>Changes one that nobody accepted, pending or expired. The organization is already locked.</summary>
    private async Task<OperationResult<T>> ChangeAsync<T>(OrganizationAccess access, Guid invitationId, Func<OrganizationInvitation, Task<OperationResult<T>>> change, CancellationToken ct)
    {
        var invitation = await Shown(access).Include(item => item.ApplicationSystem).Include(item => item.Role).SingleOrDefaultAsync(item => item.Id == invitationId, ct);
        if (invitation is null)
            return OperationResult<T>.Failure(NotFound.Code, NotFound.Message);
        return invitation.AcceptedAt is null ? await change(invitation) : AlreadyIn<T>(invitation.ApplicationSystemId);
    }

    /// <param name="replaced">The invitation whose place it takes.</param>
    private void Audit(string action, OrganizationAccess access, OrganizationInvitation invitation, string? applicationCode, string? roleName, Guid? replaced, DateTime now) =>
        db.AddAudit(action, access.OrganizationId, access.UserId, nameof(OrganizationInvitation), invitation.Id,
            new { applicationSystemId = invitation.ApplicationSystemId, roleId = invitation.RoleId, role = invitation.MemberRole?.ToString() ?? roleName, replaces = replaced }, now, applicationCode);

    private static OperationResult<OrganizationInvitationDto> Failure(string code, string message) => OperationResult<OrganizationInvitationDto>.Failure(code, message);

    /// <summary>They were in, or accepted while this was being decided.</summary>
    private static OperationResult<T> AlreadyIn<T>(Guid? applicationId) => applicationId is null
        ? OperationResult<T>.Failure("ALREADY_A_MEMBER", "This person is already in the team.")
        : OperationResult<T>.Failure("ALREADY_IN_APPLICATION", "This person is already in the application.");

    // --- Data ----------------------------------------------------------------------------------

    /// <summary>
    /// What the organization sees: neither those that ended nor, once accepted, those of whoever is no
    /// longer in the application or in the team, or deleted their account.
    /// </summary>
    private IQueryable<OrganizationInvitation> Shown(OrganizationAccess access)
    {
        var people = ExternalApplications.People(db);
        return db.OrganizationInvitations.Where(invitation => invitation.OrganizationId == access.OrganizationId && invitation.EndedAt == null && (invitation.AcceptedAt == null ||
            (invitation.ApplicationSystemId != null
                ? people.Any(person => person.ApplicationSystemId == invitation.ApplicationSystemId && person.UserId == invitation.AcceptedByUserId)
                : db.OrganizationMembers.Any(member => member.OrganizationId == invitation.OrganizationId && member.UserId == invitation.AcceptedByUserId && member.User.DeletedAt == null))));
    }

    private async Task<IReadOnlyList<OrganizationInvitationDto>> ListAsync(IQueryable<OrganizationInvitation> invitations, CancellationToken ct)
    {
        var shown = await invitations.AsNoTracking()
            .OrderByDescending(invitation => invitation.CreatedAt).ThenBy(invitation => invitation.Id)
            .Select(invitation => new { Invitation = invitation, PersonEmail = invitation.AcceptedBy!.Email, RoleName = invitation.Role!.DisplayName })
            .ToListAsync(ct);
        var now = clock.UtcNow;
        return shown.Select(item => ToDto(item.Invitation, item.Invitation.AcceptedAt is null ? item.Invitation.Email : item.PersonEmail, item.RoleName, now)).ToList();
    }

    private static OrganizationInvitationDto ToDto(OrganizationInvitation invitation, string? address, string? roleName, DateTime now) => new()
    {
        Id = invitation.Id,
        Email = address ?? string.Empty,
        State = invitation.StateAt(now).ToString(),
        Role = invitation.MemberRole?.ToString() ?? roleName,
        SentAt = invitation.CreatedAt.AsUtc(),
        ExpiresAt = invitation.ExpiresAt.AsUtc(),
        AcceptedAt = invitation.AcceptedAt.AsUtc()
    };
}

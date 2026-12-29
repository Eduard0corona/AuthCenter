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
    /// <summary>Whatever the organization may send in a day, nobody has to receive more than this from it.</summary>
    private const int MaxPerRecipientPerDay = 3;

    private static readonly TimeSpan Day = TimeSpan.FromHours(24);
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
        changes.RunAsync(access, () => InviteAsync(access, new(null, null, Enum.Parse<OrganizationMemberRole>(request.Role)), request.Email.Trim(), replaced: null, ct), ct);

    public Task<OperationResult<OrganizationInvitationDto>> InviteToApplicationAsync(
        OrganizationAccess access, Guid applicationId, InviteToApplicationRequest request, CancellationToken ct = default) =>
        changes.RunAsync(access, () => InviteAsync(access, new(applicationId, request.RoleId, null), request.Email.Trim(), replaced: null, ct), ct);

    public Task<OperationResult<OrganizationInvitationDto>> ResendAsync(OrganizationAccess access, Guid invitationId, CancellationToken ct = default) =>
        ChangeAsync(access, invitationId, invitation =>
            InviteAsync(access, new(invitation.ApplicationSystemId, invitation.RoleId, invitation.MemberRole), invitation.Email!, invitation, ct), ct);

    public async Task<OperationResult> CancelAsync(OrganizationAccess access, Guid invitationId, CancellationToken ct = default)
    {
        var result = await ChangeAsync(access, invitationId, async invitation =>
        {
            var now = clock.UtcNow;
            invitation.EndedAt = now;
            Audit("ORGANIZATION_INVITATION_CANCELED", access, invitation, invitation.ApplicationSystem?.Code, invitation.Role?.DisplayName, replaced: null, now);
            await db.SaveChangesAsync(ct);
            return OperationResult<OrganizationInvitationDto>.Success(ToDto(invitation, invitation.Email!, invitation.Role?.DisplayName, now));
        }, ct);
        return result.IsSuccess ? OperationResult.Success() : OperationResult.Failure(result.ErrorCode, result.Message, result.Details);
    }

    /// <summary>
    /// Saves the invitation and its email, which are one thing. Nothing here may depend on whether the
    /// address has an account, but for who is already in, whom the organization sees in its lists.
    /// </summary>
    /// <param name="replaced">The one whose place it takes, when it is sent again.</param>
    private async Task<OperationResult<OrganizationInvitationDto>> InviteAsync(
        OrganizationAccess access, Destination to, string address, OrganizationInvitation? replaced, CancellationToken ct)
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
            if (await ExternalApplications.People(db).AnyAsync(person => person.ApplicationSystemId == applicationId && person.User.NormalizedEmail == normalized, ct))
                return AlreadyIn(to.ApplicationId);
        }
        else if (await db.OrganizationMembers.AnyAsync(member => member.OrganizationId == access.OrganizationId && member.User.NormalizedEmail == normalized, ct))
        {
            return AlreadyIn(to.ApplicationId);
        }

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

        var since = now - Day;
        var today = db.OrganizationInvitations.Where(invitation => invitation.OrganizationId == access.OrganizationId && invitation.CreatedAt > since);
        if (await today.CountAsync(invitation => invitation.NormalizedEmail == normalized, ct) >= MaxPerRecipientPerDay)
            return Failure("INVITATION_RECIPIENT_LIMIT", $"The same address can be sent at most {MaxPerRecipientPerDay} invitations a day.");
        if (await today.CountAsync(ct) >= _settings.MaxInvitationsPerDay)
            return Failure("INVITATION_LIMIT_REACHED", $"An organization can send at most {_settings.MaxInvitationsPerDay} invitations a day.");

        // Those that expired too: the new one is what the organization sees of this address.
        foreach (var old in others)
            old.EndedAt = now;
        if (replaced is not null)
            replaced.EndedAt = now;
        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var invitation = new OrganizationInvitation
        {
            Id = Guid.NewGuid(),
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
            // Not a name: AuthCenter must not let it be seen that it knows the person.
            address,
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

    /// <summary>Changes one that nobody accepted, pending or expired.</summary>
    private Task<OperationResult<OrganizationInvitationDto>> ChangeAsync(
        OrganizationAccess access, Guid invitationId, Func<OrganizationInvitation, Task<OperationResult<OrganizationInvitationDto>>> change, CancellationToken ct) =>
        changes.RunAsync(access, async () =>
        {
            var invitation = await Shown(access).Include(item => item.ApplicationSystem).Include(item => item.Role).SingleOrDefaultAsync(item => item.Id == invitationId, ct);
            if (invitation is null)
                return Failure(NotFound.Code, NotFound.Message);
            return invitation.AcceptedAt is null ? await change(invitation) : AlreadyIn(invitation.ApplicationSystemId);
        }, ct);

    /// <param name="replaced">The invitation whose place it takes.</param>
    private void Audit(string action, OrganizationAccess access, OrganizationInvitation invitation, string? applicationCode, string? roleName, Guid? replaced, DateTime now) =>
        db.AddAudit(action, access.OrganizationId, access.UserId, nameof(OrganizationInvitation), invitation.Id,
            new { applicationSystemId = invitation.ApplicationSystemId, roleId = invitation.RoleId, role = invitation.MemberRole?.ToString() ?? roleName, replaces = replaced }, now, applicationCode);

    private static OperationResult<OrganizationInvitationDto> Failure(string code, string message) => OperationResult<OrganizationInvitationDto>.Failure(code, message);

    private static OperationResult<OrganizationInvitationDto> AlreadyIn(Guid? applicationId) => applicationId is null
        ? Failure("ALREADY_A_MEMBER", "This person is already in the team.")
        : Failure("ALREADY_IN_APPLICATION", "This person is already in the application.");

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

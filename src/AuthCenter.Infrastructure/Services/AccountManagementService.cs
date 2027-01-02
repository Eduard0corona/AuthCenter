using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Contracts.Responses.Auth;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services;

public class AccountManagementService : IAccountManagementService
{
    private readonly AuthCenterDbContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SignInManager<ApplicationUser> _signInManager;
    private readonly IRefreshTokenService _refreshTokenService;
    private readonly IEmailService _emailService;
    private readonly IActionLinkService _actionLinkService;
    private readonly IDateTimeProvider _dateTimeProvider;
    private readonly IAuditService _auditService;
    private readonly ISingleSignOnSessionService _sessions;
    private readonly IUserAccessService _access;
    private readonly LastingCredentials _credentials;

    public AccountManagementService(
        AuthCenterDbContext db,
        UserManager<ApplicationUser> userManager,
        SignInManager<ApplicationUser> signInManager,
        IRefreshTokenService refreshTokenService,
        IEmailService emailService,
        IActionLinkService actionLinkService,
        IDateTimeProvider dateTimeProvider,
        IAuditService auditService,
        ISingleSignOnSessionService sessions,
        IUserAccessService access,
        LastingCredentials credentials)
    {
        _db = db;
        _userManager = userManager;
        _signInManager = signInManager;
        _refreshTokenService = refreshTokenService;
        _emailService = emailService;
        _actionLinkService = actionLinkService;
        _dateTimeProvider = dateTimeProvider;
        _auditService = auditService;
        _sessions = sessions;
        _access = access;
        _credentials = credentials;
    }

    public async Task<OperationResult> ChangePasswordAsync(Guid userId, Guid? currentSessionId, ChangePasswordRequest request, CancellationToken ct = default)
    {
        var user = await _userManager.FindByIdAsync(userId.ToString());
        if (user is null)
            return OperationResult.Failure("USER_NOT_FOUND", "User not found.");

        if (!user.HasLocalPassword)
            return OperationResult.Failure("NO_LOCAL_PASSWORD", "Account uses external login; password cannot be changed.");

        var check = await CheckPasswordAsync(user, request.CurrentPassword, "PASSWORD_CHANGE_FAILED", ct);
        if (!check.IsSuccess)
            return check;

        var result = await _userManager.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword);
        if (!result.Succeeded)
            return OperationResult.Failure("PASSWORD_CHANGE_FAILED", string.Join(", ", result.Errors.Select(e => e.Description)));

        user.MustChangePassword = false;
        user.UpdatedAt = _dateTimeProvider.UtcNow;
        await _userManager.UpdateAsync(user);

        // A password is often changed because someone else knows it: what they opened with it ends.
        if (currentSessionId is { } current)
            await _refreshTokenService.RevokeOthersForUserAsync(userId, current, ct);
        else
            await _refreshTokenService.RevokeAllForUserAsync(userId, ct);
        await RevokeAllTrustedDevicesAsync(userId, ct);

        await _auditService.LogAsync("CHANGE_PASSWORD", userId: userId, ct: ct);
        await _emailService.SendSecurityNoticeAsync(user.Email!, user.FullName, "Tu contraseña cambió",
            "La contraseña de tu cuenta cambió. Tus otras sesiones se cerraron y tus dispositivos de confianza tendrán que verificarse otra vez.", ct);
        return OperationResult.Success();
    }

    /// <summary>
    /// The current password, counted like at sign-in: failures lock the account, so a stolen session is
    /// not a place to guess it.
    /// </summary>
    private async Task<OperationResult> CheckPasswordAsync(ApplicationUser user, string password, string failureCode, CancellationToken ct)
    {
        var check = await _signInManager.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);
        if (check.Succeeded)
            return OperationResult.Success();
        await _auditService.LogAsync(check.IsLockedOut ? "ACCOUNT_PASSWORD_LOCKED_OUT" : "ACCOUNT_PASSWORD_FAILED", userId: user.Id, ct: ct);
        return check.IsLockedOut
            ? OperationResult.Failure("ACCOUNT_LOCKED", "Account temporarily locked due to repeated failed attempts.")
            : OperationResult.Failure(failureCode, "Incorrect password.");
    }

    public async Task<IReadOnlyList<SessionDto>> GetActiveSessionsAsync(Guid userId, CancellationToken ct = default)
    {
        var tokens = await _refreshTokenService.GetActiveSessionsAsync(userId, ct);
        return tokens.Select(t => new SessionDto
        {
            Id = t.Id,
            ApplicationCode = t.ApplicationCode,
            IpAddress = t.IpAddress,
            UserAgent = t.UserAgent,
            CreatedAt = t.CreatedAt,
            ExpiresAt = t.ExpiresAt
        }).ToList();
    }

    public async Task<OperationResult> RevokeSessionAsync(Guid userId, Guid tokenId, CancellationToken ct = default)
    {
        var token = await _refreshTokenService.FindByIdAsync(tokenId, ct);
        if (token is null || token.UserId != userId)
            return OperationResult.Failure("SESSION_NOT_FOUND", "Session not found.");

        if (token.RevokedAt is not null)
            return OperationResult.Failure("SESSION_ALREADY_REVOKED", "Session is already revoked.");

        // A hosted-login session also ends the application grants it authorized and notifies the
        // clients signed in through it; an application grant is revoked on its own.
        if (token.OAuthClientId is null)
        {
            var ended = await _sessions.EndSessionAsync(userId, tokenId, "user_revoked", ct);
            if (!ended.IsSuccess)
                return ended;
        }
        else
        {
            await _refreshTokenService.RevokeAsync(token, null, ct);
        }
        await _auditService.LogAsync("REVOKE_SESSION", userId: userId, entityId: tokenId.ToString(), ct: ct);
        return OperationResult.Success();
    }

    public async Task<OperationResult> RevokeAllSessionsAsync(Guid userId, CancellationToken ct = default)
    {
        await _refreshTokenService.RevokeAllForUserAsync(userId, ct);
        await _auditService.LogAsync("REVOKE_ALL_SESSIONS", userId: userId, ct: ct);
        return OperationResult.Success();
    }

    public async Task<IReadOnlyList<ExternalProviderDto>> GetExternalProvidersAsync(Guid userId, CancellationToken ct = default)
    {
        var providers = await _db.ExternalIdentityProviders
            .Where(p => p.UserId == userId && p.IsActive)
            .AsNoTracking()
            .ToListAsync(ct);
        // Enterprise links are stored as "Federation:{provider id}"; show the provider's name. Those of the
        // organizations, as "Organization:{organization id}": show the organization's.
        var enterpriseIds = providers.Select(p => EnterpriseId(p.Provider)).OfType<Guid>().ToList();
        var enterpriseNames = enterpriseIds.Count == 0
            ? new Dictionary<Guid, string>()
            : (await _db.FederationProviders.Where(p => enterpriseIds.Contains(p.Id)).Select(p => new { p.Id, p.Name }).ToListAsync(ct))
                .Concat(await _db.Organizations.Where(o => enterpriseIds.Contains(o.Id)).Select(o => new { o.Id, o.Name }).ToListAsync(ct))
                .ToDictionary(p => p.Id, p => p.Name);

        return providers.Select(p =>
        {
            var enterpriseId = EnterpriseId(p.Provider);
            return new ExternalProviderDto
            {
                Id = p.Id,
                Provider = p.Provider,
                ProviderName = enterpriseId is { } id ? enterpriseNames.GetValueOrDefault(id, "Enterprise provider") : p.Provider,
                Enterprise = enterpriseId is not null,
                Email = p.Email,
                DisplayName = p.DisplayName,
                PictureUrl = p.PictureUrl,
                LinkedAt = p.LinkedAt,
                LastUsedAt = p.LastUsedAt
            };
        }).ToList();
    }

    private static Guid? EnterpriseId(string provider) =>
        provider.Split(':') is ["Federation" or "Organization", var key] && Guid.TryParseExact(key, "N", out var id) ? id : null;

    public async Task<IReadOnlyList<UserApplicationDto>> GetApplicationsAsync(Guid userId, CancellationToken ct = default)
    {
        var direct = await _db.UserApplicationAccesses.AsNoTracking()
            .Where(access => access.UserId == userId && access.IsActive && access.ApplicationSystem.IsActive)
            .Select(access => new { access.ApplicationSystemId, access.CreatedAt })
            .ToListAsync(ct);
        var viaGroups = await _db.UserGroupMemberships.AsNoTracking()
            .Where(membership => membership.UserId == userId && membership.Group.IsActive)
            .SelectMany(membership => membership.Group.ApplicationAssignments
                .Where(assignment => assignment.ApplicationSystem.IsActive)
                .Select(assignment => new { assignment.ApplicationSystemId, Group = membership.Group.Name }))
            .ToListAsync(ct);
        var ids = direct.Select(item => item.ApplicationSystemId).Concat(viaGroups.Select(item => item.ApplicationSystemId)).Distinct().ToList();
        if (ids.Count == 0)
            return [];
        var applications = await _db.ApplicationSystems.AsNoTracking()
            .Where(application => ids.Contains(application.Id))
            .Select(application => new
            {
                application.Id, application.Code, application.Name, application.Description,
                DisplayName = application.BrandingSettings != null ? application.BrandingSettings.DisplayName : null,
                LogoUrl = ExternalApplications.ShownLogo(application, application.BrandingSettings),
                SupportUrl = application.BrandingSettings != null ? application.BrandingSettings.SupportUrl : null
            })
            .ToListAsync(ct);
        var launchable = await _db.SamlServiceProviders.AsNoTracking()
            .Where(provider => ids.Contains(provider.ApplicationSystemId) && provider.IsActive && provider.AllowIdpInitiated)
            .OrderBy(provider => provider.Name)
            .Select(provider => new { provider.ApplicationSystemId, provider.Id })
            .ToListAsync(ct);
        return applications
            .Select(application => new UserApplicationDto
            {
                Code = application.Code,
                Name = string.IsNullOrWhiteSpace(application.DisplayName) ? application.Name : application.DisplayName,
                Description = application.Description,
                LogoUrl = application.LogoUrl,
                SupportUrl = application.SupportUrl,
                GrantedAt = direct.Where(item => item.ApplicationSystemId == application.Id).Select(item => (DateTime?)item.CreatedAt).Min(),
                Groups = viaGroups.Where(item => item.ApplicationSystemId == application.Id).Select(item => item.Group).Distinct().Order().ToList(),
                LaunchUrl = launchable.FirstOrDefault(provider => provider.ApplicationSystemId == application.Id) is { } provider
                    ? $"/saml/idp/sso/initiate/{provider.Id}"
                    : null
            })
            .OrderBy(application => application.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public async Task<OperationResult> UnlinkExternalProviderAsync(Guid userId, Guid providerId, CancellationToken ct = default)
    {
        var user = await _userManager.FindByIdAsync(userId.ToString());
        if (user is null)
            return OperationResult.Failure("USER_NOT_FOUND", "User not found.");

        var provider = await _db.ExternalIdentityProviders
            .FirstOrDefaultAsync(p => p.Id == providerId && p.UserId == userId && p.IsActive, ct);

        if (provider is null)
            return OperationResult.Failure("PROVIDER_NOT_FOUND", "External provider not found.");

        // That of an organization opens its applications, and not the account: it does not stand in for one that does.
        var isOfOrganization = provider.Provider.StartsWith(OrganizationSignOnIdentities.ProviderPrefix, StringComparison.Ordinal);
        var hasAnother = await _db.ExternalIdentityProviders
            .AnyAsync(p => p.UserId == userId && p.IsActive && p.Id != providerId && (isOfOrganization || !p.Provider.StartsWith(OrganizationSignOnIdentities.ProviderPrefix)), ct);

        if (!user.HasLocalPassword && !hasAnother)
            return OperationResult.Failure("CANNOT_UNLINK_LAST_PROVIDER", "Cannot unlink the only login method. Set a password first.");

        provider.IsActive = false;
        await _db.SaveChangesAsync(ct);

        await _auditService.LogAsync("UNLINK_PROVIDER", userId: userId, entityId: provider.Provider, ct: ct);
        return OperationResult.Success();
    }

    public async Task<OperationResult> RequestEmailChangeAsync(Guid userId, RequestEmailChangeRequest request, CancellationToken ct = default)
    {
        var user = await _userManager.FindByIdAsync(userId.ToString());
        if (user is null)
            return OperationResult.Failure("USER_NOT_FOUND", "User not found.");

        // The link that is sent works as long as these credentials, so they must be those of whoever asks.
        if (!_credentials.AreThoseOf(user))
            return OperationResult.Failure(LastingCredentials.ChangedCode, LastingCredentials.ChangedMessage);

        var newEmail = request.NewEmail.Trim().ToLowerInvariant();

        if (string.Equals(user.Email, newEmail, StringComparison.OrdinalIgnoreCase))
            return OperationResult.Failure("SAME_EMAIL", "New email is the same as the current email.");

        var existing = await _userManager.FindByEmailAsync(newEmail);
        if (existing is not null)
            return OperationResult.Failure("EMAIL_TAKEN", "This email is already in use.");

        var token = await _userManager.GenerateChangeEmailTokenAsync(user, newEmail);
        // The confirmation needs the account as well as the new address and token, and the
        // link may be opened in a browser that is not signed in.
        var actionUrl = QueryHelpers.AddQueryString(_actionLinkService.GetActionUrl(ActionLinkPurpose.EmailChange), "userId", user.Id.ToString());
        await _emailService.SendEmailChangeConfirmationAsync(newEmail, user.FullName, token, actionUrl, ct);
        await _emailService.SendSecurityNoticeAsync(user.Email!, user.FullName, "Alguien pidió cambiar tu correo",
            "Alguien pidió cambiar el correo de tu cuenta. Seguirá siendo este hasta que se confirme desde el nuevo.", ct);

        await _auditService.LogAsync("REQUEST_EMAIL_CHANGE", userId: userId, ct: ct);
        return OperationResult.Success();
    }

    public async Task<OperationResult> ConfirmEmailChangeAsync(ConfirmEmailChangeRequest request, CancellationToken ct = default)
    {
        var invalidLink = OperationResult.Failure("EMAIL_CHANGE_FAILED", "The confirmation link is invalid or expired.");
        var user = await _userManager.FindByIdAsync(request.UserId.ToString());
        // First of all: nobody without the link learns anything of the account, nor whether there is one.
        if (user is not { IsActive: true } || !await _userManager.VerifyUserTokenAsync(
            user, _userManager.Options.Tokens.ChangeEmailTokenProvider, UserManager<ApplicationUser>.GetChangeEmailTokenPurpose(request.NewEmail), request.Token))
            return invalidLink;

        // The link proves the inbox, and somebody else may have asked for it to be the one of their account.
        if (!_credentials.AreInOpenSessionOf(user))
        {
            if (!user.HasLocalPassword || user.PasswordHash is null || string.IsNullOrEmpty(request.Password))
                return AddressProofs.ProofRequired("Prove that the account is yours with its password or its open session.");
            // It counts the failures: this inbox is not the one of the account yet.
            var check = await CheckPasswordAsync(user, request.Password, "INVALID_PASSWORD", ct);
            if (!check.IsSuccess)
                return check;
        }

        var previousEmail = user.Email;
        var isChanged = await _credentials.TryWriteAsync(user, async () =>
        {
            // The account is held, so what others wrote since it was read is not in the way.
            await _db.Entry(user).ReloadAsync(ct);
            if (!(await _userManager.ChangeEmailAsync(user, request.NewEmail, request.Token)).Succeeded)
                return false;
            // Keep UserName in sync with Email
            user.UserName = request.NewEmail;
            user.UpdatedAt = _dateTimeProvider.UtcNow;
            return (await _userManager.UpdateAsync(user)).Succeeded;
        }, ct);
        if (!isChanged)
            return invalidLink;

        await _auditService.LogAsync("CONFIRM_EMAIL_CHANGE", userId: user.Id, ct: ct);
        if (!string.IsNullOrWhiteSpace(previousEmail))
            await _emailService.SendSecurityNoticeAsync(previousEmail, user.FullName, "El correo de tu cuenta cambió",
                "Tu cuenta usa ahora otro correo, y este ya no sirve para entrar. Si no lo pediste y no puedes entrar, avisa cuanto antes a quien administra la aplicación que usas.", ct);
        return OperationResult.Success();
    }

    public Task<OperationResult> DeleteAccountAsync(Guid userId, DeleteAccountRequest request, CancellationToken ct = default) =>
        _db.RunRetriableAsync(() => DeleteAccountCoreAsync(userId, request, ct));

    private async Task<OperationResult> DeleteAccountCoreAsync(Guid userId, DeleteAccountRequest request, CancellationToken ct)
    {
        if (!request.ConfirmDeletion)
            return OperationResult.Failure("DELETION_NOT_CONFIRMED", "Account deletion must be explicitly confirmed.");

        var user = await _userManager.FindByIdAsync(userId.ToString());
        if (user is null)
            return OperationResult.Failure("USER_NOT_FOUND", "User not found.");

        if (user.HasLocalPassword)
        {
            if (string.IsNullOrWhiteSpace(request.Password))
                return OperationResult.Failure("PASSWORD_REQUIRED", "Password is required to delete an account with local login.");

            var check = await CheckPasswordAsync(user, request.Password, "INVALID_PASSWORD", ct);
            if (!check.IsSuccess)
                return check;
        }

        var organizationIds = await OrganizationMemberships.OrganizationIdsAsync(_db, userId, ct);
        var applicationIds = await ExternalApplicationDepartures.ApplicationIdsAsync(_db, userId, ct);
        await using var transaction = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null;
        await SuperAdminInvariantLock.AcquireAsync(_db, ct);
        var memberships = await OrganizationMemberships.LockAsync(_db, userId, organizationIds, ct);
        var accesses = await ExternalApplicationDepartures.LockAsync(_db, userId, applicationIds, ct);
        if (await _access.IsLastEffectiveSuperAdminAsync(userId, ct))
            return OperationResult.Failure("LAST_SUPER_ADMIN", "The last effective SuperAdmin cannot be deleted.");

        var solelyAdministered = new List<string>();
        // Somebody the panel was withdrawn from manages nothing any more: they could neither appoint another nor close it.
        var canOpenPanel = !await OrganizationMemberships.WithdrawnFromPanel(_db).AnyAsync(access => access.UserId == userId, ct);
        foreach (var membership in memberships.Where(member => canOpenPanel &&
            member.Role == OrganizationMemberRole.Administrator && member.Organization.Status == OrganizationStatus.Active))
        {
            if (!await OrganizationMemberships.HasAnotherActiveAdministratorAsync(_db, membership.OrganizationId, userId, ct))
                solelyAdministered.Add(membership.Organization.Name);
        }
        if (solelyAdministered.Count > 0)
            return OperationResult.Failure("SOLE_ORGANIZATION_ADMINISTRATOR",
                "You are the only administrator of an organization. Appoint another or close it first.", solelyAdministered);

        var now = _dateTimeProvider.UtcNow;

        await _refreshTokenService.RevokeAllForUserAsync(userId, ct);

        user.DeletedAt = now;
        user.IsActive = false;
        user.UpdatedAt = now;
        user.FullName = "Deleted User";
        user.PictureUrl = null;
        user.PhoneNumber = null;

        var anonymizedEmail = $"deleted_{userId:N}@deleted.invalid";
        user.Email = anonymizedEmail;
        user.NormalizedEmail = anonymizedEmail.ToUpperInvariant();
        user.UserName = anonymizedEmail;
        user.NormalizedUserName = anonymizedEmail.ToUpperInvariant();

        var updated = await _userManager.UpdateAsync(user);
        if (!updated.Succeeded)
            return OperationResult.Failure("DELETE_ACCOUNT_FAILED", string.Join(", ", updated.Errors.Select(error => error.Description)));
        await DeletedAccount.ForgetLinkedIdentitiesAsync(_db, user, ct);
        // As when an administrator deletes the account: a deleted user owns nothing and asks for nothing.
        _db.ApplicationOwners.RemoveRange(await _db.ApplicationOwners.Where(owner => owner.UserId == userId).ToListAsync(ct));
        foreach (var pending in await _db.AccessRequests.Where(item => item.UserId == userId && item.Status == AccessRequestStatus.Pending).ToListAsync(ct))
        {
            pending.Status = AccessRequestStatus.Cancelled;
            pending.DecidedAt = now;
            pending.DecisionComment = "The account was deleted.";
        }
        foreach (var membership in memberships)
            OrganizationMemberships.Remove(_db, membership, userId, now);
        ExternalApplicationDepartures.Record(_db, accesses, now);
        await _db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

        await _auditService.LogAsync("DELETE_ACCOUNT", userId: userId, ct: ct);
        return OperationResult.Success();
    }

    public async Task<IReadOnlyList<TrustedDeviceDto>> GetTrustedDevicesAsync(Guid userId, CancellationToken ct = default)
    {
        return await _db.UserTrustedDevices
            .AsNoTracking()
            .Where(d => d.UserId == userId && d.ExpiresAt > _dateTimeProvider.UtcNow)
            .OrderByDescending(d => d.LastUsedAt ?? d.CreatedAt)
            .Select(d => new TrustedDeviceDto
            {
                Id = d.Id,
                DeviceName = d.DeviceName,
                CreatedAt = d.CreatedAt,
                ExpiresAt = d.ExpiresAt,
                LastUsedAt = d.LastUsedAt
            })
            .ToListAsync(ct);
    }

    public async Task<OperationResult> RevokeTrustedDeviceAsync(Guid userId, Guid deviceId, CancellationToken ct = default)
    {
        var device = await _db.UserTrustedDevices.FirstOrDefaultAsync(d => d.Id == deviceId && d.UserId == userId, ct);
        if (device is null)
            return OperationResult.Failure("TRUSTED_DEVICE_NOT_FOUND", "Trusted device not found.");

        _db.UserTrustedDevices.Remove(device);
        await _db.SaveChangesAsync(ct);
        await _auditService.LogAsync("TRUSTED_DEVICE_REVOKED", userId: userId, entityId: deviceId.ToString(), ct: ct);

        return OperationResult.Success();
    }

    public async Task<OperationResult> RevokeAllTrustedDevicesAsync(Guid userId, CancellationToken ct = default)
    {
        var devices = await _db.UserTrustedDevices.Where(d => d.UserId == userId).ToListAsync(ct);
        if (devices.Count == 0)
            return OperationResult.Success();

        _db.UserTrustedDevices.RemoveRange(devices);
        await _db.SaveChangesAsync(ct);
        await _auditService.LogAsync("TRUSTED_DEVICES_REVOKED", userId: userId, ct: ct);

        return OperationResult.Success();
    }
}

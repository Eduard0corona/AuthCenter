using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services;

public sealed class ExternalIdentityLinkService : IExternalIdentityLinkService
{
    private readonly AuthCenterDbContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IGoogleAuthService _google;
    private readonly IMicrosoftAuthService _microsoft;
    private readonly IGitHubAuthService _gitHub;
    private readonly IAppleAuthService _apple;
    private readonly IDateTimeProvider _clock;
    private readonly IAuditService _audit;
    private readonly LastingCredentials _credentials;

    public ExternalIdentityLinkService(
        AuthCenterDbContext db,
        UserManager<ApplicationUser> userManager,
        IGoogleAuthService google,
        IMicrosoftAuthService microsoft,
        IGitHubAuthService gitHub,
        IAppleAuthService apple,
        IDateTimeProvider clock,
        IAuditService audit,
        LastingCredentials credentials)
    {
        _db = db;
        _userManager = userManager;
        _google = google;
        _microsoft = microsoft;
        _gitHub = gitHub;
        _apple = apple;
        _clock = clock;
        _audit = audit;
        _credentials = credentials;
    }

    public async Task<OperationResult> LinkAsync(
        Guid userId,
        LinkExternalProviderRequest request,
        CancellationToken ct = default)
    {
        var user = await _userManager.FindByIdAsync(userId.ToString());
        if (user is null || !user.IsActive || user.DeletedAt is not null)
            return OperationResult.Failure("USER_INACTIVE", "User account is inactive.");

        var providerKey = request.Provider.Trim().ToLowerInvariant();
        var provider = providerKey switch
        {
            "google" => DomainConstants.Providers.Google,
            "microsoft" => DomainConstants.Providers.Microsoft,
            "github" => DomainConstants.Providers.GitHub,
            "apple" => DomainConstants.Providers.Apple,
            _ => request.Provider.Trim()
        };
        var payload = await ValidateAsync(providerKey, request.Credential, ct);
        if (payload is null || string.IsNullOrWhiteSpace(payload.Email))
            return OperationResult.Failure("INVALID_EXTERNAL_CREDENTIAL", "External provider credential is invalid.");

        if (!string.Equals(payload.Email, user.Email, StringComparison.OrdinalIgnoreCase))
            return OperationResult.Failure("EXTERNAL_EMAIL_MISMATCH", "External provider email must match the current account.");

        var isInUse = false;
        var linked = await _credentials.TryWriteAsync(user, async () =>
        {
            var now = _clock.UtcNow;
            var identity = await _db.ExternalIdentityProviders
                .FirstOrDefaultAsync(item => item.Provider == provider && item.ProviderUserId == payload.Subject, ct);
            isInUse = identity is not null && identity.UserId != userId;
            if (isInUse)
                return false;
            if (identity is null)
            {
                identity = new ExternalIdentityProvider { Id = Guid.NewGuid(), UserId = userId, Provider = provider, ProviderUserId = payload.Subject, LinkedAt = now };
                _db.ExternalIdentityProviders.Add(identity);
            }
            identity.IsActive = true;
            identity.Email = payload.Email;
            identity.DisplayName = payload.Name;
            identity.PictureUrl = payload.PictureUrl;
            identity.LastUsedAt = now;
            await _db.SaveChangesAsync(ct);
            return true;
        }, ct);
        if (isInUse)
            return OperationResult.Failure("EXTERNAL_IDENTITY_IN_USE", "External identity is already linked to another account.");
        if (!linked)
            return OperationResult.Failure(LastingCredentials.ChangedCode, LastingCredentials.ChangedMessage);
        await _audit.LogAsync("LINK_PROVIDER", userId: userId, entityId: provider, ct: ct);
        return OperationResult.Success();
    }

    private async Task<ExternalTokenPayload?> ValidateAsync(
        string provider,
        string credential,
        CancellationToken ct)
    {
        if (provider == DomainConstants.Providers.Google.ToLowerInvariant())
        {
            var googlePayload = await _google.ValidateIdTokenAsync(credential, ct);
            return googlePayload is null
                ? null
                : new ExternalTokenPayload
                {
                    Subject = googlePayload.Subject,
                    Email = googlePayload.Email,
                    Name = googlePayload.Name,
                    PictureUrl = googlePayload.PictureUrl
                };
        }

        if (provider == DomainConstants.Providers.Microsoft.ToLowerInvariant())
            return await _microsoft.ValidateIdTokenAsync(credential, ct);
        if (provider == DomainConstants.Providers.GitHub.ToLowerInvariant())
            return await _gitHub.GetUserFromAccessTokenAsync(credential, ct);
        if (provider == DomainConstants.Providers.Apple.ToLowerInvariant())
            return await _apple.ValidateIdTokenAsync(credential, ct);

        return null;
    }
}

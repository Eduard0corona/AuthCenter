using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Responses.Auth;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services;

public sealed class AuthenticationSessionIssuer : IAuthenticationSessionIssuer
{
    private readonly IRoleService _roles;
    private readonly ITokenService _tokens;
    private readonly IRefreshTokenService _refreshTokens;
    private readonly IApplicationJoinService _joins;
    private readonly AuthCenterDbContext _db;
    private readonly ExternalApplicationEntry _entry;
    private readonly SignInChannel _channel;
    private readonly IAuditService _audit;

    public AuthenticationSessionIssuer(
        IRoleService roles,
        ITokenService tokens,
        IRefreshTokenService refreshTokens,
        IApplicationJoinService joins,
        AuthCenterDbContext db,
        ExternalApplicationEntry entry,
        SignInChannel channel,
        IAuditService audit)
    {
        _roles = roles;
        _tokens = tokens;
        _refreshTokens = refreshTokens;
        _joins = joins;
        _db = db;
        _entry = entry;
        _channel = channel;
        _audit = audit;
    }

    public async Task<OperationResult<AuthResponse>> IssueAsync(
        ApplicationUser user,
        Guid applicationSystemId,
        string applicationCode,
        string? ipAddress,
        string? userAgent,
        string? deviceToken = null,
        AuthenticationContext? authentication = null,
        CancellationToken ct = default)
    {
        // Whatever the steps before decided: a session of an organization's application only exists
        // behind the hosted login's cookie, never as tokens, not even for somebody with access.
        if (!_channel.IsHostedLogin && await _db.ApplicationSystems.AnyAsync(application => application.Id == applicationSystemId && application.OrganizationId != null, ct))
            return AccessDenied();

        // Nor does one that an organization's provider opens exist for anything that is not that organization's.
        if (authentication?.OrganizationId is { } opener && !await _db.ApplicationSystems.AnyAsync(application => application.Id == applicationSystemId && application.OrganizationId == opener, ct))
            return AccessDenied();

        // The only place that turns an accepted offer into access: every step the sign-in requires is
        // behind. It may grant nothing (the person can no longer join), and then there is no session.
        await _joins.CompleteAsync(user.Id, applicationSystemId, ct);
        var signIn = await _entry.CheckSignInAsync(user.Id, applicationSystemId, ct, authentication?.OrganizationId);
        if (!signIn.IsAllowed)
            return AccessDenied();

        // Without access the session only says who the person is. The application labels it, as
        // FirstPartySessionCheck needs, but what they may have there does not count yet.
        var applications = new List<string> { applicationCode };
        var roles = signIn.HasAccess ? await _roles.GetRoleNamesForUserAsync(user.Id, applicationSystemId, ct) : [];
        var permissions = signIn.HasAccess ? await _roles.GetPermissionCodesForUserAsync(user.Id, applicationSystemId, ct) : [];
        var (rawRefresh, refreshHash) = _tokens.GenerateRefreshToken();
        var refreshToken = await _refreshTokens.CreateAsync(
            user.Id, applicationCode, refreshHash, ipAddress, userAgent, authentication ?? AuthenticationContext.Password, ct);
        if (!await StillHasTheCredentialsAsync(user, refreshToken, applicationSystemId, applicationCode, ipAddress, userAgent, ct))
            return OperationResult<AuthResponse>.Failure("INVALID_CREDENTIALS", "Invalid email or password.");
        var accessToken = _tokens.GenerateAccessToken(user, roles, permissions, applications, refreshToken.Id);

        return OperationResult<AuthResponse>.Success(new AuthResponse
        {
            AccessToken = accessToken,
            RefreshToken = rawRefresh,
            ExpiresIn = _tokens.AccessTokenExpiryMinutes * 60,
            DeviceToken = deviceToken,
            User = new AuthenticatedUserDto
            {
                Id = user.Id,
                FullName = user.FullName,
                Email = user.Email!,
                PictureUrl = user.PictureUrl,
                Applications = applications,
                Roles = roles.ToList(),
                Permissions = permissions.ToList()
            }
        });
    }

    /// <summary>
    /// Whether the credential that this sign-in proved was still good when its session was written; if not,
    /// ends the session. <paramref name="user"/> has the stamp of when it was proved. Whoever changes the
    /// credentials ends the sessions that they find, and one written behind them finds the new stamp here.
    /// </summary>
    private async Task<bool> StillHasTheCredentialsAsync(ApplicationUser user, RefreshToken session, Guid applicationSystemId, string applicationCode, string? ipAddress, string? userAgent, CancellationToken ct)
    {
        var stored = await _db.Users.AsNoTracking().Where(item => item.Id == user.Id).Select(item => item.SecurityStamp).SingleOrDefaultAsync(ct);
        if (stored == user.SecurityStamp)
            return true;
        try
        {
            await _refreshTokens.RevokeAsync(session, null, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // It was ended already.
            _db.Entry(session).State = EntityState.Detached;
        }
        await _audit.LogAsync("LOGIN_FAILED", user.Id, applicationCode, null, null, ipAddress, userAgent, new { reason = "CredentialsChanged" }, ct,
            await OrganizationActivity.ThatSeesFailuresOfAsync(_db, applicationSystemId, user.Id, ct));
        return false;
    }

    private static OperationResult<AuthResponse> AccessDenied() =>
        OperationResult<AuthResponse>.Failure("ACCESS_DENIED", "You do not have access to this application.");
}

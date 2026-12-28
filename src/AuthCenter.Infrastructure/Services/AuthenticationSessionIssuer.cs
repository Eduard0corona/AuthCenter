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
    private readonly IUserAccessService _access;
    private readonly AuthCenterDbContext _db;
    private readonly ExternalApplicationEntry _entry;
    private readonly SignInChannel _channel;

    public AuthenticationSessionIssuer(
        IRoleService roles,
        ITokenService tokens,
        IRefreshTokenService refreshTokens,
        IApplicationJoinService joins,
        IUserAccessService access,
        AuthCenterDbContext db,
        ExternalApplicationEntry entry,
        SignInChannel channel)
    {
        _roles = roles;
        _tokens = tokens;
        _refreshTokens = refreshTokens;
        _joins = joins;
        _access = access;
        _db = db;
        _entry = entry;
        _channel = channel;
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

        // The only place that turns an accepted offer into access: every step the sign-in requires is
        // behind. It may grant nothing (the person can no longer join), and then there is no session.
        await _joins.CompleteAsync(user.Id, applicationSystemId, ct);
        var hasAccess = await _access.HasActiveAccessAsync(user.Id, applicationSystemId, ct);
        if (!hasAccess && !(await _entry.CheckAsync(user.Id, applicationSystemId, ct)).AllowsSignIn())
            return AccessDenied();

        // Without access the session only says who the person is. The application labels it, as
        // FirstPartySessionCheck needs, but what they may have there does not count yet.
        var applications = new List<string> { applicationCode };
        var roles = hasAccess ? await _roles.GetRoleNamesForUserAsync(user.Id, applicationSystemId, ct) : [];
        var permissions = hasAccess ? await _roles.GetPermissionCodesForUserAsync(user.Id, applicationSystemId, ct) : [];
        var (rawRefresh, refreshHash) = _tokens.GenerateRefreshToken();
        var refreshToken = await _refreshTokens.CreateAsync(
            user.Id, applicationCode, refreshHash, ipAddress, userAgent, authentication ?? AuthenticationContext.Password, ct);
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

    private static OperationResult<AuthResponse> AccessDenied() =>
        OperationResult<AuthResponse>.Failure("ACCESS_DENIED", "You do not have access to this application.");
}

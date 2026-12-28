using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Responses.Auth;
using AuthCenter.Domain.Entities;

namespace AuthCenter.Infrastructure.Services;

public sealed class AuthenticationSessionIssuer : IAuthenticationSessionIssuer
{
    private readonly IRoleService _roles;
    private readonly ITokenService _tokens;
    private readonly IRefreshTokenService _refreshTokens;
    private readonly IApplicationJoinService _joins;
    private readonly IUserAccessService _access;

    public AuthenticationSessionIssuer(
        IRoleService roles,
        ITokenService tokens,
        IRefreshTokenService refreshTokens,
        IApplicationJoinService joins,
        IUserAccessService access)
    {
        _roles = roles;
        _tokens = tokens;
        _refreshTokens = refreshTokens;
        _joins = joins;
        _access = access;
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
        // The only place that turns an accepted offer into access: every step the sign-in requires is
        // behind. It may grant nothing (the person can no longer join), and then there is no session.
        await _joins.CompleteAsync(user.Id, applicationSystemId, ct);
        if (!await _access.HasActiveAccessAsync(user.Id, applicationSystemId, ct))
            return OperationResult<AuthResponse>.Failure("ACCESS_DENIED", "You do not have access to this application.");

        var applications = new List<string> { applicationCode };
        var roles = await _roles.GetRoleNamesForUserAsync(user.Id, applicationSystemId, ct);
        var permissions = await _roles.GetPermissionCodesForUserAsync(user.Id, applicationSystemId, ct);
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
}

using System.Security.Claims;
using AuthCenter.Domain.Constants;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Api.Authorization;

/// <summary>
/// Decides whether a first-party credential (the hosted-login cookie or a first-party access token)
/// still stands for its session. A browser keeps one session, and its sid, while the person signs in
/// to one application after another, but each credential carries the application, roles and permissions
/// of the sign-in that issued it. Withdrawing access ends the sessions last used for that application,
/// so a credential from before the session's latest sign-in must not outlive that sign-in: nothing
/// would end it when the access it describes is withdrawn.
/// A session opened by an organization's identity provider stands for nobody except where an endpoint
/// says that it admits one (<see cref="AllowsOrganizationSessionAttribute"/>).
/// </summary>
public static class FirstPartySessionCheck
{
    public static async Task<bool> IsCurrentAsync(HttpContext http, ClaimsPrincipal? principal, DateTimeOffset? issuedAt)
    {
        if (principal is null || SessionClaims.UserId(principal) is not { } userId || SessionClaims.SessionId(principal) is not { } sessionId)
            return false;

        var db = http.RequestServices.GetRequiredService<AuthCenterDbContext>();
        var now = DateTime.UtcNow;
        var session = await db.RefreshTokens.AsNoTracking()
            .Where(token => token.Id == sessionId && token.UserId == userId && token.RevokedAt == null &&
                token.ExpiresAt > now && token.User.IsActive)
            .Select(token => new { token.ApplicationCode, AuthenticatedAt = token.AuthenticatedAt ?? token.CreatedAt, token.User.SecurityStamp, token.OrganizationId })
            .FirstOrDefaultAsync(http.RequestAborted);

        // The application tells apart sign-ins of the same second, the precision of an issue time; the
        // time tells apart two sign-ins to the same application with another one between them.
        var isCurrent = session is not null &&
            (session.OrganizationId is null || http.GetEndpoint()?.Metadata.GetMetadata<AllowsOrganizationSessionAttribute>() is not null) &&
            principal.HasClaim(DomainConstants.Claims.Applications, session.ApplicationCode) &&
            issuedAt?.ToUnixTimeSeconds() >= new DateTimeOffset(session.AuthenticatedAt).ToUnixTimeSeconds();
        if (isCurrent)
            http.RequestServices.GetRequiredService<OpenSession>().Set(userId, session!.SecurityStamp, session.OrganizationId);
        return isCurrent;
    }
}

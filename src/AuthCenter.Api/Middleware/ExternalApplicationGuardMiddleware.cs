using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;

namespace AuthCenter.Api.Middleware;

/// <summary>
/// The applications of an organization are read-only for the administration API and SCIM: only the
/// organization changes them, from its own panel. It runs after routing, to know the endpoint.
/// </summary>
public sealed class ExternalApplicationGuardMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var isAdministrative = context.GetEndpoint()?.Metadata.GetOrderedMetadata<IAuthorizeData>()
            .Any(item => item.Policy?.StartsWith("AUTHCENTER_", StringComparison.Ordinal) == true) == true;
        if (!isAdministrative && !context.Request.Path.StartsWithSegments("/scim"))
        {
            await next(context);
            return;
        }
        using (ExternalApplicationWriteGuard.Enforce())
            await next(context);
    }
}

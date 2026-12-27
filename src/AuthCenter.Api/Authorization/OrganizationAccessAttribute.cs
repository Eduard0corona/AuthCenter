using AuthCenter.Api.Extensions;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Domain.Constants;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace AuthCenter.Api.Authorization;

/// <summary>
/// The one place that authorizes an organization route: the caller's session belongs to the panel
/// and, from <see cref="OrganizationAccessLevel.Member"/> on, the caller belongs to the organization
/// in <c>{organizationId}</c>. It runs before the request is bound, so someone else's organization
/// answers as one that does not exist whatever the request says.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class OrganizationAccessAttribute(OrganizationAccessLevel level) : Attribute, IAsyncAuthorizationFilter
{
    public const string RouteParameter = "organizationId";

    public OrganizationAccessLevel Level { get; } = level;

    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var http = context.HttpContext;
        if (http.User.Identity?.IsAuthenticated != true || SessionClaims.UserId(http.User) is not { } userId)
        {
            context.Result = new UnauthorizedResult();
            return;
        }
        if (!http.User.HasClaim(DomainConstants.Claims.Applications, DomainConstants.SystemCodes.Organizations))
        {
            context.Result = OrganizationResponses.Failure("ORGANIZATION_SIGN_IN_REQUIRED", "Sign in to the organizations panel to do this.");
            return;
        }
        if (Level == OrganizationAccessLevel.PanelSession)
            return;

        if (!Guid.TryParse(http.GetRouteValue(RouteParameter) as string, out var organizationId))
            throw new InvalidOperationException($"{context.ActionDescriptor.DisplayName} needs {{{RouteParameter}:guid}} in its route.");
        var access = await http.RequestServices.GetRequiredService<IOrganizationAccessService>()
            .CheckAsync(organizationId, userId, Level, isChange: !HttpMethods.IsGet(http.Request.Method), http.RequestAborted);
        if (access.IsSuccess)
            http.Items[typeof(OrganizationAccess)] = access.Data;
        else
            context.Result = OrganizationResponses.Failure(access.ErrorCode, access.Message);
    }
}

public static class OrganizationAccessHttpContextExtensions
{
    /// <summary>What <see cref="OrganizationAccessAttribute"/> let through.</summary>
    public static OrganizationAccess GetOrganizationAccess(this HttpContext context) =>
        context.Items[typeof(OrganizationAccess)] as OrganizationAccess
        ?? throw new InvalidOperationException("The route does not declare access to an organization.");
}

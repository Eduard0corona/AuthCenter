using AuthCenter.Api.Authorization;
using AuthCenter.Api.Extensions;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Responses;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AuthCenter.Api.Controllers;

/// <summary>What happened in an organization, for its panel. See <see cref="OrganizationsController"/>.</summary>
[ApiController]
[Authorize]
[Route("api/organizations/{organizationId:guid}/activity")]
public sealed class OrganizationActivityController(IOrganizationActivityService activity) : ControllerBase
{
    [EnableRateLimiting(RateLimitingExtensions.OrganizationActivity)]
    [HttpGet]
    [OrganizationAccess(OrganizationAccessLevel.Member)]
    public async Task<IActionResult> Get([FromQuery] Guid? applicationId, [FromQuery] string? before, CancellationToken ct) =>
        await activity.GetAsync(HttpContext.GetOrganizationAccess(), applicationId, before, ct) is { } found
            ? Ok(ApiResponse<object>.Ok(found))
            : OrganizationResponses.Failure("APPLICATION_NOT_FOUND", "Application not found in this organization.");
}

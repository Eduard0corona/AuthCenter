using AuthCenter.Api.Authorization;
using AuthCenter.Api.Extensions;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AuthCenter.Api.Controllers;

/// <summary>The people of an organization's application and their roles in it, for its panel. See <see cref="OrganizationsController"/>.</summary>
[ApiController]
[Authorize]
[Route("api/organizations/{organizationId:guid}/applications/{applicationId:guid}")]
public sealed class OrganizationPeopleController(IOrganizationPeopleService people) : ControllerBase
{
    [HttpGet("people")]
    [OrganizationAccess(OrganizationAccessLevel.Member)]
    public async Task<IActionResult> Get(Guid applicationId, [FromQuery] string? search, [FromQuery] int page, CancellationToken ct) =>
        Shown(await people.GetAsync(HttpContext.GetOrganizationAccess(), applicationId, search, page, ct));

    [HttpGet("people/{userId:guid}")]
    [OrganizationAccess(OrganizationAccessLevel.Member)]
    public async Task<IActionResult> GetPerson(Guid applicationId, Guid userId, CancellationToken ct)
    {
        var result = await people.GetPersonAsync(HttpContext.GetOrganizationAccess(), applicationId, userId, ct);
        return result.IsSuccess ? Ok(ApiResponse<object>.Ok(result.Data!)) : OrganizationResponses.Failure(result.ErrorCode, result.Message);
    }

    [EnableRateLimiting(RateLimitingExtensions.OrganizationPeopleChange)]
    [HttpDelete("people/{userId:guid}")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> Remove(Guid applicationId, Guid userId, CancellationToken ct)
    {
        var result = await people.RemoveAsync(HttpContext.GetOrganizationAccess(), applicationId, userId, ct);
        return result.IsSuccess ? Ok(ApiResponse.Ok()) : OrganizationResponses.Failure(result.ErrorCode, result.Message);
    }

    [EnableRateLimiting(RateLimitingExtensions.OrganizationPeopleChange)]
    [HttpPut("people/{userId:guid}/roles")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> SetRoles(Guid applicationId, Guid userId, [FromBody] SetPersonRolesRequest request, CancellationToken ct)
    {
        var result = await people.SetRolesAsync(HttpContext.GetOrganizationAccess(), applicationId, userId, request, ct);
        return result.IsSuccess ? Ok(ApiResponse<object>.Ok(result.Data!)) : OrganizationResponses.Failure(result.ErrorCode, result.Message);
    }

    [HttpGet("roles")]
    [OrganizationAccess(OrganizationAccessLevel.Member)]
    public async Task<IActionResult> GetRoles(Guid applicationId, CancellationToken ct) =>
        Shown(await people.GetRolesAsync(HttpContext.GetOrganizationAccess(), applicationId, ct));

    [EnableRateLimiting(RateLimitingExtensions.OrganizationApplicationChange)]
    [HttpPost("roles")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> CreateRole(Guid applicationId, [FromBody] CreateOrganizationRoleRequest request, CancellationToken ct)
    {
        var access = HttpContext.GetOrganizationAccess();
        var result = await people.CreateRoleAsync(access, applicationId, request, ct);
        return result.IsSuccess
            ? CreatedAtAction(nameof(GetRoles), new { organizationId = access.OrganizationId, applicationId }, ApiResponse<object>.Ok(result.Data!))
            : OrganizationResponses.Failure(result.ErrorCode, result.Message);
    }

    [EnableRateLimiting(RateLimitingExtensions.OrganizationApplicationChange)]
    [HttpDelete("roles/{roleId:guid}")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> DeleteRole(Guid applicationId, Guid roleId, CancellationToken ct)
    {
        var result = await people.DeleteRoleAsync(HttpContext.GetOrganizationAccess(), applicationId, roleId, ct);
        return result.IsSuccess ? Ok(ApiResponse.Ok()) : OrganizationResponses.Failure(result.ErrorCode, result.Message);
    }

    private IActionResult Shown(object? found) => found is null
        ? OrganizationResponses.Failure("APPLICATION_NOT_FOUND", "Application not found in this organization.")
        : Ok(ApiResponse<object>.Ok(found));
}

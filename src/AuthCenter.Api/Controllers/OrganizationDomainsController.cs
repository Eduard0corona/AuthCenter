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

/// <summary>The domains of an organization, for its panel. See <see cref="OrganizationsController"/>.</summary>
[ApiController]
[Authorize]
[Route("api/organizations/{organizationId:guid}/domains")]
public sealed class OrganizationDomainsController(IOrganizationDomainService domains) : ControllerBase
{
    [HttpGet]
    [OrganizationAccess(OrganizationAccessLevel.Member)]
    public async Task<IActionResult> GetAll(CancellationToken ct) =>
        Ok(ApiResponse<object>.Ok(await domains.GetAsync(HttpContext.GetOrganizationAccess(), ct)));

    [EnableRateLimiting(RateLimitingExtensions.OrganizationDomainChange)]
    [HttpPost]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> Add([FromBody] AddOrganizationDomainRequest request, CancellationToken ct)
    {
        var access = HttpContext.GetOrganizationAccess();
        var result = await domains.AddAsync(access, request, ct);
        return result.IsSuccess
            ? CreatedAtAction(nameof(GetAll), new { organizationId = access.OrganizationId }, ApiResponse<object>.Ok(result.Data!))
            : OrganizationResponses.Failure(result.ErrorCode, result.Message);
    }

    [EnableRateLimiting(RateLimitingExtensions.OrganizationDomainChange)]
    [HttpPost("{domainId:guid}/check")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> Check(Guid domainId, CancellationToken ct)
    {
        var result = await domains.CheckAsync(HttpContext.GetOrganizationAccess(), domainId, ct);
        return result.IsSuccess ? Ok(ApiResponse<object>.Ok(result.Data!)) : OrganizationResponses.Failure(result.ErrorCode, result.Message, result.Details);
    }

    [EnableRateLimiting(RateLimitingExtensions.OrganizationDomainChange)]
    [HttpDelete("{domainId:guid}")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> Remove(Guid domainId, CancellationToken ct)
    {
        var result = await domains.RemoveAsync(HttpContext.GetOrganizationAccess(), domainId, ct);
        return result.IsSuccess ? Ok(ApiResponse.Ok()) : OrganizationResponses.Failure(result.ErrorCode, result.Message);
    }
}

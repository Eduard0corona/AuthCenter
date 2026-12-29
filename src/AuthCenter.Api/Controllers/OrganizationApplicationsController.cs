using AuthCenter.Api.Authorization;
using AuthCenter.Api.Extensions;
using AuthCenter.Api.Filters;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AuthCenter.Api.Controllers;

/// <summary>The applications of an organization, for its panel. See <see cref="OrganizationsController"/>.</summary>
[ApiController]
[Authorize]
[Route("api/organizations/{organizationId:guid}/applications")]
public sealed class OrganizationApplicationsController(IOrganizationApplicationService applications, IReauthenticationService reauthentication) : ControllerBase
{
    private const string RotateSecretPurpose = "organization.application.rotate-secret";
    private const string DeactivatePurpose = "organization.application.deactivate";
    private const string PromotePurpose = "organization.application.promote";

    [HttpGet]
    [OrganizationAccess(OrganizationAccessLevel.Member)]
    public async Task<IActionResult> GetAll(CancellationToken ct) =>
        Ok(ApiResponse<object>.Ok(await applications.GetAsync(HttpContext.GetOrganizationAccess(), ct)));

    [HttpGet("{applicationId:guid}")]
    [OrganizationAccess(OrganizationAccessLevel.Member)]
    public async Task<IActionResult> Get(Guid applicationId, CancellationToken ct) =>
        await applications.GetByIdAsync(HttpContext.GetOrganizationAccess(), applicationId, ct) is { } application
            ? Ok(ApiResponse<object>.Ok(application))
            : OrganizationResponses.Failure("APPLICATION_NOT_FOUND", "Application not found in this organization.");

    [Idempotent]
    [EnableRateLimiting(RateLimitingExtensions.OrganizationApplicationCreate)]
    [HttpPost]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> Create([FromBody] CreateOrganizationApplicationRequest request, CancellationToken ct)
    {
        var access = HttpContext.GetOrganizationAccess();
        var result = await applications.CreateAsync(access, request, ct);
        return result.IsSuccess
            ? CreatedAtAction(nameof(Get), new { organizationId = access.OrganizationId, applicationId = result.Data!.Application.Id }, ApiResponse<object>.Ok(result.Data))
            : OrganizationResponses.Failure(result.ErrorCode, result.Message);
    }

    [EnableRateLimiting(RateLimitingExtensions.OrganizationApplicationChange)]
    [HttpPut("{applicationId:guid}")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> Update(Guid applicationId, [FromBody] UpdateOrganizationApplicationRequest request, CancellationToken ct) =>
        Answer(await applications.UpdateAsync(HttpContext.GetOrganizationAccess(), applicationId, request, ct));

    [EnableRateLimiting(RateLimitingExtensions.OrganizationApplicationChange)]
    [HttpPut("{applicationId:guid}/access")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> UpdateAccess(Guid applicationId, [FromBody] UpdateApplicationAccessRequest request, CancellationToken ct) =>
        Answer(await applications.UpdateAccessAsync(HttpContext.GetOrganizationAccess(), applicationId, request, ct));

    [EnableRateLimiting(RateLimitingExtensions.OrganizationApplicationChange)]
    [HttpPut("{applicationId:guid}/appearance")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> UpdateAppearance(Guid applicationId, [FromBody] UpdateApplicationAppearanceRequest request, CancellationToken ct) =>
        Answer(await applications.UpdateAppearanceAsync(HttpContext.GetOrganizationAccess(), applicationId, request, ct));

    [EnableRateLimiting(RateLimitingExtensions.OrganizationApplicationChange)]
    [HttpPut("{applicationId:guid}/connection")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> UpdateConnection(Guid applicationId, [FromBody] UpdateApplicationConnectionRequest request, CancellationToken ct) =>
        Answer(await applications.UpdateConnectionAsync(HttpContext.GetOrganizationAccess(), applicationId, request, ct));

    [EnableRateLimiting(RateLimitingExtensions.OrganizationApplicationChange)]
    [HttpPost("{applicationId:guid}/rotate-secret")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> RotateSecret(Guid applicationId, CancellationToken ct)
    {
        var access = HttpContext.GetOrganizationAccess();
        return await HasProofAsync(access, RotateSecretPurpose, ct)
            ? Answer(await applications.RotateSecretAsync(access, applicationId, ct))
            : OrganizationResponses.ReauthenticationRequired(RotateSecretPurpose);
    }

    [EnableRateLimiting(RateLimitingExtensions.OrganizationApplicationChange)]
    [HttpPost("{applicationId:guid}/activate")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> Activate(Guid applicationId, CancellationToken ct) =>
        Answer(await applications.SetActiveAsync(HttpContext.GetOrganizationAccess(), applicationId, active: true, ct));

    [EnableRateLimiting(RateLimitingExtensions.OrganizationApplicationChange)]
    [HttpPost("{applicationId:guid}/deactivate")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> Deactivate(Guid applicationId, CancellationToken ct)
    {
        var access = HttpContext.GetOrganizationAccess();
        return await HasProofAsync(access, DeactivatePurpose, ct)
            ? Answer(await applications.SetActiveAsync(access, applicationId, active: false, ct))
            : OrganizationResponses.ReauthenticationRequired(DeactivatePurpose);
    }

    [EnableRateLimiting(RateLimitingExtensions.OrganizationApplicationChange)]
    [HttpPost("{applicationId:guid}/promote")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> Promote(Guid applicationId, [FromBody] PromoteApplicationRequest request, CancellationToken ct)
    {
        var access = HttpContext.GetOrganizationAccess();
        return await HasProofAsync(access, PromotePurpose, ct)
            ? Answer(await applications.PromoteAsync(access, applicationId, request, ct))
            : OrganizationResponses.ReauthenticationRequired(PromotePurpose);
    }

    private Task<bool> HasProofAsync(OrganizationAccess access, string purpose, CancellationToken ct) =>
        reauthentication.ConsumeProofAsync(access.UserId, purpose, Request.Headers["X-AuthCenter-Reauthentication"].ToString(), ct);

    private static ObjectResult Answer<T>(OperationResult<T> result) =>
        result.IsSuccess ? new OkObjectResult(ApiResponse<object>.Ok(result.Data!)) : OrganizationResponses.Failure(result.ErrorCode, result.Message, result.Details);
}

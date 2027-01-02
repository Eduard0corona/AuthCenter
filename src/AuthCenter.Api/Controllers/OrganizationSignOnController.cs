using AuthCenter.Api.Authorization;
using AuthCenter.Api.Extensions;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Federation;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AuthCenter.Api.Controllers;

/// <summary>The identity provider of an organization, for its panel. See <see cref="OrganizationsController"/>.</summary>
[ApiController]
[Authorize]
[Route("api/organizations/{organizationId:guid}/sign-on")]
public sealed class OrganizationSignOnController(IOrganizationSignOnService signOn, IReauthenticationService reauthentication) : ControllerBase
{
    private const string ChangePurpose = "organization.sign-on.change";

    [HttpGet]
    [OrganizationAccess(OrganizationAccessLevel.Member)]
    public async Task<IActionResult> Get(CancellationToken ct) =>
        Ok(ApiResponse<object>.Ok(await signOn.GetAsync(HttpContext.GetOrganizationAccess(), ct)));

    [EnableRateLimiting(RateLimitingExtensions.OrganizationSignOnChange)]
    [HttpPut("connection")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public Task<IActionResult> SaveConnection([FromBody] SaveSignOnConnectionRequest request, CancellationToken ct) =>
        ChangeAsync(access => signOn.SaveConnectionAsync(access, request, ct), ct);

    [EnableRateLimiting(RateLimitingExtensions.OrganizationSignOnStop)]
    [HttpDelete("draft")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public Task<IActionResult> DiscardDraft(CancellationToken ct) =>
        ChangeAsync(access => signOn.DiscardDraftAsync(access, ct), ct);

    /// <summary>Where to send this browser to try the provider; what comes of it is only for this browser.</summary>
    [EnableRateLimiting(RateLimitingExtensions.OrganizationSignOnChange)]
    [HttpPost("test")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> StartTest(CancellationToken ct) =>
        Answer(await signOn.StartTestAsync(HttpContext.GetOrganizationAccess(), BrowserBinding.Ensure(HttpContext), ct));

    [EnableRateLimiting(RateLimitingExtensions.OrganizationSignOnChange)]
    [HttpPost("test/complete")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> CompleteTest([FromBody] FederationResultRequest request, CancellationToken ct) =>
        Answer(await signOn.CompleteTestAsync(HttpContext.GetOrganizationAccess(), request.Handle, BrowserBinding.Read(HttpContext), ct));

    [EnableRateLimiting(RateLimitingExtensions.OrganizationSignOnChange)]
    [HttpPost("activate")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public Task<IActionResult> Activate([FromBody] SignOnOptionsRequest request, CancellationToken ct) =>
        ChangeAsync(access => signOn.ActivateAsync(access, request, ct), ct);

    [EnableRateLimiting(RateLimitingExtensions.OrganizationSignOnChange)]
    [HttpPut("options")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public Task<IActionResult> ChangeOptions([FromBody] SignOnOptionsRequest request, CancellationToken ct) =>
        ChangeAsync(access => signOn.ChangeOptionsAsync(access, request, ct), ct);

    [EnableRateLimiting(RateLimitingExtensions.OrganizationSignOnStop)]
    [HttpPost("deactivate")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public Task<IActionResult> Deactivate(CancellationToken ct) =>
        ChangeAsync(access => signOn.DeactivateAsync(access, ct), ct);

    private async Task<IActionResult> ChangeAsync<T>(Func<OrganizationAccess, Task<OperationResult<T>>> change, CancellationToken ct)
    {
        var access = HttpContext.GetOrganizationAccess();
        return await reauthentication.ConsumeProofAsync(access.UserId, ChangePurpose, Request.Headers["X-AuthCenter-Reauthentication"].ToString(), ct)
            ? Answer(await change(access))
            : OrganizationResponses.ReauthenticationRequired(ChangePurpose);
    }

    private static ObjectResult Answer<T>(OperationResult<T> result) =>
        result.IsSuccess ? new OkObjectResult(ApiResponse<object>.Ok(result.Data!)) : OrganizationResponses.Failure(result.ErrorCode, result.Message, result.Details);
}

using AuthCenter.Api.Authorization;
using AuthCenter.Api.Extensions;
using AuthCenter.Api.Filters;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AuthCenter.Api.Controllers;

/// <summary>
/// The API of the organizations panel. Every action declares who may call it with
/// <see cref="OrganizationAccessAttribute"/>; <c>[Authorize]</c> only asks for a session.
/// </summary>
[ApiController]
[Authorize]
[Route("api/organizations")]
public sealed class OrganizationsController(IOrganizationService organizations, IReauthenticationService reauthentication) : ControllerBase
{
    private const string MemberChangePurpose = "organization.member.change";
    private const string ClosePurpose = "organization.close";

    [HttpGet]
    [OrganizationAccess(OrganizationAccessLevel.PanelSession)]
    public async Task<IActionResult> GetHome(CancellationToken ct) =>
        Ok(ApiResponse<object>.Ok(await organizations.GetHomeAsync(SessionUserId, ct)));

    [Idempotent]
    [EnableRateLimiting(RateLimitingExtensions.OrganizationCreate)]
    [HttpPost]
    [OrganizationAccess(OrganizationAccessLevel.PanelSession)]
    public async Task<IActionResult> Create([FromBody] CreateOrganizationRequest request, CancellationToken ct)
    {
        var result = await organizations.CreateAsync(SessionUserId, request, ct);
        return result.IsSuccess
            ? CreatedAtAction(nameof(Get), new { organizationId = result.Data!.Id }, ApiResponse<object>.Ok(result.Data))
            : OrganizationResponses.Failure(result.ErrorCode, result.Message);
    }

    [HttpGet("{organizationId:guid}")]
    [OrganizationAccess(OrganizationAccessLevel.Member)]
    public async Task<IActionResult> Get(CancellationToken ct) =>
        Ok(ApiResponse<object>.Ok(await organizations.GetAsync(HttpContext.GetOrganizationAccess(), ct)));

    [HttpGet("{organizationId:guid}/members")]
    [OrganizationAccess(OrganizationAccessLevel.Member)]
    public async Task<IActionResult> GetMembers(CancellationToken ct) =>
        Ok(ApiResponse<object>.Ok(await organizations.GetMembersAsync(HttpContext.GetOrganizationAccess(), ct)));

    [HttpPut("{organizationId:guid}/members/{userId:guid}")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> ChangeMember(Guid userId, [FromBody] ChangeOrganizationMemberRequest request, CancellationToken ct)
    {
        var access = HttpContext.GetOrganizationAccess();
        if (!await HasProofAsync(access, MemberChangePurpose, ct))
            return ReauthenticationRequired(MemberChangePurpose);
        var result = await organizations.ChangeMemberAsync(access, userId, request, ct);
        return result.IsSuccess ? Ok(ApiResponse<object>.Ok(result.Data!)) : OrganizationResponses.Failure(result.ErrorCode, result.Message);
    }

    [HttpDelete("{organizationId:guid}/members/{userId:guid}")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> RemoveMember(Guid userId, CancellationToken ct)
    {
        var access = HttpContext.GetOrganizationAccess();
        if (!await HasProofAsync(access, MemberChangePurpose, ct))
            return ReauthenticationRequired(MemberChangePurpose);
        var result = await organizations.RemoveMemberAsync(access, userId, ct);
        return result.IsSuccess ? Ok(ApiResponse.Ok()) : OrganizationResponses.Failure(result.ErrorCode, result.Message);
    }

    [HttpPost("{organizationId:guid}/close")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> Close(CancellationToken ct)
    {
        var access = HttpContext.GetOrganizationAccess();
        if (!await HasProofAsync(access, ClosePurpose, ct))
            return ReauthenticationRequired(ClosePurpose);
        var result = await organizations.CloseAsync(access, ct);
        return result.IsSuccess ? Ok(ApiResponse.Ok()) : OrganizationResponses.Failure(result.ErrorCode, result.Message);
    }

    /// <summary>The access attribute already refused a session without one.</summary>
    private Guid SessionUserId => SessionClaims.UserId(User)!.Value;

    private Task<bool> HasProofAsync(OrganizationAccess access, string purpose, CancellationToken ct) =>
        reauthentication.ConsumeProofAsync(access.UserId, purpose, Request.Headers["X-AuthCenter-Reauthentication"].ToString(), ct);

    private static ObjectResult ReauthenticationRequired(string purpose) =>
        OrganizationResponses.Failure("REAUTHENTICATION_REQUIRED", $"A recent single-use reauthentication proof for {purpose} is required.");
}

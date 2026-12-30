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

/// <summary>The invitations of an organization to its team and to its applications, for its panel. See <see cref="OrganizationsController"/>.</summary>
[ApiController]
[Authorize]
[Route("api/organizations/{organizationId:guid}")]
public sealed class OrganizationInvitationsController(IOrganizationInvitationService invitations, IReauthenticationService reauthentication) : ControllerBase
{
    // As changing what a member may do: it can make somebody an administrator.
    private const string InviteToTeamPurpose = "organization.member.change";

    [HttpGet("invitations")]
    [OrganizationAccess(OrganizationAccessLevel.Member)]
    public async Task<IActionResult> GetTeam(CancellationToken ct) =>
        Ok(ApiResponse<object>.Ok(await invitations.GetTeamAsync(HttpContext.GetOrganizationAccess(), ct)));

    [EnableRateLimiting(RateLimitingExtensions.OrganizationInvitation)]
    [HttpPost("invitations")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> InviteToTeam([FromBody] InviteToTeamRequest request, CancellationToken ct)
    {
        var access = HttpContext.GetOrganizationAccess();
        if (!await reauthentication.ConsumeProofAsync(access.UserId, InviteToTeamPurpose, Request.Headers["X-AuthCenter-Reauthentication"].ToString(), ct))
            return OrganizationResponses.ReauthenticationRequired(InviteToTeamPurpose);
        var result = await invitations.InviteToTeamAsync(access, request, ct);
        return result.IsSuccess
            ? CreatedAtAction(nameof(GetTeam), new { organizationId = access.OrganizationId }, ApiResponse<object>.Ok(result.Data!))
            : OrganizationResponses.Failure(result.ErrorCode, result.Message);
    }

    [HttpGet("applications/{applicationId:guid}/invitations")]
    [OrganizationAccess(OrganizationAccessLevel.Member)]
    public async Task<IActionResult> GetApplication(Guid applicationId, CancellationToken ct) =>
        await invitations.GetApplicationAsync(HttpContext.GetOrganizationAccess(), applicationId, ct) is { } found
            ? Ok(ApiResponse<object>.Ok(found))
            : OrganizationResponses.Failure("APPLICATION_NOT_FOUND", "Application not found in this organization.");

    [EnableRateLimiting(RateLimitingExtensions.OrganizationInvitation)]
    [HttpPost("applications/{applicationId:guid}/invitations")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> InviteToApplication(Guid applicationId, [FromBody] InviteToApplicationRequest request, CancellationToken ct)
    {
        var access = HttpContext.GetOrganizationAccess();
        var result = await invitations.InviteToApplicationAsync(access, applicationId, request, ct);
        return result.IsSuccess
            ? CreatedAtAction(nameof(GetApplication), new { organizationId = access.OrganizationId, applicationId }, ApiResponse<object>.Ok(result.Data!))
            : OrganizationResponses.Failure(result.ErrorCode, result.Message);
    }

    [EnableRateLimiting(RateLimitingExtensions.OrganizationInvitation)]
    [HttpPost("invitations/{invitationId:guid}/resend")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> Resend(Guid invitationId, CancellationToken ct)
    {
        var result = await invitations.ResendAsync(HttpContext.GetOrganizationAccess(), invitationId, ct);
        return result.IsSuccess ? Ok(ApiResponse<object>.Ok(result.Data!)) : OrganizationResponses.Failure(result.ErrorCode, result.Message);
    }

    [EnableRateLimiting(RateLimitingExtensions.OrganizationInvitation)]
    [HttpDelete("invitations/{invitationId:guid}")]
    [OrganizationAccess(OrganizationAccessLevel.Administrator)]
    public async Task<IActionResult> Cancel(Guid invitationId, CancellationToken ct)
    {
        var result = await invitations.CancelAsync(HttpContext.GetOrganizationAccess(), invitationId, ct);
        return result.IsSuccess ? Ok(ApiResponse.Ok()) : OrganizationResponses.Failure(result.ErrorCode, result.Message);
    }
}

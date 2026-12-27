using AuthCenter.Api.Extensions;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses;
using AuthCenter.Contracts.Responses.Organizations;
using AuthCenter.Domain.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AuthCenter.Api.Controllers;

/// <summary>What AuthCenter's administrator does with the organizations. Their own members use <see cref="OrganizationsController"/>.</summary>
[ApiController]
[Authorize]
[Route("api/organization-administration")]
public sealed class OrganizationAdministrationController(
    IOrganizationAdministrationService organizations,
    IReauthenticationService reauthentication,
    ICurrentUserService currentUser) : ControllerBase
{
    private const string ChangePurpose = "admin.organization.change";

    [HttpGet]
    [Authorize(Policy = DomainConstants.Permissions.OrganizationsRead)]
    public async Task<IActionResult> GetAll([FromQuery] OrganizationQuery query, CancellationToken ct) =>
        Ok(ApiResponse<object>.Ok(await organizations.GetAsync(query, ct)));

    [HttpGet("{id:guid}")]
    [Authorize(Policy = DomainConstants.Permissions.OrganizationsRead)]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct) =>
        await organizations.GetByIdAsync(id, ct) is { } organization
            ? Ok(ApiResponse<object>.Ok(organization))
            : OrganizationResponses.Failure("ORGANIZATION_NOT_FOUND", "Organization not found.");

    [HttpPost("{id:guid}/suspend")]
    [Authorize(Policy = DomainConstants.Permissions.OrganizationsWrite)]
    public Task<IActionResult> Suspend(Guid id, [FromBody] ChangeOrganizationStatusRequest request, CancellationToken ct) =>
        ChangeAsync(() => organizations.SuspendAsync(id, request.Reason, ct), ct);

    [HttpPost("{id:guid}/reactivate")]
    [Authorize(Policy = DomainConstants.Permissions.OrganizationsWrite)]
    public Task<IActionResult> Reactivate(Guid id, [FromBody] ChangeOrganizationStatusRequest request, CancellationToken ct) =>
        ChangeAsync(() => organizations.ReactivateAsync(id, request.Reason, ct), ct);

    [HttpPost("{id:guid}/reopen")]
    [Authorize(Policy = DomainConstants.Permissions.OrganizationsWrite)]
    public Task<IActionResult> Reopen(Guid id, [FromBody] ChangeOrganizationStatusRequest request, CancellationToken ct) =>
        ChangeAsync(() => organizations.ReopenAsync(id, request.Reason, ct), ct);

    [HttpPost("{id:guid}/administrators")]
    [Authorize(Policy = DomainConstants.Permissions.OrganizationsWrite)]
    public Task<IActionResult> AppointAdministrator(Guid id, [FromBody] AppointOrganizationAdministratorRequest request, CancellationToken ct) =>
        ChangeAsync(() => organizations.AppointAdministratorAsync(id, request.Email, request.Reason, ct), ct);

    private async Task<IActionResult> ChangeAsync(Func<Task<OperationResult<OrganizationDetailDto>>> change, CancellationToken ct)
    {
        if (currentUser.UserId is not { } userId ||
            !await reauthentication.ConsumeProofAsync(userId, ChangePurpose, Request.Headers["X-AuthCenter-Reauthentication"].ToString(), ct))
            return OrganizationResponses.Failure("REAUTHENTICATION_REQUIRED", $"A recent single-use reauthentication proof for {ChangePurpose} is required.");
        var result = await change();
        return result.IsSuccess ? Ok(ApiResponse<object>.Ok(result.Data!)) : OrganizationResponses.Failure(result.ErrorCode, result.Message);
    }
}

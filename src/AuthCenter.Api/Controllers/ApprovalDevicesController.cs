using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Responses;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AuthCenter.Api.Controllers;

/// <summary>The signed-in user's side of phone approval: the linked phones and the code that links another.</summary>
[ApiController]
[Authorize]
[Route("api/auth/approval-devices")]
public sealed class ApprovalDevicesController : ControllerBase
{
    private readonly IApprovalDeviceService _devices;
    private readonly IReauthenticationService _reauthentication;
    private readonly ICurrentUserService _currentUser;

    public ApprovalDevicesController(IApprovalDeviceService devices, IReauthenticationService reauthentication, ICurrentUserService currentUser)
    {
        _devices = devices;
        _reauthentication = reauthentication;
        _currentUser = currentUser;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct) =>
        _currentUser.UserId is { } userId ? Ok(ApiResponse<object>.Ok(await _devices.GetAllAsync(userId, ct))) : Unauthorized();

    [HttpPost("pairing")]
    public async Task<IActionResult> CreatePairingCode(CancellationToken ct)
    {
        if (_currentUser.UserId is not { } userId)
            return Unauthorized();
        if (!await _reauthentication.ConsumeProofAsync(userId, "factor.enroll", Request.Headers["X-AuthCenter-Reauthentication"].ToString(), ct))
            return StatusCode(StatusCodes.Status403Forbidden, ApiResponse.Fail("REAUTHENTICATION_REQUIRED", "A recent single-use reauthentication proof for factor.enroll is required."));
        var result = await _devices.CreatePairingCodeAsync(userId, ct);
        return result.IsSuccess ? Ok(ApiResponse<object>.Ok(result.Data!)) : BadRequest(ApiResponse<object>.Fail(result.ErrorCode, result.Message));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Remove(Guid id, CancellationToken ct)
    {
        if (_currentUser.UserId is not { } userId)
            return Unauthorized();
        var result = await _devices.RemoveAsync(userId, id, ct);
        return result.IsSuccess ? Ok(ApiResponse.Ok()) : NotFound(ApiResponse.Fail(result.ErrorCode, result.Message));
    }
}

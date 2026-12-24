using AuthCenter.Api.Extensions;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Contracts.Responses;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AuthCenter.Api.Controllers;

/// <summary>
/// The phone's side of phone approval. It acts for the phone its own cookie identifies, never for
/// whoever is signed in on that browser.
/// </summary>
[ApiController]
[Route("ui-api/device")]
[EnableRateLimiting(RateLimitingExtensions.PhoneDevice)]
public sealed class PhoneController : ControllerBase
{
    public const string CookieName = "__Host-AuthCenter.Phone";
    private readonly IApprovalDeviceService _devices;

    public PhoneController(IApprovalDeviceService devices) => _devices = devices;

    [HttpPost("pairing/options")]
    [EnableRateLimiting(RateLimitingExtensions.PhonePairing)]
    public async Task<IActionResult> PairingOptions([FromBody] BeginPhonePairingRequest request, CancellationToken ct)
    {
        var result = await _devices.GetPairingOptionsAsync(request, DeviceToken, ct);
        return result.IsSuccess ? Ok(ApiResponse<object>.Ok(result.Data!)) : BadRequest(ApiResponse<object>.Fail(result.ErrorCode, result.Message));
    }

    [HttpPost("pairing/complete")]
    [EnableRateLimiting(RateLimitingExtensions.PhonePairing)]
    public async Task<IActionResult> CompletePairing([FromBody] CompletePhonePairingRequest request, CancellationToken ct)
    {
        var result = await _devices.CompletePairingAsync(request, DeviceToken, HttpContext.Connection.RemoteIpAddress?.ToString(), Request.Headers.UserAgent.ToString(), ct);
        if (!result.IsSuccess)
            return BadRequest(ApiResponse.Fail(result.ErrorCode, result.Message));
        SetCookie(result.Data!);
        return Ok(ApiResponse.Ok());
    }

    [HttpPut("subscription")]
    public async Task<IActionResult> UpdateSubscription([FromBody] PushSubscriptionDto request, CancellationToken ct) =>
        Answer(await _devices.UpdateSubscriptionAsync(DeviceToken, request, ct));

    [HttpDelete]
    public async Task<IActionResult> Unlink(CancellationToken ct)
    {
        var result = await _devices.RemoveCurrentAsync(DeviceToken, ct);
        Response.Cookies.Delete(CookieName, CookieOptions());
        return Answer(result);
    }

    private string? DeviceToken => Request.Cookies[CookieName];

    private void SetCookie(string token)
    {
        var options = CookieOptions();
        options.MaxAge = TimeSpan.FromDays(400);
        Response.Cookies.Append(CookieName, token, options);
    }

    private static CookieOptions CookieOptions() => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        IsEssential = true
    };

    private IActionResult Answer(OperationResult result) =>
        result.IsSuccess ? Ok(ApiResponse.Ok()) : BadRequest(ApiResponse.Fail(result.ErrorCode, result.Message));
}

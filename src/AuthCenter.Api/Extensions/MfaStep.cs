using AuthCenter.Application.Interfaces;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace AuthCenter.Api.Extensions;

/// <summary>
/// The answer that asks the hosted login for a second factor. A password sign-in and the step-ups of
/// OpenID Connect and SAML requests all give the same one.
/// </summary>
public sealed class MfaStep(IMfaService mfa, IApprovalDeviceService phones, ITokenService tokens, IOptions<MfaSettings> settings)
{
    public async Task<object> DescribeAsync(string pendingToken, bool stepUp, CancellationToken ct)
    {
        var userId = tokens.ValidateMfaPendingToken(pendingToken)?.UserId;
        return new
        {
            stepUpRequired = stepUp,
            requiresMfa = true,
            mfaPendingToken = pendingToken,
            mfaMethod = userId is { } id && (await mfa.GetStatusAsync(id, ct)).Method == nameof(MfaMethod.EmailOtp) ? "email" : "totp",
            phoneApproval = userId is { } owner && await phones.IsAvailableAsync(owner, ct),
            expiresIn = settings.Value.MfaTokenExpirySeconds
        };
    }
}

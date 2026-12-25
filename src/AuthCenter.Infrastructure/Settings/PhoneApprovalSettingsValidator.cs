using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Settings;

public sealed class PhoneApprovalSettingsValidator : IValidateOptions<PhoneApprovalSettings>
{
    public ValidateOptionsResult Validate(string? name, PhoneApprovalSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.VapidPublicKey) && string.IsNullOrWhiteSpace(settings.VapidPrivateKey))
            return ValidateOptionsResult.Success;

        if (!settings.IsConfigured)
            return ValidateOptionsResult.Fail("PhoneApproval:VapidPublicKey and PhoneApproval:VapidPrivateKey must be set together.");
        if (!Uri.TryCreate(settings.VapidSubject, UriKind.Absolute, out var subject) || subject.Scheme != Uri.UriSchemeMailto && subject.Scheme != Uri.UriSchemeHttps)
            return ValidateOptionsResult.Fail("PhoneApproval:VapidSubject must be a mailto: or https: address.");
        return IsKeyPair(settings.VapidPublicKey, settings.VapidPrivateKey)
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail("PhoneApproval:VapidPublicKey and PhoneApproval:VapidPrivateKey must be a base64url-encoded P-256 key pair.");
    }

    private static bool IsKeyPair(string publicKey, string privateKey)
    {
        try
        {
            var point = WebEncoders.Base64UrlDecode(publicKey);
            var secret = WebEncoders.Base64UrlDecode(privateKey);
            if (point.Length != 65 || point[0] != 0x04 || secret.Length != 32)
                return false;

            // Importing alone does not compare the halves on every platform; a signature does.
            var q = new ECPoint { X = point[1..33], Y = point[33..] };
            using var signer = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = q, D = secret });
            using var verifier = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = q });
            byte[] probe = [1];
            return verifier.VerifyData(probe, signer.SignData(probe, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256);
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException)
        {
            return false;
        }
    }
}

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;

namespace AuthCenter.IntegrationTests;

/// <summary>A software ES256 passkey of the test relying party that verifies its user.</summary>
internal sealed class TestPasskey : IDisposable
{
    private const string RelyingPartyId = "localhost";
    private const string Origin = "http://localhost";
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _credentialId = RandomNumberGenerator.GetBytes(32);
    private uint _signCount = 1;

    public byte[] CredentialId => _credentialId;

    /// <summary>The credential as a finished registration stores it.</summary>
    public UserPasskeyInfo ToStoredCredential() =>
        new(_credentialId, CosePublicKey(), DateTimeOffset.UtcNow, _signCount, ["internal"], isUserVerified: true, isBackupEligible: false, isBackedUp: false, attestationObject: [], clientDataJson: [])
        {
            Name = "Test passkey"
        };

    /// <summary>The credential JSON a browser returns for the request options of a sign-in.</summary>
    public string Assert(JsonElement requestOptions, Guid userId)
    {
        const byte userPresentAndVerified = 0x05;
        var clientData = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "webauthn.get",
            challenge = requestOptions.GetProperty("challenge").GetString(),
            origin = Origin,
            crossOrigin = false
        });
        var authenticatorData = new byte[37];
        SHA256.HashData(Encoding.UTF8.GetBytes(RelyingPartyId)).CopyTo(authenticatorData, 0);
        authenticatorData[32] = userPresentAndVerified;
        BinaryPrimitives.WriteUInt32BigEndian(authenticatorData.AsSpan(33), ++_signCount);
        var signature = _key.SignData([.. authenticatorData, .. SHA256.HashData(clientData)], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        var id = WebEncoders.Base64UrlEncode(_credentialId);
        return JsonSerializer.Serialize(new
        {
            id,
            rawId = id,
            type = "public-key",
            clientExtensionResults = new { },
            response = new
            {
                clientDataJSON = WebEncoders.Base64UrlEncode(clientData),
                authenticatorData = WebEncoders.Base64UrlEncode(authenticatorData),
                signature = WebEncoders.Base64UrlEncode(signature),
                userHandle = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(userId.ToString()))
            }
        });
    }

    public void Dispose() => _key.Dispose();

    // COSE_Key map: kty EC2, alg ES256, crv P-256, x, y.
    private byte[] CosePublicKey()
    {
        var point = _key.ExportParameters(false).Q;
        return [0xA5, 0x01, 0x02, 0x03, 0x26, 0x20, 0x01, 0x21, 0x58, 0x20, .. point.X!, 0x22, 0x58, 0x20, .. point.Y!];
    }
}

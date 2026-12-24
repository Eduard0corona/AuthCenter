using System.Security.Cryptography;
using AuthCenter.Infrastructure.Settings;
using Microsoft.IdentityModel.Tokens;

namespace AuthCenter.UnitTests.Settings;

public sealed class PhoneApprovalSettingsValidatorTests
{
    private const string Subject = "mailto:security@example.com";
    private static readonly PhoneApprovalSettingsValidator Validator = new();

    [Fact]
    public void WithoutKeys_IsValidAndTurnedOff()
    {
        var settings = new PhoneApprovalSettings();

        Assert.True(Validator.Validate(null, settings).Succeeded);
        Assert.False(settings.IsConfigured);
    }

    [Theory]
    [InlineData(Subject)]
    [InlineData("https://example.com/contact")]
    public void AGeneratedKeyPair_IsValidAndTurnsItOn(string subject)
    {
        var (publicKey, privateKey) = GenerateKeys();
        var settings = new PhoneApprovalSettings { VapidSubject = subject, VapidPublicKey = publicKey, VapidPrivateKey = privateKey };

        Assert.True(Validator.Validate(null, settings).Succeeded);
        Assert.True(settings.IsConfigured);
    }

    [Fact]
    public void AnIncompleteOrMalformedConfiguration_IsRefused()
    {
        var (publicKey, privateKey) = GenerateKeys();
        var shortKey = Base64UrlEncoder.Encode(new byte[16]);
        PhoneApprovalSettings[] refused =
        [
            new() { VapidSubject = Subject, VapidPublicKey = publicKey },
            new() { VapidSubject = Subject, VapidPrivateKey = privateKey },
            new() { VapidPublicKey = publicKey, VapidPrivateKey = privateKey },
            new() { VapidSubject = Subject, VapidPublicKey = shortKey, VapidPrivateKey = privateKey },
            new() { VapidSubject = Subject, VapidPublicKey = publicKey, VapidPrivateKey = shortKey },
            new() { VapidSubject = Subject, VapidPublicKey = "not base64url!", VapidPrivateKey = privateKey },
            new() { VapidSubject = "security@example.com", VapidPublicKey = publicKey, VapidPrivateKey = privateKey },
            new() { VapidSubject = "http://example.com", VapidPublicKey = publicKey, VapidPrivateKey = privateKey }
        ];

        Assert.All(refused, settings => Assert.True(Validator.Validate(null, settings).Failed));
    }

    [Fact]
    public void AKeyPairThatDoesNotMatch_IsRefused()
    {
        var settings = new PhoneApprovalSettings { VapidSubject = Subject, VapidPublicKey = GenerateKeys().PublicKey, VapidPrivateKey = GenerateKeys().PrivateKey };

        Assert.True(Validator.Validate(null, settings).Failed);
    }

    [Fact]
    public void PushHosts_AreTheKnownServicesUnlessConfigured()
    {
        Assert.Equal(
            ["fcm.googleapis.com", "*.push.apple.com", "updates.push.services.mozilla.com", "*.notify.windows.com"],
            new PhoneApprovalSettings().PushHosts);
        Assert.Equal(["push.example.com"], new PhoneApprovalSettings { AllowedPushHosts = ["push.example.com"] }.PushHosts);
    }

    private static (string PublicKey, string PrivateKey) GenerateKeys()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = key.ExportParameters(includePrivateParameters: true);
        return (
            Base64UrlEncoder.Encode([0x04, .. parameters.Q.X!, .. parameters.Q.Y!]),
            Base64UrlEncoder.Encode(parameters.D!));
    }
}

using System.Security.Cryptography;
using System.Text;
using AuthCenter.Domain.Enums;

namespace AuthCenter.Infrastructure.Services.Federation;

/// <summary>What the protocol needs to know about an identity provider, whoever configured it.</summary>
/// <param name="Id">Keys the cached metadata.</param>
/// <param name="CallbackUrl">OIDC redirect URI.</param>
/// <param name="ProtectedClientSecret">Protected with <see cref="OidcUpstream.SecretPurpose"/>.</param>
/// <param name="HttpClientName">Decides which addresses the provider may be reached at.</param>
internal sealed record UpstreamProvider(
    Guid Id, FederationProtocol Protocol, string Issuer, string? DiscoveryEndpoint, string? ClientId, string? CallbackUrl,
    string? ProtectedClientSecret, string? SamlSingleSignOnUrl, string? SamlSigningCertificatePem, string? GroupsClaim, string HttpClientName);

/// <summary>An upstream identity after protocol validation. Whether it is enough to sign in is the caller's decision.</summary>
/// <param name="Email">Null if the provider sent none: each caller decides what it accepts instead.</param>
/// <param name="EmailVerified">The provider asserted that it verified the address.</param>
/// <param name="HostedDomain">The OIDC <c>hd</c> claim.</param>
/// <param name="MultiFactor">The upstream reported a multi-factor authentication.</param>
/// <param name="Groups">Values of the provider's groups claim; <c>null</c> when not configured or not usable.</param>
internal sealed record UpstreamIdentity(
    string Subject, string? Email, string? PreferredUserName, string? Name, bool EmailVerified, string? HostedDomain,
    bool MultiFactor, IReadOnlyCollection<string>? Groups);

/// <summary>Checks the protocols share with whoever keeps their state.</summary>
internal static class UpstreamChecks
{
    public static bool IsHttps(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.Fragment);
    public static bool FixedEquals(string? left, string? right) => left is not null && right is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
}

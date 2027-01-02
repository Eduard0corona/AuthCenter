using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AuthCenter.Application.Common;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using static AuthCenter.Infrastructure.Services.Federation.UpstreamChecks;

namespace AuthCenter.Infrastructure.Services.Federation;

/// <summary>
/// AuthCenter as the relying party of an upstream OpenID Connect provider: builds the authorization
/// request (code with PKCE) and turns its answer into a validated identity. State, nonce and verifier
/// are the caller's to keep.
/// </summary>
internal sealed class OidcUpstream
{
    public const string SecretPurpose = "AuthCenter.FederationProviderSecrets.v1";
    public const string ClaimsIncompleteCode = "OIDC_CLAIMS_INCOMPLETE";
    public const string ClaimsIncompleteMessage = "A stable subject and an email are required.";
    private static readonly string[] AcceptedIdTokenAlgorithms =
    [
        SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSha384, SecurityAlgorithms.RsaSha512,
        SecurityAlgorithms.RsaSsaPssSha256, SecurityAlgorithms.RsaSsaPssSha384, SecurityAlgorithms.RsaSsaPssSha512,
        SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.EcdsaSha384, SecurityAlgorithms.EcdsaSha512
    ];

    private readonly IHttpClientFactory _httpClients;
    private readonly FederationMetadataCache _metadata;
    private readonly IDataProtector _secrets;

    public OidcUpstream(IHttpClientFactory httpClients, FederationMetadataCache metadata, IDataProtectionProvider dataProtection)
    {
        _httpClients = httpClients;
        _metadata = metadata;
        _secrets = dataProtection.CreateProtector(SecretPurpose);
    }

    public static string DiscoveryAddress(string issuer, string? discoveryEndpoint) =>
        discoveryEndpoint ?? $"{issuer.TrimEnd('/')}/.well-known/openid-configuration";

    /// <summary>The authorization URL the browser is sent to.</summary>
    public async Task<OperationResult<string>> BuildChallengeAsync(UpstreamProvider provider, string state, string nonce, string verifier, string? loginHint, bool forceAuthentication, CancellationToken ct)
    {
        var configuration = await GetConfigurationAsync(provider, refresh: false, ct);
        if (configuration is null || !IsHttps(configuration.AuthorizationEndpoint))
            return OperationResult<string>.Failure("OIDC_DISCOVERY_FAILED", "OIDC discovery document is unavailable or incomplete.");

        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var query = new Dictionary<string, string?>
        {
            ["client_id"] = provider.ClientId,
            ["redirect_uri"] = provider.CallbackUrl,
            ["response_type"] = "code",
            ["scope"] = "openid profile email",
            ["state"] = state,
            ["nonce"] = nonce,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["login_hint"] = string.IsNullOrWhiteSpace(loginHint) || loginHint.Length > 256 ? null : loginHint.Trim(),
            // A request that needs a fresh sign-in must not be answered by the upstream's own session.
            ["prompt"] = forceAuthentication ? "login" : null
        };
        return OperationResult<string>.Success(QueryHelpers.AddQueryString(configuration.AuthorizationEndpoint, query));
    }

    /// <summary>Redeems the upstream code and validates the ID token.</summary>
    public async Task<OperationResult<UpstreamIdentity>> ReadIdentityAsync(UpstreamProvider provider, string code, string verifier, string nonce, CancellationToken ct)
    {
        static OperationResult<UpstreamIdentity> Fail(string code, string message) => OperationResult<UpstreamIdentity>.Failure(code, message);

        var configuration = await GetConfigurationAsync(provider, refresh: false, ct);
        if (configuration is null || !IsHttps(configuration.TokenEndpoint))
            return Fail("OIDC_DISCOVERY_FAILED", "OIDC token endpoint is unavailable.");

        var idToken = await RedeemCodeAsync(provider, configuration, code, verifier, ct);
        if (string.IsNullOrWhiteSpace(idToken))
            return Fail("OIDC_CODE_REJECTED", "The upstream provider rejected the authorization code.");
        var principal = ValidateIdToken(idToken, provider, configuration, nonce);
        if (principal is null)
        {
            // The upstream may have rotated its keys since the metadata was cached.
            configuration = await GetConfigurationAsync(provider, refresh: true, ct);
            principal = configuration is null ? null : ValidateIdToken(idToken, provider, configuration, nonce);
        }
        if (principal is null)
            return Fail("INVALID_OIDC_TOKEN", "The upstream ID token failed signature, issuer, audience, lifetime, or nonce validation.");

        var subject = principal.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (string.IsNullOrWhiteSpace(subject))
            return Fail(ClaimsIncompleteCode, ClaimsIncompleteMessage);

        var email = principal.FindFirstValue(JwtRegisteredClaimNames.Email)?.Trim();
        return OperationResult<UpstreamIdentity>.Success(new UpstreamIdentity(
            subject,
            string.IsNullOrWhiteSpace(email) ? null : email,
            principal.FindFirstValue("preferred_username"),
            principal.FindFirstValue("name"),
            string.Equals(principal.FindFirstValue("email_verified"), "true", StringComparison.OrdinalIgnoreCase),
            principal.FindFirstValue("hd"),
            principal.FindAll("amr").Any(claim => string.Equals(claim.Value, "mfa", StringComparison.Ordinal)),
            Groups(provider, principal)));
    }

    /// <summary>
    /// Values of the groups claim. When the upstream moved the groups out of the token (Entra ID
    /// "overage" via <c>_claim_names</c>) memberships are left untouched rather than cleared.
    /// </summary>
    private static IReadOnlyCollection<string>? Groups(UpstreamProvider provider, ClaimsPrincipal principal)
    {
        if (string.IsNullOrWhiteSpace(provider.GroupsClaim))
            return null;
        if (principal.FindFirstValue("_claim_names") is { } distributed && distributed.Contains($"\"{provider.GroupsClaim}\"", StringComparison.Ordinal))
            return null;
        return principal.FindAll(provider.GroupsClaim).Select(claim => claim.Value.Trim()).Where(value => value.Length > 0).ToList();
    }

    private Task<OpenIdConnectConfiguration?> GetConfigurationAsync(UpstreamProvider provider, bool refresh, CancellationToken ct) =>
        _metadata.GetAsync(provider.Id, DiscoveryAddress(provider.Issuer, provider.DiscoveryEndpoint), provider.HttpClientName, refresh, ct);

    private async Task<string?> RedeemCodeAsync(UpstreamProvider provider, OpenIdConnectConfiguration configuration, string code, string verifier, CancellationToken ct)
    {
        var values = new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = provider.CallbackUrl!, ["code_verifier"] = verifier };
        using var request = new HttpRequestMessage(HttpMethod.Post, configuration.TokenEndpoint);
        var secret = string.IsNullOrWhiteSpace(provider.ProtectedClientSecret) ? null : _secrets.Unprotect(provider.ProtectedClientSecret);
        // client_secret_post unless the upstream only supports client_secret_basic.
        var methods = configuration.TokenEndpointAuthMethodsSupported;
        if (secret is not null && methods.Contains("client_secret_basic") && !methods.Contains("client_secret_post"))
        {
            var credentials = $"{Uri.EscapeDataString(provider.ClientId!)}:{Uri.EscapeDataString(secret)}";
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
        }
        else
        {
            values["client_id"] = provider.ClientId!;
            if (secret is not null) values["client_secret"] = secret;
        }
        request.Content = new FormUrlEncodedContent(values);
        try
        {
            using var response = await _httpClients.CreateClient(provider.HttpClientName).SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return null;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("id_token", out var token) && token.ValueKind == JsonValueKind.String
                ? token.GetString()
                : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException)
        {
            return null;
        }
    }

    private static ClaimsPrincipal? ValidateIdToken(string token, UpstreamProvider provider, OpenIdConnectConfiguration configuration, string nonce)
    {
        try
        {
            // Issuers are compared as configured, tolerating only a trailing slash difference.
            var issuer = provider.Issuer.TrimEnd('/');
            var principal = new JwtSecurityTokenHandler { MapInboundClaims = false }.ValidateToken(token, new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuers = [issuer, issuer + "/"],
                ValidateAudience = true,
                ValidAudience = provider.ClientId,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                RequireSignedTokens = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKeys = configuration.SigningKeys,
                ValidAlgorithms = AcceptedIdTokenAlgorithms,
                ClockSkew = TimeSpan.FromMinutes(2),
                NameClaimType = "name"
            }, out var validated);
            if (validated is not JwtSecurityToken jwt || !FixedEquals(jwt.Claims.FirstOrDefault(item => item.Type == "nonce")?.Value, nonce)) return null;
            // OIDC Core 3.1.3.7: with several audiences, the token must be authorized for this client.
            if (jwt.Audiences.Count() > 1 && !string.Equals(jwt.Claims.FirstOrDefault(item => item.Type == "azp")?.Value, provider.ClientId, StringComparison.Ordinal)) return null;
            return principal;
        }
        catch (Exception exception) when (exception is SecurityTokenException or ArgumentException)
        {
            return null;
        }
    }
}

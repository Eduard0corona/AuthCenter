using System.Security.Cryptography;
using System.Text.Json;
using AuthCenter.Application.Common;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Federation;
using AuthCenter.Contracts.Responses.Auth;
using AuthCenter.Contracts.Responses.Federation;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Services.Federation;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using static AuthCenter.Infrastructure.Services.Federation.UpstreamChecks;

namespace AuthCenter.Infrastructure.Services;

internal sealed partial class FederationService
{
    private const string OidcStatePurpose = "federation_oidc_state";
    private static readonly TimeSpan UpstreamLifetime = TimeSpan.FromMinutes(10);

    /// <summary>JSON API: the caller's own callback receives the upstream code and posts it to <see cref="CompleteOidcAsync"/>.</summary>
    public async Task<OperationResult<OidcFederationChallengeResponse>> BeginOidcAsync(BeginOidcFederationRequest request, CancellationToken ct = default)
    {
        var provider = await _db.FederationProviders.AsNoTracking().FirstOrDefaultAsync(item => item.Id == request.ProviderId && item.IsActive && item.Protocol == FederationProtocol.Oidc, ct);
        if (provider is null) return OperationResult<OidcFederationChallengeResponse>.Failure("FEDERATION_PROVIDER_NOT_FOUND", "Active OIDC provider not found.");
        var interactionId = Guid.NewGuid().ToString("N");
        var challenge = await BuildOidcChallengeAsync(provider, new FederationTransaction { ProviderId = provider.Id, ApiInteractionId = interactionId }, request.LoginHint, forceAuthentication: false, ct);
        if (!challenge.IsSuccess) return OperationResult<OidcFederationChallengeResponse>.Failure(challenge.ErrorCode!, challenge.Message!);
        return OperationResult<OidcFederationChallengeResponse>.Success(new OidcFederationChallengeResponse
        {
            InteractionId = interactionId,
            AuthorizationUrl = challenge.Data!,
            ExpiresIn = (int)UpstreamLifetime.TotalSeconds
        });
    }

    /// <summary>JSON API completion; the application's policy and MFA gate decide what is issued.</summary>
    public async Task<OperationResult<AuthResponse>> CompleteOidcAsync(CompleteOidcFederationRequest request, string? ipAddress, string? userAgent, CancellationToken ct = default)
    {
        var transaction = IsStateValue(request.State) ? ReadTransaction(await _state.TakeAsync(OidcStatePurpose, request.State, ct)) : null;
        if (transaction is null || transaction.Hosted || !FixedEquals(transaction.ApiInteractionId, request.InteractionId) || string.IsNullOrWhiteSpace(request.Code))
            return OperationResult<AuthResponse>.Failure("INVALID_OIDC_STATE", "OIDC interaction is invalid, expired, or already used.");
        var authenticated = await AuthenticateOidcAsync(transaction, request.Code, ipAddress, userAgent, ct);
        if (!authenticated.IsSuccess)
            return OperationResult<AuthResponse>.Failure(authenticated.ErrorCode!, authenticated.Message!);
        var (user, provider, authentication, _) = authenticated.Data!;
        return await _auth.CompleteFederatedSignInAsync(user!.Id, provider.ApplicationSystem.Code, authentication, ipAddress, userAgent, ct);
    }

    private async Task<OperationResult<string>> BuildOidcChallengeAsync(FederationProvider provider, FederationTransaction transaction, string? loginHint, bool forceAuthentication, CancellationToken ct)
    {
        var state = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var nonce = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(48));
        var url = await _oidc.BuildChallengeAsync(Upstream(provider), state, nonce, verifier, loginHint, forceAuthentication, ct);
        if (url.IsSuccess)
            await _state.SetAsync(OidcStatePurpose, state, JsonSerializer.Serialize(transaction with { Nonce = nonce, Verifier = verifier }), _clock.UtcNow.Add(UpstreamLifetime), ct);
        return url;
    }

    /// <summary>Redeems the upstream code, validates the ID token and maps the identity to a user.</summary>
    private async Task<OperationResult<FederatedAuthentication>> AuthenticateOidcAsync(FederationTransaction transaction, string code, string? ipAddress, string? userAgent, CancellationToken ct)
    {
        var provider = await _db.FederationProviders.Include(item => item.ApplicationSystem)
            .FirstOrDefaultAsync(item => item.Id == transaction.ProviderId && item.IsActive && item.Protocol == FederationProtocol.Oidc, ct);
        if (provider is null)
            return OperationResult<FederatedAuthentication>.Failure("FEDERATION_PROVIDER_NOT_FOUND", "Federation provider not found.");
        var read = await _oidc.ReadIdentityAsync(Upstream(provider), code, transaction.Verifier ?? string.Empty, transaction.Nonce ?? string.Empty, ct);
        if (!read.IsSuccess)
            return await FailAsync(provider, read.ErrorCode!, read.Message!, "OIDC", ipAddress, userAgent, ct);
        var upstream = read.Data!;
        if (upstream.Email is not { } email)
            return await FailAsync(provider, OidcUpstream.ClaimsIncompleteCode, OidcUpstream.ClaimsIncompleteMessage, "OIDC", ipAddress, userAgent, ct);

        // email_verified is required by default; a provider trusted for its routed domains may omit it.
        var emailVerified = upstream.EmailVerified || (!provider.RequireVerifiedEmail && await IsRoutedDomainAsync(provider.Id, email, ct));
        var identity = new FederatedIdentity(upstream.Subject, email, upstream.Name ?? email, emailVerified, upstream.MultiFactor, upstream.Groups);
        return await AuthenticateUpstreamIdentityAsync(provider, identity, transaction, "OIDC", ipAddress, userAgent, ct);
    }

    private async Task<bool> IsRoutedDomainAsync(Guid providerId, string email, CancellationToken ct)
    {
        var domain = FederationDomains.OfEmail(email);
        return domain is not null && await _db.FederationRoutingRules.AnyAsync(
            rule => rule.FederationProviderId == providerId && rule.IsActive && rule.EmailDomain == domain, ct);
    }

    private static bool IsStateValue(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 200;
}

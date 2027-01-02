using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AuthCenter.Application.Common;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Federation;
using AuthCenter.Contracts.Responses.Federation;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Services.Federation;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services;

internal sealed partial class FederationService
{
    private const string SamlStatePurpose = "federation_saml_request";

    /// <summary>JSON API start; the browser still posts the SAML response to the ACS.</summary>
    public async Task<OperationResult<SamlFederationChallengeResponse>> BeginSamlAsync(BeginSamlFederationRequest request, CancellationToken ct = default)
    {
        var provider = await _db.FederationProviders.AsNoTracking().FirstOrDefaultAsync(item => item.Id == request.ProviderId && item.IsActive && item.Protocol == FederationProtocol.Saml2, ct);
        if (provider is null) return OperationResult<SamlFederationChallengeResponse>.Failure("FEDERATION_PROVIDER_NOT_FOUND", "Active SAML provider not found.");
        var redirect = await BuildSamlChallengeAsync(Upstream(provider), new FederationTransaction { ProviderId = provider.Id }, forceAuthentication: false, ct);
        return redirect.IsSuccess
            ? OperationResult<SamlFederationChallengeResponse>.Success(new SamlFederationChallengeResponse { RedirectUrl = redirect.Data!, ExpiresIn = (int)UpstreamLifetime.TotalSeconds })
            : OperationResult<SamlFederationChallengeResponse>.Failure(redirect.ErrorCode!, redirect.Message!);
    }

    /// <summary>The transaction is stored under the RelayState.</summary>
    private async Task<OperationResult<string>> BuildSamlChallengeAsync(UpstreamProvider provider, FederationTransaction transaction, bool forceAuthentication, CancellationToken ct)
    {
        var requestId = $"_{Guid.NewGuid():N}";
        var relayState = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var url = _saml.BuildChallenge(provider, requestId, relayState, forceAuthentication);
        if (url.IsSuccess)
            await _state.SetAsync(SamlStatePurpose, relayState, JsonSerializer.Serialize(transaction with { RequestId = requestId }), _clock.UtcNow.Add(UpstreamLifetime), ct);
        return url;
    }

    public async Task<FederationCompletion> CompleteSamlAsync(CompleteSamlFederationRequest request, string? ipAddress, string? userAgent, CancellationToken ct = default)
    {
        // The ACS is always reached by a browser, so an unknown RelayState goes back to the hosted login.
        var transaction = IsStateValue(request.RelayState) ? ReadTransaction(await _state.TakeAsync(SamlStatePurpose, request.RelayState, ct)) : null;
        if (transaction?.RequestId is null)
            return new FederationCompletion(LoginErrorPath("FEDERATION_STATE_INVALID"), null);

        if (transaction.TestedByUserId is not null)
            return new FederationCompletion(await CompleteOrganizationTestAsync(transaction, FederationProtocol.Saml2,
                provider => _saml.ReadIdentityAsync(provider, transaction.RequestId, request.SamlResponse, ct), ct), null);
        var outcome = await AuthenticateSamlAsync(transaction, request.SamlResponse, ipAddress, userAgent, ct);
        if (transaction.Hosted)
            return new FederationCompletion(await StoreResultAsync(transaction, outcome, ct), null);
        if (!outcome.IsSuccess)
            return new FederationCompletion(null, OperationResult<Contracts.Responses.Auth.AuthResponse>.Failure(outcome.ErrorCode!, outcome.Message!));
        var (user, provider, authentication, _) = outcome.Data!;
        return new FederationCompletion(null, await _auth.CompleteFederatedSignInAsync(user!.Id, provider.ApplicationSystem.Code, authentication, ipAddress, userAgent, ct));
    }

    public async Task<OperationResult<string>> GetSamlMetadataAsync(Guid providerId, CancellationToken ct = default)
    {
        if (!await _db.FederationProviders.AsNoTracking().AnyAsync(item => item.Id == providerId && item.IsActive && item.Protocol == FederationProtocol.Saml2, ct) || !_saml.TryLocalSigningCertificate(out var certificate))
            return OperationResult<string>.Failure("SAML_NOT_CONFIGURED", "Active SAML provider and signing certificate are required.");
        var publicCertificate = Convert.ToBase64String(certificate!.Export(X509ContentType.Cert));
        var keyInfo = $"""<ds:KeyInfo xmlns:ds="http://www.w3.org/2000/09/xmldsig#"><ds:X509Data><ds:X509Certificate>{publicCertificate}</ds:X509Certificate></ds:X509Data></ds:KeyInfo>""";
        var metadata = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <md:EntityDescriptor xmlns:md="urn:oasis:names:tc:SAML:2.0:metadata" entityID="{XmlEscape(_samlSettings.EntityId)}">
              <md:SPSSODescriptor AuthnRequestsSigned="true" WantAssertionsSigned="true" protocolSupportEnumeration="urn:oasis:names:tc:SAML:2.0:protocol">
                <md:KeyDescriptor use="signing">{keyInfo}</md:KeyDescriptor>
                <md:KeyDescriptor use="encryption">{keyInfo}
                  <md:EncryptionMethod Algorithm="http://www.w3.org/2009/xmlenc11#aes256-gcm" />
                  <md:EncryptionMethod Algorithm="http://www.w3.org/2001/04/xmlenc#aes256-cbc" />
                  <md:EncryptionMethod Algorithm="http://www.w3.org/2001/04/xmlenc#rsa-oaep-mgf1p" />
                </md:KeyDescriptor>
                <md:NameIDFormat>urn:oasis:names:tc:SAML:1.1:nameid-format:emailAddress</md:NameIDFormat>
                <md:AssertionConsumerService Binding="urn:oasis:names:tc:SAML:2.0:bindings:HTTP-POST" Location="{XmlEscape(_samlSettings.AssertionConsumerServiceUrl)}" index="0" isDefault="true" />
              </md:SPSSODescriptor>
            </md:EntityDescriptor>
            """;
        return OperationResult<string>.Success(metadata);
    }

    private async Task<OperationResult<FederatedAuthentication>> AuthenticateSamlAsync(FederationTransaction transaction, string samlResponse, string? ipAddress, string? userAgent, CancellationToken ct)
    {
        var provider = await _db.FederationProviders.Include(item => item.ApplicationSystem)
            .FirstOrDefaultAsync(item => item.Id == transaction.ProviderId && item.IsActive && item.Protocol == FederationProtocol.Saml2, ct);
        if (provider is null)
            return OperationResult<FederatedAuthentication>.Failure("FEDERATION_PROVIDER_NOT_FOUND", "SAML provider or signing certificate is unavailable.");
        var read = await _saml.ReadIdentityAsync(Upstream(provider), transaction.RequestId!, samlResponse, ct);
        if (!read.IsSuccess)
            return await FailAsync(provider, read.ErrorCode!, read.Message!, "SAML2", ipAddress, userAgent, ct);
        var upstream = read.Data!;
        if (upstream.Email is not { } email)
            return await FailAsync(provider, SamlUpstream.ClaimsIncompleteCode, SamlUpstream.ClaimsIncompleteMessage, "SAML2", ipAddress, userAgent, ct);

        var identity = new FederatedIdentity(upstream.Subject, email, upstream.Name ?? email, upstream.EmailVerified, upstream.MultiFactor, upstream.Groups);
        return await AuthenticateUpstreamIdentityAsync(provider, identity, transaction, "SAML2", ipAddress, userAgent, ct);
    }

    private static string XmlEscape(string value) => System.Security.SecurityElement.Escape(value) ?? string.Empty;
}

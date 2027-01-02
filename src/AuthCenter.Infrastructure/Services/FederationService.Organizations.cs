using System.Security.Cryptography;
using System.Text.Json;
using AuthCenter.Application.Common;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Responses.Federation;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Services.Federation;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using static AuthCenter.Infrastructure.Services.Federation.UpstreamChecks;

namespace AuthCenter.Infrastructure.Services;

/// <summary>
/// The providers of the organizations. Their administrators try them before anybody depends on them: the
/// answer arrives without the cookies of the browser, so it only leaves a result, which whoever started
/// the test takes once from that same browser.
/// </summary>
internal sealed partial class FederationService
{
    /// <summary>Apart from <see cref="ResultPurpose"/>: no result of a test is found as a sign-in or a link, nor one of those as a test.</summary>
    private const string OrganizationTestPurpose = "organization_sign_on_test";

    /// <summary>What a provider answered to a test.</summary>
    /// <param name="Identity">Null if it did not get that far, and then <paramref name="ErrorCode"/> says why.</param>
    internal sealed record OrganizationTestResult(
        string? BindingHash, Guid OrganizationId, Guid ConnectionId, Guid TestedByUserId, UpstreamIdentity? Identity, string? ErrorCode);

    /// <summary>The address to register at the provider of an organization, when <c>Oidc:PublicOrigin</c> is configured.</summary>
    internal string? OrganizationOidcCallbackUrl(Guid organizationId) => HostedOidcCallbackUrl is { } url ? $"{url}/{organizationId}" : null;

    /// <summary>Where to send the browser to try the connection.</summary>
    internal async Task<OperationResult<StartFederationResponse>> StartOrganizationTestAsync(
        OrganizationSignOnConnection connection, Guid userId, string browserBinding, CancellationToken ct)
    {
        var transaction = new FederationTransaction
        {
            Hosted = true,
            BindingHash = HashBinding(browserBinding),
            OrganizationId = connection.OrganizationId,
            ConnectionId = connection.Id,
            TestedByUserId = userId
        };
        var provider = Upstream(connection);
        OperationResult<string> redirect;
        if (connection.Protocol == FederationProtocol.Saml2)
            redirect = await BuildSamlChallengeAsync(provider, transaction, forceAuthentication: false, ct);
        else if (provider.CallbackUrl is null)
            redirect = OperationResult<string>.Failure("FEDERATION_CALLBACK_NOT_HOSTED", "AuthCenter does not know its own public address, which the provider has to answer to.");
        else
            redirect = await BuildOidcChallengeAsync(provider, transaction, loginHint: null, forceAuthentication: false, ct);
        return redirect.IsSuccess
            ? OperationResult<StartFederationResponse>.Success(new StartFederationResponse { RedirectUrl = redirect.Data!, ExpiresIn = (int)UpstreamLifetime.TotalSeconds })
            : OperationResult<StartFederationResponse>.Failure(redirect.ErrorCode!, redirect.Message!);
    }

    /// <summary>Takes the result of a test, if it is of this organization, person and browser.</summary>
    internal async Task<OperationResult<OrganizationTestResult>> TakeOrganizationTestAsync(OrganizationAccess access, string handle, string? browserBinding, CancellationToken ct)
    {
        static OperationResult<OrganizationTestResult> Invalid() =>
            OperationResult<OrganizationTestResult>.Failure("FEDERATION_RESULT_INVALID", "The result of the test expired or was already used.");
        if (string.IsNullOrWhiteSpace(handle) || handle.Length > 100)
            return Invalid();
        var stored = await _state.GetAsync(OrganizationTestPurpose, handle, ct);
        var result = stored is null ? null : JsonSerializer.Deserialize<OrganizationTestResult>(stored);
        if (result is null || result.OrganizationId != access.OrganizationId || result.TestedByUserId != access.UserId)
            return Invalid();
        if (!FixedEquals(result.BindingHash, HashBinding(browserBinding)))
        {
            await _audit.LogAsync("FEDERATION_BINDING_MISMATCH", access.UserId, entityName: nameof(OrganizationSignOn), entityId: access.OrganizationId.ToString(), ct: ct);
            return OperationResult<OrganizationTestResult>.Failure("INTERACTION_BINDING_MISMATCH", "This test was started in a different browser.");
        }
        return await _state.TakeAsync(OrganizationTestPurpose, handle, ct) is null ? Invalid() : OperationResult<OrganizationTestResult>.Success(result);
    }

    /// <summary>Records what the provider answered, and returns the page of the panel that takes it.</summary>
    private async Task<string> CompleteOrganizationTestAsync(
        FederationTransaction transaction, FederationProtocol protocol, Func<UpstreamProvider, Task<OperationResult<UpstreamIdentity>>> read, CancellationToken ct)
    {
        var (organizationId, connectionId) = (transaction.OrganizationId!.Value, transaction.ConnectionId!.Value);
        // As it is now: nobody is visited for what was saved again, switched off or suspended since the test began.
        var connection = !_organizations.SignOnEnabled
            ? null
            : await _db.OrganizationSignOnConnections.AsNoTracking().SingleOrDefaultAsync(item =>
                item.Id == connectionId && item.OrganizationId == organizationId && item.Protocol == protocol &&
                _db.Organizations.Any(organization => organization.Id == organizationId && organization.Status == OrganizationStatus.Active), ct);
        var identity = connection is null
            ? OperationResult<UpstreamIdentity>.Failure("FEDERATION_PROVIDER_NOT_FOUND", "The identity provider is no longer the one that was tested.")
            : await read(Upstream(connection));

        var handle = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var result = new OrganizationTestResult(transaction.BindingHash, organizationId, connectionId, transaction.TestedByUserId!.Value,
            identity.IsSuccess ? identity.Data : null, identity.IsSuccess ? null : identity.ErrorCode);
        await _state.SetAsync(OrganizationTestPurpose, handle, JsonSerializer.Serialize(result), _clock.UtcNow.Add(ResultLifetime), ct);
        return QueryHelpers.AddQueryString($"/empresas/{organizationId}/inicio-de-sesion", "prueba", handle);
    }

    private UpstreamProvider Upstream(OrganizationSignOnConnection connection) => new(
        connection.Id, connection.Protocol, connection.Issuer, DiscoveryEndpoint: null, connection.ClientId, OrganizationOidcCallbackUrl(connection.OrganizationId),
        connection.ProtectedClientSecret, connection.SamlSingleSignOnUrl, connection.SamlSigningCertificatePem, GroupsClaim: null,
        FederationMetadataCache.OrganizationHttpClientName);
}

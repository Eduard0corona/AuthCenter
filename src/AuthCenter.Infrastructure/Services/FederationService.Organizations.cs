using System.Security.Cryptography;
using System.Text.Json;
using AuthCenter.Application.Common;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Federation;
using AuthCenter.Contracts.Responses.Federation;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Services.Federation;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using static AuthCenter.Infrastructure.Services.Federation.UpstreamChecks;

namespace AuthCenter.Infrastructure.Services;

/// <summary>
/// The providers of the organizations, for their people to sign in to their applications and for their
/// administrators to try them before. The answer arrives without the cookies of the browser, so it only
/// leaves a result, which whoever started it takes once from that same browser.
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
        return await StartOrganizationAsync(connection, transaction, loginHint: null, forceAuthentication: false, ct);
    }

    private async Task<OperationResult<StartFederationResponse>> StartOrganizationAsync(
        OrganizationSignOnConnection connection, FederationTransaction transaction, string? loginHint, bool forceAuthentication, CancellationToken ct)
    {
        var provider = Upstream(connection);
        OperationResult<string> redirect;
        if (connection.Protocol == FederationProtocol.Saml2)
            redirect = await BuildSamlChallengeAsync(provider, transaction, forceAuthentication, ct);
        else if (provider.CallbackUrl is null)
            redirect = OperationResult<string>.Failure("FEDERATION_CALLBACK_NOT_HOSTED", "AuthCenter does not know its own public address, which the provider has to answer to.");
        else
            redirect = await BuildOidcChallengeAsync(provider, transaction, loginHint, forceAuthentication, ct);
        return redirect.IsSuccess
            ? OperationResult<StartFederationResponse>.Success(new StartFederationResponse { RedirectUrl = redirect.Data!, ExpiresIn = (int)UpstreamLifetime.TotalSeconds })
            : OperationResult<StartFederationResponse>.Failure(redirect.ErrorCode!, redirect.Message!);
    }

    /// <summary>Where to send the browser of somebody who signs in to an application of the organization.</summary>
    private async Task<OperationResult<StartFederationResponse>> StartOrganizationSignInAsync(
        OrganizationSignOnConnection connection, HostedTarget target, string bindingHash, StartFederationRequest request, FederationCaller caller, CancellationToken ct)
    {
        var started = await StartOrganizationAsync(connection, new FederationTransaction
        {
            Hosted = true,
            BindingHash = bindingHash,
            InteractionId = target.InteractionId,
            ApplicationCode = target.ApplicationCode,
            ReturnUrl = target.InteractionId is null ? LocalReturnUrl(request.ReturnUrl) : null,
            OrganizationId = connection.OrganizationId,
            ConnectionId = connection.Id
        }, string.IsNullOrWhiteSpace(request.LoginHint) ? target.LoginHint : request.LoginHint.Trim(), target.ForceAuthentication, ct);
        if (started.IsSuccess)
        {
            await LogOrganizationAsync("FEDERATION_LOGIN_STARTED", connection.OrganizationId, null, target.ApplicationCode, caller.IpAddress, caller.UserAgent,
                new { protocol = connection.Protocol.ToString(), authorizationRequest = target.InteractionId is not null }, ct);
        }
        return started;
    }

    /// <summary>The answer of the provider of an organization, to a test or to a sign-in, which share nothing of what comes out.</summary>
    private Task<string> CompleteOrganizationAsync(
        FederationTransaction transaction, FederationProtocol protocol, Func<UpstreamProvider, Task<OperationResult<UpstreamIdentity>>> read, string? ipAddress, string? userAgent, CancellationToken ct) =>
        transaction.TestedByUserId is not null
            ? CompleteOrganizationTestAsync(transaction, protocol, read, ct)
            : CompleteOrganizationSignInAsync(transaction, protocol, read, ipAddress, userAgent, ct);

    private async Task<string> CompleteOrganizationSignInAsync(
        FederationTransaction transaction, FederationProtocol protocol, Func<UpstreamProvider, Task<OperationResult<UpstreamIdentity>>> read, string? ipAddress, string? userAgent, CancellationToken ct)
    {
        var outcome = await AuthenticateOrganizationAsync(transaction, protocol, read, ct);
        var organizationId = transaction.OrganizationId!.Value;
        if (outcome.IsSuccess)
        {
            await LogOrganizationAsync("FEDERATION_LOGIN_SUCCESS", organizationId, outcome.Data!.User!.Id, transaction.ApplicationCode, ipAddress, userAgent,
                new { protocol = protocol.ToString(), amr = outcome.Data.Authentication.MethodsValue }, ct);
        }
        else
        {
            await LogOrganizationAsync("FEDERATION_LOGIN_FAILED", organizationId, null, transaction.ApplicationCode, ipAddress, userAgent, new { protocol = protocol.ToString(), reason = outcome.ErrorCode }, ct);
        }
        return await StoreResultAsync(transaction, outcome, ct);
    }

    /// <summary>Who came, and that it was this organization that said so, for a day from now.</summary>
    private async Task<OperationResult<FederatedAuthentication>> AuthenticateOrganizationAsync(
        FederationTransaction transaction, FederationProtocol protocol, Func<UpstreamProvider, Task<OperationResult<UpstreamIdentity>>> read, CancellationToken ct)
    {
        var organizationId = transaction.OrganizationId!.Value;
        // As it is now: nobody is visited for a provider that was changed, switched off or suspended since.
        var connection = await OrganizationSignOnRules.LiveAsync(_db, _organizations, organizationId, ct);
        var application = await _db.ApplicationSystems.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Code == transaction.ApplicationCode && item.OrganizationId == organizationId && item.IsActive, ct);
        if (connection is null || connection.Id != transaction.ConnectionId || connection.Protocol != protocol || application is null)
            return OperationResult<FederatedAuthentication>.Failure("FEDERATION_PROVIDER_NOT_FOUND", "The identity provider is no longer available for this application.");

        var identity = await read(Upstream(connection));
        if (!identity.IsSuccess)
            return OperationResult<FederatedAuthentication>.Failure(identity.ErrorCode!, identity.Message!);
        var organization = await _db.Organizations.AsNoTracking().SingleAsync(item => item.Id == organizationId, ct);
        var user = await _organizationIdentities.ResolveAsync(organization, application, connection, identity.Data!, ct);
        if (!user.IsSuccess)
            return OperationResult<FederatedAuthentication>.Failure(user.ErrorCode!, user.Message!);

        // The organization says it, and only for its own applications: the answers do not always tell.
        var countsAsSecondFactor = await _db.OrganizationSignOns.AnyAsync(item => item.OrganizationId == organizationId && item.CountsAsSecondFactor, ct);
        var authentication = countsAsSecondFactor ? AuthenticationContext.FederatedWithSecondFactor : AuthenticationContext.Federated;
        return OperationResult<FederatedAuthentication>.Success(new FederatedAuthentication(user.Data, connection.Id, application.Code,
            authentication with { OrganizationId = organizationId, OrganizationSessionEndsAt = _clock.UtcNow + RefreshTokenService.OrganizationSessionLifetime }));
    }

    private Task LogOrganizationAsync(string action, Guid organizationId, Guid? userId, string? applicationCode, string? ipAddress, string? userAgent, object metadata, CancellationToken ct) =>
        _audit.LogAsync(action, userId, applicationCode, nameof(OrganizationSignOn), organizationId.ToString(), ipAddress, userAgent, metadata, ct, organizationId);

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

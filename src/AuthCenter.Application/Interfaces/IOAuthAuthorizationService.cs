using AuthCenter.Application.Common;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.OAuth;
using AuthCenter.Contracts.Responses.OAuth;

namespace AuthCenter.Application.Interfaces;

public interface IOAuthAuthorizationService
{
    Task<OperationResult<AuthorizationEndpointResult>> InitiateAuthorizationAsync(AuthorizeRequest request, AuthorizationCaller caller, CancellationToken ct = default);
    Task<OperationResult<OAuthInteractionContextResponse>> GetInteractionContextAsync(string interactionId, string? browserBinding, CancellationToken ct = default);
    Task<OperationResult<OAuthInteractionResponse>> GetInteractionAsync(string interactionId, AuthorizationCaller caller, CancellationToken ct = default);

    /// <summary>
    /// The application an unfinished interaction signs in to, read only by the browser that
    /// started it; the hosted login uses it to send the user to an upstream provider.
    /// </summary>
    Task<InteractionTarget?> GetInteractionTargetAsync(string interactionId, string? browserBinding, CancellationToken ct = default);
    Task<OperationResult<AuthorizationResponse>> CompleteAuthorizationAsync(CompleteAuthorizationRequest request, AuthorizationCaller caller, CancellationToken ct = default);

    /// <summary>
    /// Reports whether the caller's session must be strengthened (MFA or passkey) before the
    /// interaction can be completed for the client's application.
    /// </summary>
    Task<OperationResult<StepUpRequirement>> GetStepUpRequirementAsync(string interactionId, AuthorizationCaller caller, CancellationToken ct = default);

    /// <summary>Keeps a response for the browser to come for it.</summary>
    /// <param name="applicationName">Of the application that gets it, if the browser is to be told where it goes first.</param>
    Task<string> StorePendingResponseAsync(AuthorizationResponse response, string? browserBinding, string? applicationName, TimeSpan lifetime, CancellationToken ct = default);

    /// <summary>Where such a response goes, without spending it; null once it expired or was delivered, and for another browser.</summary>
    Task<PendingDestination?> GetPendingDestinationAsync(string responseId, string? browserBinding, CancellationToken ct = default);
    Task<AuthorizationResponse?> TakePendingResponseAsync(string responseId, string? browserBinding, CancellationToken ct = default);
    Task<OperationResult<OAuthTokenResponse>> ExchangeCodeAsync(OAuthTokenRequest request, CancellationToken ct = default);
    Task<OperationResult<OAuthTokenResponse>> ClientCredentialsAsync(OAuthTokenRequest request, CancellationToken ct = default);
    Task<OperationResult<OAuthTokenResponse>> RefreshOAuthTokenAsync(OAuthTokenRequest request, CancellationToken ct = default);

    /// <summary>RFC 8693: an API exchanges the user's token it received for a token to another API.</summary>
    Task<OperationResult<OAuthTokenResponse>> TokenExchangeAsync(OAuthTokenRequest request, CancellationToken ct = default);

    /// <summary>RFC 7662 token introspection for an authenticated confidential client.</summary>
    Task<OperationResult<OAuthIntrospectionResponse>> IntrospectAsync(OAuthIntrospectionRequest request, CancellationToken ct = default);
    Task<OperationResult> RevokeTokenAsync(OAuthRevocationRequest request, CancellationToken ct = default);
    Task<OperationResult<OAuthUserInfoResponse>> GetUserInfoAsync(Guid userId, string clientId, Guid? sessionId, IList<string> scopes, CancellationToken ct = default);
    Task<IReadOnlyList<OAuthConsentGrantDto>> GetConsentGrantsAsync(Guid userId, CancellationToken ct = default);
    Task<OperationResult> RevokeConsentGrantAsync(Guid userId, Guid grantId, CancellationToken ct = default);
}

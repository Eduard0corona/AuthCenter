using AuthCenter.Application.Common;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses.Federation;
using AuthCenter.Contracts.Responses.Organizations;

namespace AuthCenter.Application.Interfaces;

/// <summary>
/// The identity provider of an organization: how it is prepared, tried and turned on. The caller has
/// already been authorized; changes check it again under a lock and, if people notice them, are told to every
/// administrator. While AuthCenter does not offer it, only discarding a draft and turning it off go on: the
/// rest answers SIGN_ON_NOT_AVAILABLE.
/// </summary>
public interface IOrganizationSignOnService
{
    /// <summary>Never the secret, to anybody.</summary>
    Task<OrganizationSignOnDto> GetAsync(OrganizationAccess access, CancellationToken ct = default);

    /// <summary>
    /// Prepares a provider, in place of the one that was being prepared; the one that works stays. Without a
    /// secret, or a certificate, the stored one goes on only for the same provider. INVALID_SIGN_ON_CONNECTION.
    /// </summary>
    Task<OperationResult<OrganizationSignOnDto>> SaveConnectionAsync(OrganizationAccess access, SaveSignOnConnectionRequest request, CancellationToken ct = default);

    /// <summary>
    /// Forgets the provider that was being prepared, its secret included. The one that works, or worked, stays
    /// as it is, on or off. SIGN_ON_NOT_CONFIGURED if there is none being prepared.
    /// </summary>
    Task<OperationResult<OrganizationSignOnDto>> DiscardDraftAsync(OrganizationAccess access, CancellationToken ct = default);

    /// <summary>
    /// Where to send the browser to try the provider being prepared or, without one, the one that works.
    /// SIGN_ON_NOT_CONFIGURED without either, or why the provider cannot be asked.
    /// </summary>
    Task<OperationResult<StartFederationResponse>> StartTestAsync(OrganizationAccess access, string browserBinding, CancellationToken ct = default);

    /// <summary>
    /// What came of a test, told once, to who started it and in the same browser. It succeeds too when the
    /// test did not, and says why. It signs nobody in.
    /// </summary>
    Task<OperationResult<SignOnTestDto>> CompleteTestAsync(OrganizationAccess access, string handle, string? browserBinding, CancellationToken ct = default);

    /// <summary>
    /// Turns on the provider being prepared, in place of the one that worked, or that one again if it was off.
    /// SIGN_ON_NOT_CONFIGURED, SIGN_ON_NEEDS_DOMAIN, SIGN_ON_NOT_TESTED, or APPLICATION_NOT_FOUND if one of
    /// them is not of the organization.
    /// </summary>
    Task<OperationResult<OrganizationSignOnDto>> ActivateAsync(OrganizationAccess access, SignOnOptionsRequest request, CancellationToken ct = default);

    /// <summary>Of an active one: SIGN_ON_NOT_CONFIGURED if it is off.</summary>
    Task<OperationResult<OrganizationSignOnDto>> ChangeOptionsAsync(OrganizationAccess access, SignOnOptionsRequest request, CancellationToken ct = default);

    /// <summary>Everybody signs in as before. What was set up stays, to turn it on again.</summary>
    Task<OperationResult<OrganizationSignOnDto>> DeactivateAsync(OrganizationAccess access, CancellationToken ct = default);
}

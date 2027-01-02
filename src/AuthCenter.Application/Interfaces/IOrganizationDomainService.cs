using AuthCenter.Application.Common;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses.Organizations;

namespace AuthCenter.Application.Interfaces;

/// <summary>
/// The domains of an organization, and how it proves that they are its own. The caller has already
/// been authorized; changes check it again under a lock. A domain of another organization is one that
/// does not exist: DOMAIN_NOT_FOUND.
/// </summary>
public interface IOrganizationDomainService
{
    Task<OrganizationDomainListDto> GetAsync(OrganizationAccess access, CancellationToken ct = default);

    /// <summary>Adds it and says which record proves it. Several organizations may add the same one.</summary>
    Task<OperationResult<OrganizationDomainDto>> AddAsync(OrganizationAccess access, AddOrganizationDomainRequest request, CancellationToken ct = default);

    /// <summary>
    /// Looks for the record now. Only finding it changes anything: DOMAIN_RECORD_NOT_FOUND and
    /// DOMAIN_LOOKUP_FAILED take nothing from a domain, verified or not. DOMAIN_RECORD_NAME_REPEATED when
    /// the record is there with the domain twice in its name, because the provider adds it by itself: the
    /// details give the name to type there. DOMAIN_UNAVAILABLE while a suspended organization holds it, one
    /// above it or one below it.
    /// </summary>
    Task<OperationResult<OrganizationDomainDto>> CheckAsync(OrganizationAccess access, Guid domainId, CancellationToken ct = default);

    /// <summary>
    /// DOMAIN_IN_USE while an application in production has an address that no other verified domain covers;
    /// SIGN_ON_IN_USE if it is the last verified one and the organization signs in with its own identity provider.
    /// </summary>
    Task<OperationResult> RemoveAsync(OrganizationAccess access, Guid domainId, CancellationToken ct = default);
}

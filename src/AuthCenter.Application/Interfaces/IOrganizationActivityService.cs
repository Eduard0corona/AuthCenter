using AuthCenter.Application.Models;
using AuthCenter.Contracts.Responses.Organizations;

namespace AuthCenter.Application.Interfaces;

/// <summary>What an organization sees of its own activity. The caller has already been authorized.</summary>
public interface IOrganizationActivityService
{
    /// <summary>A page of events, the newest first; null if the organization does not have the application.</summary>
    /// <param name="applicationId">Only the events of this application; all of them if it is null.</param>
    /// <param name="before">What the page before gave; the first page if it is empty, and an empty one if it is anything else.</param>
    Task<OrganizationActivityDto?> GetAsync(OrganizationAccess access, Guid? applicationId, string? before, CancellationToken ct = default);
}

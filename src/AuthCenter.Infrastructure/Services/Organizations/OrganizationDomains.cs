using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>What the domains of an organization are worth to its applications.</summary>
internal static class OrganizationDomains
{
    /// <summary>The names of those that count as proven now.</summary>
    public static async Task<List<string>> VerifiedAsync(AuthCenterDbContext db, Guid organizationId, CancellationToken ct) =>
        (await db.OrganizationDomains.AsNoTracking().Where(domain => domain.OrganizationId == organizationId).ToListAsync(ct))
        .Where(domain => domain.State == OrganizationDomainState.Verified).Select(domain => domain.Name).ToList();
}

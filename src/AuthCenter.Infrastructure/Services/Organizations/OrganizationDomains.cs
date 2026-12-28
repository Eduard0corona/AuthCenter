using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>What the domains of an organization are worth to its applications.</summary>
internal static class OrganizationDomains
{
    /// <summary>How long after the DNS said something of a proven domain it is asked again.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromDays(7);

    /// <summary>The names of those that count as proven now.</summary>
    public static async Task<List<string>> VerifiedAsync(AuthCenterDbContext db, Guid organizationId, CancellationToken ct) =>
        (await db.OrganizationDomains.AsNoTracking().Where(domain => domain.OrganizationId == organizationId).ToListAsync(ct))
        .Where(domain => domain.State == OrganizationDomainState.Verified).Select(domain => domain.Name).ToList();

    /// <summary>
    /// The names of the applications in production with an address in this domain and in no other
    /// verified one. Those that are off count, because they can be turned on; and so does a domain that
    /// was lost, because it is the one to recover.
    /// </summary>
    public static async Task<List<string>> ApplicationsThatNeedAsync(AuthCenterDbContext db, OrganizationDomain domain, CancellationToken ct)
    {
        // It never let anything into production.
        if (domain.State == OrganizationDomainState.Pending)
            return [];
        var others = (await VerifiedAsync(db, domain.OrganizationId, ct)).Where(name => name != domain.Name).ToList();
        var clients = await db.OAuthClients.AsNoTracking().Include(client => client.ApplicationSystem).ThenInclude(application => application.BrandingSettings)
            .Where(client => client.ApplicationSystem.OrganizationId == domain.OrganizationId)
            .OrderBy(client => client.ApplicationSystem.Name)
            .ToListAsync(ct);
        return clients
            .Where(client => !ExternalApplications.IsInTesting(client.ApplicationSystem) && ProductionRules.Addresses(client, client.ApplicationSystem.BrandingSettings)
                .Any(address => ProductionRules.DomainOf(address, [domain.Name]) is not null && ProductionRules.DomainOf(address, others) is null))
            .Select(client => client.ApplicationSystem.Name)
            .ToList();
    }
}

using AuthCenter.Domain.Common;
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

    /// <summary>And after it did not answer.</summary>
    public static readonly TimeSpan RetryInterval = TimeSpan.FromDays(1);

    /// <summary>How many checks in a row without the record lose a domain.</summary>
    public const int MissesToLose = 3;

    /// <summary>From this long without an answer, not answering is as good as not having the record.</summary>
    private static readonly TimeSpan SilenceAllowed = TimeSpan.FromDays(30);

    /// <summary>From when a check without an answer counts as one that did not find the record.</summary>
    public static DateTime SilenceCountsFrom(OrganizationDomain domain, Organization organization) =>
        // Nobody asked while the organization was suspended or closed: that is no silence.
        Later(domain.AnsweredAt!.Value, organization.StatusChangedAt ?? DateTime.MinValue) + SilenceAllowed;

    /// <summary>
    /// When a verified domain with misses will be lost if the DNS goes on as it is, which is one check a
    /// week from the next one that counts. Null if it has none, or if nobody checks it.
    /// </summary>
    public static DateTime? LosesOn(OrganizationDomain domain, Organization organization, DateTime now)
    {
        if (domain is not { State: OrganizationDomainState.Verified, FailedChecks: > 0 } || organization.Status != OrganizationStatus.Active)
            return null;
        var answeredAt = domain.AnsweredAt!.Value;
        var next = domain.NextCheckAt!.Value;
        // After an answer it is a week later. Whoever claims that check puts it off by an hour, which says
        // nothing; only a silence puts it off by a day.
        var nextThatCounts = next < answeredAt + CheckInterval + RetryInterval
            ? answeredAt + CheckInterval
            : Later(next, SilenceCountsFrom(domain, organization));
        return Later(nextThatCounts, now) + (MissesToLose - domain.FailedChecks - 1) * CheckInterval;
    }

    private static DateTime Later(DateTime one, DateTime other) => one > other ? one : other;

    /// <summary>The names of those that count as proven now.</summary>
    public static async Task<List<string>> VerifiedAsync(AuthCenterDbContext db, Guid organizationId, CancellationToken ct) =>
        (await db.OrganizationDomains.AsNoTracking().Where(domain => domain.OrganizationId == organizationId).ToListAsync(ct))
        .Where(domain => domain.State == OrganizationDomainState.Verified).Select(domain => domain.Name).ToList();

    /// <summary>Whether the addresses of this domain are in another verified one, which is above it.</summary>
    public static async Task<bool> IsCoveredByAnotherAsync(AuthCenterDbContext db, OrganizationDomain domain, CancellationToken ct) =>
        (await VerifiedBesidesAsync(db, domain, ct)).Exists(name => DomainNames.Covers(name, domain.Name));

    private static async Task<List<string>> VerifiedBesidesAsync(AuthCenterDbContext db, OrganizationDomain domain, CancellationToken ct) =>
        (await VerifiedAsync(db, domain.OrganizationId, ct)).Where(name => name != domain.Name).ToList();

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
        var others = await VerifiedBesidesAsync(db, domain, ct);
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

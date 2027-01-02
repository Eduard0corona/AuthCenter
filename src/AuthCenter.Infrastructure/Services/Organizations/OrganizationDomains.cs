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

    /// <summary>A check that is later than this was not made because the review was stopped, or had nobody to ask for.</summary>
    private static readonly TimeSpan Lateness = TimeSpan.FromDays(3);

    /// <summary>From when a check without an answer counts as one that did not find the record.</summary>
    public static DateTime SilenceCountsFrom(DateTime answeredAt, Organization organization) =>
        // Nobody asked while the organization was suspended or closed: that is no silence.
        Later(answeredAt, organization.StatusChangedAt ?? DateTime.MinValue) + SilenceAllowed;

    /// <summary>
    /// What <see cref="OrganizationDomain.AnsweredAt"/> has to be if the DNS is asked now, so that its
    /// silence does not count the time in which nobody asked. The first check after an answer is always
    /// taken for one on time. One in a silence, only if it is very late, and then for the second of a new silence.
    /// </summary>
    public static DateTime AnsweredAtIfAsked(OrganizationDomain domain, DateTime now)
    {
        var answeredAt = domain.AnsweredAt!.Value;
        if (!IsSilent(domain))
            return Later(answeredAt, now - CheckInterval);
        return now - domain.NextCheckAt!.Value > Lateness ? now - CheckInterval - RetryInterval : answeredAt;
    }

    /// <summary>
    /// Has the verified domains of an organization that comes back from being suspended or closed checked in
    /// the next round. The misses from before are forgiven, unless its check is later than the weeks of
    /// misses that lose a domain: they have already passed without anybody asking, and the first miss loses
    /// it. The check stays due since before the stop, whatever changes of status there were in it.
    /// </summary>
    public static async Task StartAgainAsync(AuthCenterDbContext db, Guid organizationId, DateTime now, CancellationToken ct)
    {
        var domains = await db.OrganizationDomains
            .Where(domain => domain.OrganizationId == organizationId && domain.VerifiedAt != null && domain.LostAt == null)
            .ToListAsync(ct);
        foreach (var domain in domains)
        {
            domain.FailedChecks = now - domain.NextCheckAt > MissesToLose * CheckInterval ? MissesToLose - 1 : 0;
            // As if the check that is due now were on time: a silence before the stop, or in it, is over.
            domain.AnsweredAt = Later(domain.AnsweredAt!.Value, now - CheckInterval);
            // One that is already due says since when, in case the organization stops again before it is made.
            if (domain.NextCheckAt > now)
                domain.NextCheckAt = now;
        }
    }

    /// <summary>
    /// When a verified domain with misses will be lost if the DNS goes on as it is, which is one check a
    /// week from the next one that counts. Null if it has none, or if nobody checks it. A check under way
    /// does not change it, but for the hour that it may take.
    /// </summary>
    public static DateTime? LosesOn(OrganizationDomain domain, Organization organization, DateTime now)
    {
        if (domain is not { State: OrganizationDomainState.Verified, FailedChecks: > 0 } || organization.Status != OrganizationStatus.Active)
            return null;
        var answeredAt = AnsweredAtIfAsked(domain, now);
        var nextThatCounts = IsSilent(domain) ? Later(domain.NextCheckAt!.Value, SilenceCountsFrom(answeredAt, organization)) : answeredAt + CheckInterval;
        return Later(nextThatCounts, now) + (MissesToLose - domain.FailedChecks - 1) * CheckInterval;
    }

    /// <summary>
    /// Whether the DNS did not answer the last time. After an answer the next check is a week later, and
    /// an hour more while somebody makes it; only a silence puts it off by a day.
    /// </summary>
    private static bool IsSilent(OrganizationDomain domain) => domain.NextCheckAt >= domain.AnsweredAt + CheckInterval + RetryInterval;

    private static DateTime Later(DateTime one, DateTime other) => one > other ? one : other;

    /// <summary>Those that count as proven now, for the database: as <see cref="OrganizationDomain.State"/> says it.</summary>
    public static IQueryable<OrganizationDomain> Verified(AuthCenterDbContext db) => db.OrganizationDomains.Where(domain => domain.VerifiedAt != null && domain.LostAt == null);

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
        // It lets nothing into production, now or, unless an operator freed it (RUNBOOKS.md), ever.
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

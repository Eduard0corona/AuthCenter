using AuthCenter.Domain.Common;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>
/// Remembers which accesses were those of the people of an organization when an account changes its address,
/// keeping only the domain of the one that goes. Part of every save, so whoever changes it, and however, does it in the same one.
/// </summary>
internal static class OrganizationAddresses
{
    public static async Task RememberAsync(AuthCenterDbContext db, CancellationToken ct)
    {
        // Identity marks every property as modified, so the values are compared. A deleted account enters nowhere.
        var changes = db.ChangeTracker.Entries<ApplicationUser>()
            .Where(entry => entry.State == EntityState.Modified && entry.Entity.DeletedAt is null)
            .Select(entry => (entry.Entity.Id, Old: entry.Property(user => user.Email).OriginalValue, New: entry.Entity.Email))
            .Where(change => !string.Equals(change.Old, change.New, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var (userId, old, _) in changes)
        {
            if (FederationDomains.OfEmail(old) is not { } domain)
                continue;
            // Whether or not the organization has a sign-on yet: it may require one later.
            var accesses = await db.UserApplicationAccesses
                .Where(access => access.UserId == userId && access.ApplicationSystem.OrganizationId != null)
                .Select(access => new { Access = access, OrganizationId = access.ApplicationSystem.OrganizationId!.Value })
                .ToListAsync(ct);
            foreach (var organization in accesses.GroupBy(item => item.OrganizationId, item => item.Access))
            {
                // One from outside says nothing: what was kept before still does.
                if (!(await OrganizationDomains.VerifiedAsync(db, organization.Key, ct)).Exists(verified => DomainNames.Covers(verified, domain)))
                    continue;
                foreach (var access in organization)
                    access.FormerOrganizationDomain = domain;
            }
        }
    }
}

using AuthCenter.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>The names of the organizations that own some applications, for whoever lists them.</summary>
internal static class OrganizationNames
{
    public static async Task<IReadOnlyDictionary<Guid, string>> OrganizationNamesAsync(
        this AuthCenterDbContext db, IEnumerable<Guid?> organizationIds, CancellationToken ct)
    {
        var ids = organizationIds.OfType<Guid>().Distinct().ToList();
        return ids.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Organizations.Where(organization => ids.Contains(organization.Id)).ToDictionaryAsync(organization => organization.Id, organization => organization.Name, ct);
    }

    /// <summary>The name of the owner, or null for an internal application.</summary>
    public static string? Of(this IReadOnlyDictionary<Guid, string> names, Guid? organizationId) =>
        organizationId is { } id ? names.GetValueOrDefault(id) : null;
}

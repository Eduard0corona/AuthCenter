using System.Reflection;
using AuthCenter.Application.Common.Exceptions;
using AuthCenter.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace AuthCenter.Infrastructure.Persistence;

/// <summary>
/// Keeps the administration console and SCIM from changing the applications an organization owns.
/// While enforced, no save may add, change or remove such an application or anything that belongs to
/// one. The state follows the asynchronous flow of the request, because the context is pooled and
/// cannot take dependencies of a request.
/// </summary>
public static class ExternalApplicationWriteGuard
{
    private const string ApplicationId = nameof(OAuthClient.ApplicationSystemId);

    /// <summary>
    /// What belongs to an application and is still written. Anything else, new entities included, is refused.
    /// </summary>
    private static readonly HashSet<Type> Exempt =
    [
        // The diagnostics of every SCIM request made with a token of the application, refused ones included.
        typeof(ScimRequestLog)
    ];

    private static readonly MethodInfo OwnersMethod = typeof(ExternalApplicationWriteGuard).GetMethod(nameof(Owners), BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly AsyncLocal<Scope?> Current = new();

    /// <summary>Refuses changes to external applications until disposed.</summary>
    public static IDisposable Enforce() => new Scope(enforced: true);

    /// <summary>Accepts them again, inside <see cref="Enforce"/>, for an operation that is entitled to make them.</summary>
    public static IDisposable Allow() => new Scope(enforced: false);

    private static bool IsEnforced
    {
        get
        {
            // Work that outlives its request keeps the scopes it started with: the ones that ended do not count.
            var scope = Current.Value;
            while (scope is { Ended: true })
                scope = scope.Outer;
            return scope is { Enforced: true };
        }
    }

    /// <summary>
    /// For operations that write something before they save the change, or besides it: refuses it
    /// while there is still nothing to undo.
    /// </summary>
    internal static void EnsureWritable(ApplicationSystem? application)
    {
        if (IsEnforced && application?.OrganizationId is not null)
            throw new ExternalApplicationReadOnlyException();
    }

    /// <summary>Refuses the pending changes of the context if any of them is to an external application.</summary>
    internal static async Task CheckAsync(AuthCenterDbContext db, CancellationToken ct)
    {
        if (!IsEnforced)
            return;

        var applicationIds = new HashSet<Guid>();
        var newApplicationIds = new HashSet<Guid>();
        var principals = new Dictionary<IEntityType, HashSet<Guid>>();
        foreach (var entry in db.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted) || Exempt.Contains(entry.Metadata.ClrType))
                continue;
            if (entry.Entity is ApplicationSystem application)
            {
                if (application.OrganizationId is not null || entry.Property(nameof(ApplicationSystem.OrganizationId)).OriginalValue is not null)
                    throw new ExternalApplicationReadOnlyException();
                if (entry.State == EntityState.Added)
                    newApplicationIds.Add(application.Id);
            }
            else if (entry.Metadata.FindProperty(ApplicationId) is { } property)
            {
                applicationIds.UnionWith(Values(entry, property));
            }
            else
            {
                // Linked to an application through something else of it: a role, an API, a review...
                foreach (var foreignKey in entry.Metadata.GetForeignKeys())
                {
                    if (foreignKey.Properties is not [{ } reference] || foreignKey.PrincipalEntityType.FindProperty(ApplicationId) is null)
                        continue;
                    if (!principals.TryGetValue(foreignKey.PrincipalEntityType, out var ids))
                        principals[foreignKey.PrincipalEntityType] = ids = [];
                    ids.UnionWith(Values(entry, reference));
                }
            }
        }

        applicationIds.ExceptWith(newApplicationIds);
        IQueryable<Guid?>? owners = null;
        foreach (var (type, ids) in principals.Where(item => item.Value.Count > 0))
        {
            var more = (IQueryable<Guid?>)OwnersMethod.MakeGenericMethod(type.ClrType).Invoke(null, [db, type.FindPrimaryKey()!.Properties[0].Name, ids])!;
            owners = owners is null ? more : owners.Concat(more);
        }
        if (applicationIds.Count == 0 && owners is null)
            return;

        var external = db.ApplicationSystems.Where(application => application.OrganizationId != null);
        external = owners is null
            ? external.Where(application => applicationIds.Contains(application.Id))
            : external.Where(application => applicationIds.Contains(application.Id) || owners.Contains(application.Id));
        if (await external.AnyAsync(ct))
            throw new ExternalApplicationReadOnlyException();
    }

    /// <summary>Where it points to and where it pointed to: moving something away from an application changes it too.</summary>
    private static IEnumerable<Guid> Values(EntityEntry entry, IProperty property)
    {
        var value = entry.Property(property);
        return new[] { value.OriginalValue, value.CurrentValue }.OfType<Guid>();
    }

    private static IQueryable<Guid?> Owners<T>(AuthCenterDbContext db, string key, HashSet<Guid> ids) where T : class =>
        db.Set<T>().IgnoreQueryFilters().Where(item => ids.Contains(EF.Property<Guid>(item, key))).Select(item => EF.Property<Guid?>(item, ApplicationId));

    private sealed class Scope : IDisposable
    {
        private volatile bool _ended;

        public Scope(bool enforced)
        {
            Enforced = enforced;
            Outer = Current.Value;
            Current.Value = this;
        }

        public bool Enforced { get; }
        public Scope? Outer { get; }
        public bool Ended => _ended;

        public void Dispose()
        {
            _ended = true;
            if (Current.Value == this)
                Current.Value = Outer;
        }
    }
}

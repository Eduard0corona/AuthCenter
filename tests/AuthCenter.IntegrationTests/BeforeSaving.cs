using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AuthCenter.IntegrationTests;

/// <summary>Does something else first, once, when a context is about to save what <see cref="When"/> looks for.</summary>
internal sealed class BeforeSaving : SaveChangesInterceptor
{
    public Func<DbContext, bool> When { get; set; } = _ => false;
    public Func<Task>? Next { get; set; }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (Next is { } next && When(eventData.Context!))
        {
            Next = null;
            await next();
        }
        return result;
    }
}

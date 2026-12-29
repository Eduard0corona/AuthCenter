using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AuthCenter.IntegrationTests;

/// <summary>Loses the answer to one commit, after it was made.</summary>
internal sealed class LostCommit : DbTransactionInterceptor
{
    public Func<DbContext, bool>? Next { get; set; }

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (Next is null || !Next(eventData.Context!))
            return Task.CompletedTask;
        Next = null;
        // One of the faults after which EF Core tries again.
        throw new TimeoutException("The answer to the commit was lost.");
    }
}

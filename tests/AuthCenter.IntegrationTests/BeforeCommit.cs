using System.Data.Common;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AuthCenter.IntegrationTests;

/// <summary>Starts something, once, while a transaction that looks for <see cref="When"/> has everything written and nothing committed.</summary>
internal sealed class BeforeCommit : DbTransactionInterceptor
{
    public Func<DbContext, bool> When { get; set; } = _ => false;

    /// <summary>With the number of the session of SQL Server that is about to commit.</summary>
    public Func<int, Task>? Next { get; set; }

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (Next is { } next && When(eventData.Context!))
        {
            Next = null;
            await next(((SqlConnection)transaction.Connection!).ServerProcessId);
        }
        return result;
    }

    /// <summary>Until it is over, or waits for what that session holds.</summary>
    public static async Task UntilItWaitsAsync(WebApplicationFactory<Program> host, int session, Task work)
    {
        while (!work.IsCompleted && await OrganizationTestClients.InDatabaseAsync(host, async db =>
            (await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sys.dm_exec_requests WHERE blocking_session_id = {session}").ToListAsync()).Single()) == 0)
        {
            await Task.Yield();
        }
    }
}

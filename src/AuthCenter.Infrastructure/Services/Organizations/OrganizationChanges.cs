using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>One change of the organization at a time, by who still administers it; saved whole or not at all.</summary>
public sealed class OrganizationChanges(AuthCenterDbContext db, IOrganizationAccessService authorization)
{
    /// <param name="change">Runs with the organization locked, and again from the start after a transient fault: nothing slow, nor any effect outside the database.</param>
    public Task<OperationResult<T>> RunAsync<T>(OrganizationAccess access, Func<Task<OperationResult<T>>> change, CancellationToken ct) =>
        db.RunRetriableAsync(async () =>
        {
            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            await OrganizationLock.AcquireAsync(db, access.OrganizationId, ct);
            var current = await authorization.CheckAsync(access.OrganizationId, access.UserId, OrganizationAccessLevel.Administrator, isChange: true, ct);
            if (!current.IsSuccess)
                return OperationResult<T>.Failure(current.ErrorCode, current.Message);

            var result = await change();
            if (result.IsSuccess && transaction is not null)
                await transaction.CommitAsync(ct);
            return result;
        });
}

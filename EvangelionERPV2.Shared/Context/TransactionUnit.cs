using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace EvangelionERPV2.Shared.Context
{
    /// <summary>
    /// A transaction run under the context's execution strategy, so a retrying strategy replays the
    /// whole unit instead of refusing it. The unit commits itself; leaving without committing rolls
    /// back. A replay starts from an empty change tracker, so the unit loads what it changes.
    /// </summary>
    public static class TransactionUnit
    {
        public static Task<TResult> InTransactionAsync<TResult>(
            this DbContext context,
            Func<IDbContextTransaction, CancellationToken, Task<TResult>> unit,
            CancellationToken cancellationToken,
            IsolationLevel? isolation = null)
        {
            var strategy = context.Database.CreateExecutionStrategy();
            var attempt = 0;

            return strategy.ExecuteAsync(async token =>
            {
                if (attempt++ > 0)
                    context.ChangeTracker.Clear();

                await using var transaction = isolation is { } level
                    ? await context.Database.BeginTransactionAsync(level, token)
                    : await context.Database.BeginTransactionAsync(token);

                return await unit(transaction, token);
            }, cancellationToken);
        }

        public static Task InTransactionAsync(
            this DbContext context,
            Func<IDbContextTransaction, CancellationToken, Task> unit,
            CancellationToken cancellationToken,
            IsolationLevel? isolation = null) =>
            context.InTransactionAsync(async (transaction, token) =>
            {
                await unit(transaction, token);
                return true;
            }, cancellationToken, isolation);
    }
}

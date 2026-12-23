using System.Data;
using EvangelionERPV2.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace EvangelionERPV2.Shared.Context
{
    /// <summary>
    /// A transaction run under the context's execution strategy, so a retrying strategy replays the
    /// whole unit instead of refusing it. A replay starts from an empty change tracker, so the unit
    /// loads what it changes.
    /// <para>
    /// Under a retrying strategy every unit also writes one <see cref="ProcessedMessage"/> row in its
    /// own transaction. When a commit fails, that row tells a unit that rolled back (replay it) from
    /// one that committed and lost the acknowledgement (return its result, do not replay). The key is
    /// the same on every attempt, so its unique index refuses a replay of a unit that did commit.
    /// </para>
    /// </summary>
    public static class TransactionUnit
    {
        public const string MarkerHandler = "transaction-unit";

        /// <param name="unit">
        /// Ends with <c>return await commit(result)</c>. Returning without calling it rolls back.
        /// </param>
        /// <param name="keepTracked">A replay keeps the change tracker, because the unit only saves what it holds.</param>
        public static Task<TResult> InTransactionAsync<TResult>(
            this DbContext context,
            Func<Func<TResult, Task<TResult>>, CancellationToken, Task<TResult>> unit,
            CancellationToken cancellationToken,
            IsolationLevel? isolation = null,
            bool keepTracked = false)
        {
            var strategy = context.Database.CreateExecutionStrategy();
            var marker = strategy.RetriesOnFailure ? Guid.NewGuid() : (Guid?)null;
            var attempt = 0;
            TResult committed = default!;

            return strategy.ExecuteAsync(
                context,
                async (_, _, token) =>
                {
                    if (attempt++ > 0 && !keepTracked)
                        context.ChangeTracker.Clear();

                    await using var transaction = isolation is { } level
                        ? await context.Database.BeginTransactionAsync(level, token)
                        : await context.Database.BeginTransactionAsync(token);

                    if (marker is { } id)
                        await context.Database.ExecuteSqlAsync(MarkerInsert(id), token);

                    return await unit(async result =>
                    {
                        committed = result;
                        await transaction.CommitAsync(token);
                        return result;
                    }, token);
                },
                async (_, _, token) => new ExecutionResult<TResult>(
                    marker is { } id && await Marker(context, id).AnyAsync(token), committed),
                cancellationToken);
        }

        public static Task InTransactionAsync(
            this DbContext context,
            Func<Func<Task>, CancellationToken, Task> unit,
            CancellationToken cancellationToken,
            IsolationLevel? isolation = null) =>
            context.InTransactionAsync<bool>(async (commit, token) =>
            {
                await unit(() => commit(true), token);
                return true;
            }, cancellationToken, isolation);

        /// <summary>The synchronous form. The unit is committed when it returns.</summary>
        public static TResult InTransaction<TResult>(this DbContext context, Func<TResult> unit, bool keepTracked = false)
        {
            var strategy = context.Database.CreateExecutionStrategy();
            var marker = strategy.RetriesOnFailure ? Guid.NewGuid() : (Guid?)null;
            var attempt = 0;
            TResult committed = default!;

            return strategy.Execute(
                context,
                (_, _) =>
                {
                    if (attempt++ > 0 && !keepTracked)
                        context.ChangeTracker.Clear();

                    using var transaction = context.Database.BeginTransaction();

                    if (marker is { } id)
                        context.Database.ExecuteSql(MarkerInsert(id));

                    committed = unit();
                    transaction.Commit();
                    return committed;
                },
                (_, _) => new ExecutionResult<TResult>(
                    marker is { } id && Marker(context, id).Any(), committed));
        }

        private static IQueryable<ProcessedMessage> Marker(DbContext context, Guid id)
        {
            var messageId = id.ToString("N");
            return context.Set<ProcessedMessage>().AsNoTracking()
                .Where(row => row.Handler == MarkerHandler && row.MessageId == messageId);
        }

        private static FormattableString MarkerInsert(Guid id) =>
            $"INSERT INTO ProcessedMessage (Id, MessageId, Handler, ProcessedAt) VALUES ({Guid.NewGuid()}, {id.ToString("N")}, {MarkerHandler}, {DateTime.UtcNow})";
    }
}

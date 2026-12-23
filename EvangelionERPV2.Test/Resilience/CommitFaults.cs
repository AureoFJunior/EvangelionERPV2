using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace EvangelionERPV2.TestSupport
{
    /// <summary>
    /// Behaves like the SQL Server retrying strategy production uses: a transaction begun outside
    /// <c>CreateExecutionStrategy().ExecuteAsync</c> throws, and a <see cref="TransientTestException"/>
    /// replays the whole unit.
    /// </summary>
    internal sealed class RetryingTestStrategy(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 3, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TransientTestException;

        protected override TimeSpan? GetNextDelay(Exception lastException) =>
            base.GetNextDelay(lastException) is null ? null : TimeSpan.Zero;
    }

    /// <summary>A timeout, so the real SQL Server strategy retries it too.</summary>
    internal sealed class TransientTestException : TimeoutException;

    public enum CommitFault
    {
        None,

        /// <summary>Every other commit fails before it reaches the database, so the unit rolled back.</summary>
        RolledBack,

        /// <summary>Every commit succeeds and then fails, so the unit is written but looks failed.</summary>
        AcknowledgementLost
    }

    /// <summary>Fails commits with a transient error, the way <see cref="Fault"/> says.</summary>
    internal sealed class CommitFaults : DbTransactionInterceptor
    {
        private int _commits;

        public CommitFault Fault { get; set; }

        public int Failed { get; private set; }

        /// <summary>Runs once, right before the next transaction opens: a rival that got in first.</summary>
        public Func<Task>? BeforeNextTransaction { get; set; }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            var rival = BeforeNextTransaction;
            BeforeNextTransaction = null;
            if (rival != null)
                await rival();
            return result;
        }

        public override InterceptionResult TransactionCommitting(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result)
        {
            BeforeCommit();
            return result;
        }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            BeforeCommit();
            return ValueTask.FromResult(result);
        }

        public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => AfterCommit();

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            AfterCommit();
            return Task.CompletedTask;
        }

        private void BeforeCommit()
        {
            if (Fault == CommitFault.RolledBack && Interlocked.Increment(ref _commits) % 2 != 0)
                Fail();
        }

        private void AfterCommit()
        {
            if (Fault == CommitFault.AcknowledgementLost)
                Fail();
        }

        private void Fail()
        {
            Failed++;
            throw new TransientTestException();
        }
    }
}

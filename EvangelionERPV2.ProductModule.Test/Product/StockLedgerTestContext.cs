using EvangelionERPV2.Shared.Auditing;
using EvangelionERPV2.Shared.Context;
using EvangelionERPV2.Shared.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data.Common;

namespace EvangelionERPV2.ProductModule.Test
{
    /// <summary>
    /// A real SQL database for the stock tests, shared by every <see cref="AppDbContext"/> handed
    /// out by <see cref="CreateContext"/>.
    /// </summary>
    internal sealed class StockLedgerTestContext : IDisposable
    {
        private readonly string _connectionString;
        private readonly SqliteConnection _keepAlive;
        private readonly List<AppDbContext> _contexts = [];

        public FailEveryOtherCommit Commits { get; } = new();

        public FailNextSave Saves { get; } = new();

        public StockLedgerTestContext()
        {
            _connectionString = $"Data Source=stock-ledger-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            _keepAlive = new SqliteConnection(_connectionString);
            _keepAlive.Open();

            using var schema = CreateContext();
            CreateTable(schema, typeof(Product));
            CreateTable(schema, typeof(StockMovement));
            CreateTable(schema, typeof(Enterprise));
            CreateTable(schema, typeof(ProductVariantGroup));
            CreateTable(schema, typeof(StorefrontCategory));
            CreateTable(schema, typeof(ProductPriceHistory));
            CreateTable(schema, typeof(ProductImage));
        }

        private static void CreateTable(AppDbContext context, Type clrType)
        {
            var entityType = context.Model.FindEntityType(clrType)!;
            var columns = entityType.GetProperties()
                .Where(property => property.GetComputedColumnSql() == null)
                .Select(property => $"\"{property.Name}\" {property.GetColumnType()}");

            var ddl = $"CREATE TABLE \"{entityType.GetTableName()}\" ({string.Join(", ", columns)}, PRIMARY KEY(\"Id\"))";
            context.Database.ExecuteSqlRaw(ddl);
        }

        public AppDbContext CreateContext()
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(_connectionString, sqlite => sqlite.ExecutionStrategy(dependencies => new RetryingTestStrategy(dependencies)))
                .AddInterceptors(Commits, Saves)
                .Options;

            var context = new AppDbContext(
                options,
                httpContextAccessor: null,
                auditTrailEntryFactory: new NoopAuditTrailEntryFactory());

            _contexts.Add(context);
            return context;
        }

        public void Dispose()
        {
            foreach (var context in _contexts)
                context.Dispose();

            _keepAlive.Dispose();
        }

        /// <summary>
        /// The audit trail is not what these tests are about, and AppDbContext refuses to save
        /// without a factory registered.
        /// </summary>
        private sealed class NoopAuditTrailEntryFactory : IAuditTrailEntryFactory
        {
            public IReadOnlyCollection<AuditTrail> Create(
                IEnumerable<EntityEntry<BaseEntity>> entries,
                Guid? userId,
                Guid? enterpriseId,
                DateTime changedAt)
            {
                return Array.Empty<AuditTrail>();
            }
        }
    }

    internal sealed class RetryingTestStrategy(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 3, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TransientTestException;

        protected override TimeSpan? GetNextDelay(Exception lastException) =>
            base.GetNextDelay(lastException) is null ? null : TimeSpan.Zero;
    }

    internal sealed class TransientTestException : Exception;

    /// <summary>
    /// While on, fails every other commit with a transient error, so each unit the strategy runs is
    /// rolled back and replayed once before it commits.
    /// </summary>
    internal sealed class FailEveryOtherCommit : DbTransactionInterceptor
    {
        private int _commits;

        public bool IsOn { get; set; }

        public int Failed { get; private set; }

        public override InterceptionResult TransactionCommitting(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result)
        {
            FailEveryOther();
            return result;
        }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            FailEveryOther();
            return ValueTask.FromResult(result);
        }

        private void FailEveryOther()
        {
            if (!IsOn || Interlocked.Increment(ref _commits) % 2 == 0)
                return;
            Failed++;
            throw new TransientTestException();
        }
    }

    /// <summary>When armed, fails the next SaveChanges with a transient error, then disarms.</summary>
    internal sealed class FailNextSave : SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public int Failed { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed)
            {
                Armed = false;
                Failed++;
                throw new TransientTestException();
            }

            return ValueTask.FromResult(result);
        }
    }
}

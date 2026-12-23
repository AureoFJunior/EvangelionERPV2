using System.Globalization;
using EvangelionERPV2.Shared.Auditing;
using EvangelionERPV2.Shared.Context;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace EvangelionERPV2.Test.Resilience
{
    /// <summary>
    /// Every table of the model under a retrying strategy: in-memory SQLite, or a throwaway database on
    /// the SQL Server that <c>EVA_TEST_SQLSERVER</c> names. Only SQL Server exercises the row locks.
    /// </summary>
    internal sealed class LedgerTestDatabase : IDisposable
    {
        private readonly string? _sqlServer;
        private readonly string _connectionString = $"Data Source=ledger-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        private readonly SqliteConnection _keepAlive;
        private readonly List<AppDbContext> _contexts = [];

        public CommitFaults Commits { get; } = new();

        public LedgerTestDatabase(bool sqliteOnly = false)
        {
            if (!sqliteOnly && Environment.GetEnvironmentVariable("EVA_TEST_SQLSERVER") is { Length: > 0 } server)
                _sqlServer = $"{server};Initial Catalog=ledger_test_{Guid.NewGuid():N}";

            _keepAlive = new SqliteConnection(_connectionString);
            _keepAlive.Open();

            using var schema = CreateContext();
            if (_sqlServer != null)
            {
                schema.Database.EnsureCreated();
                return;
            }

            foreach (var entity in schema.Model.GetEntityTypes().Where(entity => entity.GetTableName() != null))
            {
                var columns = entity.GetProperties()
                    .Select(property => $"\"{property.GetColumnName()}\" {property.GetColumnType()}{DefaultOf(property)}");
#pragma warning disable EF1002
                schema.Database.ExecuteSqlRaw($"CREATE TABLE \"{entity.GetTableName()}\" ({string.Join(", ", columns)}, PRIMARY KEY(\"Id\"))");

                foreach (var index in entity.GetIndexes().Where(index => index.IsUnique))
                    schema.Database.ExecuteSqlRaw(
                        $"CREATE UNIQUE INDEX \"{entity.GetTableName()}_{index.GetDatabaseName()}\" ON \"{entity.GetTableName()}\" "
                        + $"({string.Join(", ", index.Properties.Select(property => $"\"{property.GetColumnName()}\""))})"
                        + (index.GetFilter() is { } filter ? $" WHERE {filter}" : string.Empty));
#pragma warning restore EF1002
            }
        }

        private static string DefaultOf(IProperty property) =>
            property.GetComputedColumnSql() != null ? string.Empty : property.GetDefaultValue() switch
            {
                string text => $" DEFAULT '{text.Replace("'", "''")}'",
                bool flag => $" DEFAULT {(flag ? 1 : 0)}",
                decimal or int or long or double or float or short or byte
                    => $" DEFAULT {Convert.ToString(property.GetDefaultValue(), CultureInfo.InvariantCulture)}",
                _ => string.Empty
            };

        public AppDbContext CreateContext()
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().AddInterceptors(Commits);
            if (_sqlServer != null)
                options.UseSqlServer(_sqlServer, sql => sql.EnableRetryOnFailure(3, TimeSpan.FromSeconds(10), null));
            else
                options.UseSqlite(_connectionString, sqlite => sqlite.ExecutionStrategy(dependencies => new RetryingTestStrategy(dependencies)));

            var context = new AppDbContext(
                options.Options,
                httpContextAccessor: null,
                auditTrailEntryFactory: new NoopAuditTrailEntryFactory());

            lock (_contexts)
                _contexts.Add(context);
            return context;
        }

        public async Task SeedAsync(params object[] entities)
        {
            using var context = CreateContext();
            context.AddRange(entities);
            await context.SaveChangesAsync();
        }

        public void Dispose()
        {
            if (_sqlServer != null)
                CreateContext().Database.EnsureDeleted();

            foreach (var context in _contexts)
                context.Dispose();

            _keepAlive.Dispose();
        }

        private sealed class NoopAuditTrailEntryFactory : IAuditTrailEntryFactory
        {
            public IReadOnlyCollection<AuditTrail> Create(
                IEnumerable<EntityEntry<BaseEntity>> entries, Guid? userId, Guid? enterpriseId, DateTime changedAt) => [];
        }
    }
}

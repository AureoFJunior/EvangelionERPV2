using EvangelionERPV2.Shared.Context;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace EvangelionERPV2.Test.Resilience
{
    /// <summary>
    /// A plain save of money, stock or days, outside any transaction unit, run while its commit fails.
    /// </summary>
    public sealed class LedgerSaveTests : IDisposable
    {
        /// <summary>
        /// Entities that hold a decimal but move no money, stock or days: rates, limits, targets and
        /// estimates. Every write sets the value outright, so a replay writes the same thing.
        /// </summary>
        private static readonly Type[] NotLedger =
        [
            typeof(Customer), typeof(Employee), typeof(User), typeof(EnterprisePayrollSettings), typeof(EnterpriseFiscalSettings),
            typeof(SalesGoal), typeof(ForecastSimulationLog), typeof(Opportunity), typeof(OpportunityFeedback)
        ];

        private readonly LedgerTestDatabase _database = new(sqliteOnly: true);

        public void Dispose() => _database.Dispose();

        public static TheoryData<Type, CommitFault, bool> Saves
        {
            get
            {
                var data = new TheoryData<Type, CommitFault, bool>();
                foreach (var type in AppDbContext.LedgerEntities)
                    foreach (var fault in new[] { CommitFault.RolledBack, CommitFault.AcknowledgementLost })
                        foreach (var isAsync in new[] { true, false })
                            data.Add(type, fault, isAsync);
                return data;
            }
        }

        [Theory]
        [MemberData(nameof(Saves))]
        public async Task ASingleLedgerSave_LandsOnceAndReportsSuccess(Type type, CommitFault fault, bool isAsync)
        {
            var context = _database.CreateContext();
            var entity = (BaseEntity)Activator.CreateInstance(type, nonPublic: true)!;
            entity.Id = Guid.NewGuid();
            context.Add(entity);
            _database.Commits.Fault = fault;

            Assert.Equal(1, await SaveAsync());
            Assert.Equal(EntityState.Unchanged, context.Entry(entity).State);

            entity.UpdatedAt = new DateTime(2026, 1, 2);
            Assert.Equal(1, await SaveAsync());

            _database.Commits.Fault = CommitFault.None;
            Assert.True(_database.Commits.Failed >= 2);
            var stored = await context.Entry(entity).GetDatabaseValuesAsync();
            Assert.Equal(entity.UpdatedAt, stored?[nameof(BaseEntity.UpdatedAt)]);

            async Task<int> SaveAsync() => isAsync ? await context.SaveChangesAsync() : context.SaveChanges();
        }

        [Fact]
        public void EveryEntityWithADecimal_IsEitherLedgerOrDeclaredNotToBe()
        {
            var undeclared = _database.CreateContext().Model.GetEntityTypes()
                .Where(entity => entity.GetProperties().Any(property => (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) == typeof(decimal)))
                .Select(entity => entity.ClrType)
                .Except(AppDbContext.LedgerEntities)
                .Except(NotLedger);

            Assert.Empty(undeclared);
        }

        [Fact]
        public async Task ASaveOfAnythingElse_WritesNoMarker()
        {
            await _database.SeedAsync(new Notification { Id = Guid.NewGuid(), Title = "Aviso", Body = "Texto", EnterpriseId = Guid.NewGuid() });

            Assert.Empty(await _database.CreateContext().ProcessedMessage.ToListAsync());
        }
    }
}

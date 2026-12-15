using EvangelionERPV2.Shared.Utils;
using EvangelionERPV2.StorefrontModule.Application.Interface;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EvangelionERPV2.StorefrontModule.Application.Workers
{
    /// <summary>
    /// Retries paid checkouts still in Settling after <c>Storefront:Checkout:SettleSweepMinutes</c> (default 10),
    /// so one whose webhook run failed after a redelivery was already acknowledged does not wait for a shopper's read.
    /// </summary>
    public sealed class StorefrontSettlementSweep(IServiceScopeFactory scopeFactory, IDistributedLease lease, IConfiguration configuration)
        : LeasedScheduleWorker(lease)
    {
        public TimeSpan StuckAfter { get; } =
            TimeSpan.FromMinutes(int.TryParse(configuration["Storefront:Checkout:SettleSweepMinutes"], out var minutes) && minutes > 0 ? minutes : 10);

        public override string LeaseKey => "eva:lease:storefront-settlement-sweep";

        // A 5-minute slot holds the lease for 4, longer than a 50-checkout pass, so replicas never overlap passes.
        public override TimeSpan TimeUntilNextRun(DateTime utcNow) => TimeSpan.FromMinutes(5);

        protected override async Task RunPassAsync(CancellationToken stoppingToken)
        {
            using var scope = scopeFactory.CreateScope();
            var checkouts = scope.ServiceProvider.GetRequiredService<IStorefrontCheckoutService>();
            await checkouts.RetryStuckSettlementsAsync(StuckAfter, stoppingToken);
            await checkouts.ReconcileAbandonedStripeCheckoutsAsync(stoppingToken);
        }
    }
}

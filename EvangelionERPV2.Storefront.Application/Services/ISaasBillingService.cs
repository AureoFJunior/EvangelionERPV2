namespace EvangelionERPV2.StorefrontModule.Application.Services;

public sealed record SaasBillingCard(string Id, string Brand, string Last4, long ExpMonth, long ExpYear, bool IsDefault);
public sealed record SaasBillingOverview(bool Enabled, string? Status, string? Interval, DateTime? PeriodEndUtc,
    bool CancelAtPeriodEnd, IReadOnlyList<SaasBillingCard> Cards, long? MonthlyAmountMinor, long? AnnualAmountMinor);
public sealed record SaasBillingCheckout(string ClientSecret, string PublishableKey);
public sealed class SaasBillingConflictException(string message) : Exception(message);

public interface ISaasBillingService
{
    Task<SaasBillingOverview> GetOverviewAsync(Guid enterpriseId, CancellationToken cancellationToken);
    Task<SaasBillingCheckout> CreateCheckoutAsync(Guid enterpriseId, string interval, CancellationToken cancellationToken);
    Task<SaasBillingCheckout> CreateCardSetupCheckoutAsync(Guid enterpriseId, CancellationToken cancellationToken);
    Task SetDefaultPaymentMethodAsync(Guid enterpriseId, string paymentMethodId, CancellationToken cancellationToken);
    Task RemovePaymentMethodAsync(Guid enterpriseId, string paymentMethodId, CancellationToken cancellationToken);
    Task UpdateSubscriptionCancellationAsync(Guid enterpriseId, bool cancelAtPeriodEnd, CancellationToken cancellationToken);
    Task HandleWebhookAsync(string payload, string signature, CancellationToken cancellationToken);
}

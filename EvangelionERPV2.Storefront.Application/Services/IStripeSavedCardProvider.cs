namespace EvangelionERPV2.StorefrontModule.Application.Services;

public sealed record StripeSetupIntentSnapshot(string Id, string? ClientSecret, string? CustomerId, string Status, string? PaymentMethodId);

public sealed record StripeSavedCardSnapshot(
    string Id,
    string Type,
    string? CustomerId,
    string? Brand,
    string? LastFour,
    int? ExpMonth,
    int? ExpYear);

public interface IStripeSavedCardProvider
{
    Task<string> CreateCustomerAsync(Guid shopperId, CancellationToken cancellationToken);

    Task<StripeSetupIntentSnapshot> CreateSetupIntentAsync(string customerId, Guid shopperId, Guid requestId, CancellationToken cancellationToken);

    Task<StripeSetupIntentSnapshot> GetSetupIntentAsync(string setupIntentId, CancellationToken cancellationToken);

    Task<StripeSetupIntentSnapshot> GetSetupIntentForCleanupAsync(string setupIntentId, CancellationToken cancellationToken);

    Task CancelSetupIntentAsync(string setupIntentId, CancellationToken cancellationToken);

    Task<StripeSavedCardSnapshot> GetPaymentMethodAsync(string paymentMethodId, CancellationToken cancellationToken);

    Task SetAllowRedisplayAsync(string paymentMethodId, CancellationToken cancellationToken);

    Task DetachPaymentMethodAsync(string paymentMethodId, CancellationToken cancellationToken);

    Task DeleteCustomerAsync(string customerId, CancellationToken cancellationToken);
}

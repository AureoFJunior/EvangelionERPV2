using EvangelionERPV2.StorefrontModule.Application.DTOs;
using EvangelionERPV2.Shared.Entities;

namespace EvangelionERPV2.StorefrontModule.Application.Services;

public sealed record StripeCheckoutSessionSnapshot(string Id, string Url, string? ClientSecret, string? PaymentIntentId, string PaymentStatus,
    string? Status = null, long? AmountTotal = null, string? Currency = null, string? CheckoutId = null, string? Mode = null);
public sealed record StripeCheckoutWebhookSnapshot(string EventId, string Type, string? SessionId, string? PaymentIntentId,
    string PaymentStatus, long? AmountTotal, string? Currency, string? CheckoutId, string? Mode = "payment", StripeRefundSnapshot? Refund = null);
public sealed record StripeRefundSnapshot(string Id, string Status, string? CheckoutId);

public sealed class StripeWebhookSignatureException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Stripe already holds a store transfer or refund that does not match what the ERP would send.</summary>
public sealed class StripeAdoptionMismatchException(string message) : InvalidOperationException(message);

public interface IStripeCheckoutProvider
{
    Task ValidateConnectedAccountsAsync(IReadOnlyList<string> accountIds, CancellationToken cancellationToken);

    Task<StripeCheckoutSessionSnapshot> CreateSessionAsync(StorefrontCheckout checkout, StorefrontQuoteDTO quote, string siteUrl, string? stripeCustomerId, CancellationToken cancellationToken);
    Task<StripeCheckoutSessionSnapshot> GetSessionAsync(string sessionId, CancellationToken cancellationToken);
    Task<StripeCheckoutWebhookSnapshot> VerifyWebhookAsync(string payload, string signature, CancellationToken cancellationToken);
    Task<long> GetChargeFeeAsync(string paymentIntentId, CancellationToken cancellationToken);
    Task<string> CreateTransferAsync(Guid checkoutId, Guid enterpriseId, string destination, string paymentIntentId, long amountMinor, CancellationToken cancellationToken);
    Task<StripeRefundSnapshot?> FindRefundAsync(Guid checkoutId, Guid enterpriseId, string paymentIntentId, CancellationToken cancellationToken);
    Task<StripeRefundSnapshot> CreateRefundAsync(Guid checkoutId, Guid enterpriseId, string paymentIntentId, long amountMinor, CancellationToken cancellationToken);
}

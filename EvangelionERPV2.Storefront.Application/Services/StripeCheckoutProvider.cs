using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Utils;
using EvangelionERPV2.StorefrontModule.Application.DTOs;
using Microsoft.Extensions.Configuration;
using Stripe;
using Stripe.Checkout;

namespace EvangelionERPV2.StorefrontModule.Application.Services;

public sealed class StripeCheckoutProvider(AWSKMSKeyProvider secrets, IConfiguration configuration, IStripeClient? stripeClient = null)
    : IStripeCheckoutProvider
{
    public async Task ValidateConnectedAccountsAsync(IReadOnlyList<string> accountIds, CancellationToken cancellationToken)
    {
        var service = new AccountService(await CreateClientAsync(cancellationToken));
        foreach (var accountId in accountIds.Distinct(StringComparer.Ordinal))
        {
            var account = await service.GetAsync(accountId, cancellationToken: cancellationToken);
            if (account.Capabilities?.Transfers != "active")
                throw new InvalidOperationException("A store's Stripe Connect account is not enabled to receive transfers.");
        }
    }

    public async Task<StripeCheckoutSessionSnapshot> CreateSessionAsync(
        StorefrontCheckout checkout, StorefrontQuoteDTO quote, string siteUrl, string? stripeCustomerId, CancellationToken cancellationToken)
    {
        var client = await CreateClientAsync(cancellationToken);
        var currency = configuration["Storefront:Checkout:StripeTest:Currency"] ?? "brl";
        var session = await new SessionService(client).CreateAsync(new SessionCreateOptions
        {
            Mode = "payment",
            UiMode = "embedded",
            ReturnUrl = $"{siteUrl.TrimEnd('/')}/checkout/{checkout.Id}?payment=complete&session_id={{CHECKOUT_SESSION_ID}}",
            ClientReferenceId = checkout.Id.ToString("N"),
            Customer = stripeCustomerId,
            CustomerEmail = stripeCustomerId is null ? checkout.Email : null,
            SavedPaymentMethodOptions = stripeCustomerId is null ? null : new SessionSavedPaymentMethodOptionsOptions
            {
                AllowRedisplayFilters = ["always"],
                PaymentMethodSave = "disabled"
            },
            PaymentMethodTypes = [checkout.PaymentMethod == (int)StorefrontPaymentMethod.Pix ? "pix" : "card"],
            LineItems = [new SessionLineItemOptions
            {
                Quantity = 1,
                PriceData = new SessionLineItemPriceDataOptions
                {
                    Currency = currency,
                    UnitAmount = ToMinor(checkout.TotalWithInterest ?? checkout.TotalValue),
                    ProductData = new SessionLineItemPriceDataProductDataOptions
                    {
                        Name = $"Limen — compra {checkout.Id.ToString("N")[..8]}"
                    }
                }
            }],
            Metadata = new Dictionary<string, string> { ["checkout_id"] = checkout.Id.ToString() },
            PaymentIntentData = new SessionPaymentIntentDataOptions
            {
                TransferGroup = TransferGroup(checkout.Id),
                Metadata = new Dictionary<string, string> { ["checkout_id"] = checkout.Id.ToString() }
            }
        }, new RequestOptions { IdempotencyKey = $"limen-checkout-session:{checkout.Id:N}{(checkout.StripeCheckoutSessionId is { } previous ? $":{previous}" : "")}" },
            cancellationToken);

        return Snapshot(session);
    }

    public async Task<StripeCheckoutSessionSnapshot> GetSessionAsync(string sessionId, CancellationToken cancellationToken) =>
        Snapshot(await new SessionService(await CreateStoredCheckoutClientAsync(cancellationToken)).GetAsync(sessionId, cancellationToken: cancellationToken));

    private static StripeCheckoutSessionSnapshot Snapshot(Session session) =>
        new(session.Id, session.Url, session.ClientSecret, session.PaymentIntentId, session.PaymentStatus ?? "unpaid", session.Status,
            session.AmountTotal, session.Currency, CheckoutIdOf(session.Metadata), session.Mode);

    public async Task<StripeCheckoutWebhookSnapshot> VerifyWebhookAsync(string payload, string signature, CancellationToken cancellationToken)
    {
        var secretName = configuration["Storefront:Checkout:StripeTest:WebhookSecretName"];
        if (string.IsNullOrWhiteSpace(secretName)) throw new InvalidOperationException("Stripe webhook is not configured.");
        var webhookSecret = await secrets.GetKMSKeyAsync(secretName, cancellationToken);
        if (!webhookSecret.StartsWith("whsec_", StringComparison.Ordinal))
            throw new InvalidOperationException("Stripe webhook secret is not configured for a test endpoint.");
        Event stripeEvent;
        try { stripeEvent = EventUtility.ConstructEvent(payload, signature, webhookSecret, throwOnApiVersionMismatch: false); }
        catch (StripeException exception) { throw new StripeWebhookSignatureException("Stripe webhook signature is invalid.", exception); }
        if (stripeEvent.Data.Object is Refund refund)
            return new StripeCheckoutWebhookSnapshot(stripeEvent.Id, stripeEvent.Type, null, refund.PaymentIntentId, "", refund.Amount,
                refund.Currency, null, null, new StripeRefundSnapshot(refund.Id, refund.Status ?? "", CheckoutIdOf(refund.Metadata)));
        if (stripeEvent.Data.Object is not Session session || string.IsNullOrWhiteSpace(session.Id))
            return new StripeCheckoutWebhookSnapshot(stripeEvent.Id, stripeEvent.Type, null, null, "", null, null, null, null);
        return new StripeCheckoutWebhookSnapshot(stripeEvent.Id, stripeEvent.Type, session.Id, session.PaymentIntentId,
            session.PaymentStatus ?? "unpaid", session.AmountTotal, session.Currency, CheckoutIdOf(session.Metadata), session.Mode);
    }

    public async Task<long> GetChargeFeeAsync(string paymentIntentId, CancellationToken cancellationToken)
    {
        var intent = await new PaymentIntentService(await CreateStoredCheckoutClientAsync(cancellationToken)).GetAsync(paymentIntentId,
            new PaymentIntentGetOptions { Expand = ["latest_charge.balance_transaction"] }, cancellationToken: cancellationToken);
        var balance = intent.LatestCharge?.BalanceTransaction
            ?? throw new InvalidOperationException("Stripe has not reported the charge's balance transaction yet.");
        var currency = configuration["Storefront:Checkout:StripeTest:Currency"] ?? "brl";
        if (!string.Equals(balance.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Stripe settled the charge in a different currency than the store transfers.");
        return balance.Fee;
    }

    public async Task<string> CreateTransferAsync(Guid checkoutId, Guid enterpriseId, string destination,
        string paymentIntentId, long amountMinor, CancellationToken cancellationToken)
    {
        if (amountMinor <= 0) throw new ArgumentOutOfRangeException(nameof(amountMinor));
        var client = await CreateStoredCheckoutClientAsync(cancellationToken);
        var transfers = new TransferService(client);
        await foreach (var adopted in transfers.ListAutoPagingAsync(new TransferListOptions
        {
            TransferGroup = TransferGroup(checkoutId), Destination = destination, Limit = 100
        }, cancellationToken: cancellationToken))
        {
            if (!IsStoreRow(adopted.Metadata, checkoutId, enterpriseId)) continue;
            if (adopted.Amount != amountMinor || adopted.Reversed || adopted.AmountReversed > 0)
                throw new StripeAdoptionMismatchException($"Stripe transfer {adopted.Id} is {adopted.Amount} (reversed {adopted.AmountReversed}), " +
                    $"the store's share is {amountMinor}.");
            return adopted.Id;
        }
        var intent = await new PaymentIntentService(client).GetAsync(paymentIntentId, cancellationToken: cancellationToken);
        if (string.IsNullOrWhiteSpace(intent.LatestChargeId)) throw new InvalidOperationException("Paid Stripe checkout has no charge to transfer.");
        var transfer = await transfers.CreateAsync(new TransferCreateOptions
        {
            Amount = amountMinor,
            Currency = configuration["Storefront:Checkout:StripeTest:Currency"] ?? "brl",
            Destination = destination,
            SourceTransaction = intent.LatestChargeId,
            TransferGroup = TransferGroup(checkoutId),
            Metadata = new Dictionary<string, string>
            {
                ["checkout_id"] = checkoutId.ToString(),
                ["enterprise_id"] = enterpriseId.ToString()
            }
        }, new RequestOptions { IdempotencyKey = $"limen-store-transfer:{checkoutId:N}:{enterpriseId:N}" }, cancellationToken);
        return transfer.Id;
    }

    public async Task<StripeRefundSnapshot> CreateRefundAsync(Guid checkoutId, Guid enterpriseId, string paymentIntentId,
        long amountMinor, CancellationToken cancellationToken)
    {
        if (amountMinor <= 0) throw new ArgumentOutOfRangeException(nameof(amountMinor));
        if (await FindStoreRefundAsync(checkoutId, enterpriseId, paymentIntentId, cancellationToken) is { } adopted)
            return adopted.Amount == amountMinor
                ? new StripeRefundSnapshot(adopted.Id, adopted.Status, checkoutId.ToString())
                : throw new StripeAdoptionMismatchException($"Stripe refund {adopted.Id} is {adopted.Amount}, the store's share is {amountMinor}.");
        var refunds = new RefundService(await CreateStoredCheckoutClientAsync(cancellationToken));
        var refund = await refunds.CreateAsync(new RefundCreateOptions
        {
            PaymentIntent = paymentIntentId,
            Amount = amountMinor,
            Metadata = new Dictionary<string, string>
            {
                ["checkout_id"] = checkoutId.ToString(),
                ["enterprise_id"] = enterpriseId.ToString()
            }
        }, new RequestOptions { IdempotencyKey = $"limen-store-refund:{checkoutId:N}:{enterpriseId:N}" }, cancellationToken);
        if (refund.Status is not ("succeeded" or "pending" or "requires_action"))
            throw new InvalidOperationException($"Stripe refused the store's refund ({refund.Status}).");
        return new StripeRefundSnapshot(refund.Id, refund.Status, checkoutId.ToString());
    }

    public async Task<StripeRefundSnapshot?> FindRefundAsync(Guid checkoutId, Guid enterpriseId, string paymentIntentId,
        CancellationToken cancellationToken) =>
        await FindStoreRefundAsync(checkoutId, enterpriseId, paymentIntentId, cancellationToken) is { } found
            ? new StripeRefundSnapshot(found.Id, found.Status, checkoutId.ToString())
            : null;

    private async Task<Refund?> FindStoreRefundAsync(Guid checkoutId, Guid enterpriseId, string paymentIntentId, CancellationToken cancellationToken)
    {
        var refunds = new RefundService(await CreateStoredCheckoutClientAsync(cancellationToken));
        await foreach (var refund in refunds.ListAutoPagingAsync(new RefundListOptions { PaymentIntent = paymentIntentId, Limit = 100 },
                           cancellationToken: cancellationToken))
            if (refund.Status is not ("failed" or "canceled") && IsStoreRow(refund.Metadata, checkoutId, enterpriseId))
                return refund;
        return null;
    }

    private static bool IsStoreRow(Dictionary<string, string>? metadata, Guid checkoutId, Guid enterpriseId) =>
        metadata is not null &&
        metadata.TryGetValue("checkout_id", out var checkout) && checkout == checkoutId.ToString() &&
        metadata.TryGetValue("enterprise_id", out var enterprise) && enterprise == enterpriseId.ToString();

    private async Task<IStripeClient> CreateClientAsync(CancellationToken cancellationToken)
    {
        if (!bool.TryParse(configuration["Storefront:Checkout:StripeTest:Enabled"], out var enabled) || !enabled)
            throw new InvalidOperationException("Stripe Checkout is disabled.");
        return await CreateTestClientAsync(cancellationToken);
    }

    // Settling a previously created test checkout must remain possible after new sessions are disabled.
    private Task<IStripeClient> CreateStoredCheckoutClientAsync(CancellationToken cancellationToken) => CreateTestClientAsync(cancellationToken);

    private async Task<IStripeClient> CreateTestClientAsync(CancellationToken cancellationToken)
    {
        var secretName = configuration["Storefront:Checkout:StripeTest:SecretKeyName"];
        if (string.IsNullOrWhiteSpace(secretName)) throw new InvalidOperationException("Stripe Checkout credentials are unavailable.");
        var key = await secrets.GetKMSKeyAsync(secretName, cancellationToken);
        if (!key.StartsWith("sk_test_", StringComparison.Ordinal))
            throw new InvalidOperationException("Stripe Checkout requires a test-mode API key.");
        return stripeClient ?? StripeClients.Create(key);
    }

    private static string? CheckoutIdOf(Dictionary<string, string>? metadata) =>
        metadata is not null && metadata.TryGetValue("checkout_id", out var checkoutId) ? checkoutId : null;

    public static long ToMinor(decimal amount) => checked((long)Math.Round(amount * 100m, 0, MidpointRounding.AwayFromZero));
    private static string TransferGroup(Guid checkoutId) => $"limen-{checkoutId:N}";
}

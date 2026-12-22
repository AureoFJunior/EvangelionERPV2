using System.Globalization;
using EvangelionERPV2.Shared.Context;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Stripe;
using Stripe.Checkout;
using Serilog;

namespace EvangelionERPV2.StorefrontModule.Application.Services;

public sealed class SaasBillingService(AppDbContext context, AWSKMSKeyProvider secrets, IConfiguration configuration,
    IStripeClient? stripeClient = null) : ISaasBillingService
{
    private const string ConfigPath = "Stripe:SaasBilling";
    private readonly Guid? platformEnterpriseId =
        Guid.TryParse(configuration["Storefront:PlatformEnterpriseId"], out var platform) ? platform : null;

    public async Task<SaasBillingOverview> GetOverviewAsync(Guid enterpriseId, CancellationToken cancellationToken)
    {
        var enterprise = await GetEnterpriseAsync(enterpriseId, cancellationToken);
        var enabled = IsEnabled();
        var cards = new List<SaasBillingCard>();
        if (enabled && !string.IsNullOrWhiteSpace(enterprise.SaasStripeCustomerId))
        {
            var client = await CreateClientAsync(cancellationToken);
            var customer = await new CustomerService(client).GetAsync(enterprise.SaasStripeCustomerId, cancellationToken: cancellationToken);
            var defaultPaymentMethodId = customer.InvoiceSettings?.DefaultPaymentMethodId;
            if (string.IsNullOrWhiteSpace(defaultPaymentMethodId) && !string.IsNullOrWhiteSpace(enterprise.SaasStripeSubscriptionId))
            {
                var subscription = await new SubscriptionService(client).GetAsync(enterprise.SaasStripeSubscriptionId, cancellationToken: cancellationToken);
                defaultPaymentMethodId = subscription.DefaultPaymentMethodId;
            }
            var methods = await new PaymentMethodService(client).ListAsync(new PaymentMethodListOptions
            {
                Customer = enterprise.SaasStripeCustomerId,
                Type = "card",
                Limit = 20
            }, cancellationToken: cancellationToken);
            cards.AddRange(methods.Data.Where(method => method.Card is not null).Select(method => new SaasBillingCard(
                method.Id, method.Card!.Brand ?? "card", method.Card.Last4 ?? "", method.Card.ExpMonth, method.Card.ExpYear,
                defaultPaymentMethodId == method.Id)));
        }

        return new SaasBillingOverview(enabled, enterprise.SaasSubscriptionStatus, enterprise.SaasSubscriptionInterval,
            enterprise.SaasSubscriptionPeriodEndUtc, enterprise.SaasSubscriptionCancelAtPeriodEnd, cards,
            ReadAmount("MonthlyAmountMinor"), ReadAmount("AnnualAmountMinor"));
    }

    public async Task<SaasBillingCheckout> CreateCheckoutAsync(Guid enterpriseId, string interval, CancellationToken cancellationToken)
    {
        EnsureEnabled();
        if (interval is not ("month" or "year")) throw new ArgumentException("Choose monthly or annual billing.");
        var amount = ReadAmount(interval == "month" ? "MonthlyAmountMinor" : "AnnualAmountMinor");
        if (amount is null or <= 0) throw new InvalidOperationException("SaaS billing amount is not configured.");

        var enterprise = await GetEnterpriseAsync(enterpriseId, cancellationToken);
        if (enterprise.SaasSubscriptionStatus is "active" or "trialing" or "past_due" or "unpaid" or "paused" or "incomplete")
            throw new SaasBillingConflictException("This enterprise already has an ongoing subscription. Manage it in billing settings.");

        var client = await CreateClientAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(enterprise.SaasStripeCustomerId))
        {
            var customer = await new CustomerService(client).CreateAsync(new CustomerCreateOptions
            {
                Name = enterprise.Name,
                Email = enterprise.Email,
                Metadata = new Dictionary<string, string> { ["erp_enterprise_id"] = enterpriseId.ToString() }
            }, new RequestOptions { IdempotencyKey = $"erp-saas-customer:{enterpriseId:N}" }, cancellationToken);
            enterprise.SaasStripeCustomerId = customer.Id;
            await context.SaveChangesAsync(cancellationToken);
        }

        var returnUrl = configuration[$"{ConfigPath}:ReturnUrl"];
        if (!Uri.TryCreate(returnUrl, UriKind.Absolute, out var parsedReturnUrl) || parsedReturnUrl.Scheme is not ("https" or "http"))
            throw new InvalidOperationException("SaaS billing return URL is not configured.");

        var sessions = new SessionService(client);
        var previousSessionId = enterprise.SaasStripeCheckoutSessionId;
        if (previousSessionId is not null)
        {
            var previous = await sessions.GetAsync(previousSessionId, cancellationToken: cancellationToken);
            if (previous.Status == "complete" &&
                (previous.SubscriptionId is null || previous.SubscriptionId != enterprise.SaasStripeSubscriptionId) &&
                !await IsEndedAsync(client, previous.SubscriptionId, cancellationToken))
                throw new SaasBillingConflictException("A subscription checkout was just completed. Wait a moment for it to activate.");
            if (previous.Status == "open")
            {
                if (previous.Metadata?.GetValueOrDefault("billing_interval") == interval && !string.IsNullOrWhiteSpace(previous.ClientSecret))
                    return new SaasBillingCheckout(previous.ClientSecret, GetPublishableKey());
                await sessions.ExpireAsync(previous.Id, cancellationToken: cancellationToken);
            }
        }

        var session = await sessions.CreateAsync(new SessionCreateOptions
        {
            Mode = "subscription",
            UiMode = "embedded",
            Customer = enterprise.SaasStripeCustomerId,
            ClientReferenceId = enterpriseId.ToString(),
            ReturnUrl = AddQuery(returnUrl, "billing", "complete"),
            LineItems = [new SessionLineItemOptions
            {
                Quantity = 1,
                PriceData = new SessionLineItemPriceDataOptions
                {
                    Currency = "brl",
                    UnitAmount = amount,
                    Recurring = new SessionLineItemPriceDataRecurringOptions { Interval = interval },
                    ProductData = new SessionLineItemPriceDataProductDataOptions
                    {
                        Name = "NERV ERP — Assinatura SaaS",
                        Description = interval == "month" ? "Plano mensal do NERV ERP" : "Plano anual do NERV ERP"
                    }
                }
            }],
            SubscriptionData = new SessionSubscriptionDataOptions
            {
                Metadata = new Dictionary<string, string> { ["erp_enterprise_id"] = enterpriseId.ToString(), ["billing_interval"] = interval }
            },
            Metadata = new Dictionary<string, string> { ["erp_enterprise_id"] = enterpriseId.ToString(), ["billing_interval"] = interval }
        }, new RequestOptions { IdempotencyKey = $"erp-saas-checkout:{enterpriseId:N}:{Guid.NewGuid():N}" }, cancellationToken);

        if (string.IsNullOrWhiteSpace(session.ClientSecret)) throw new InvalidOperationException("Stripe did not return an embedded billing session.");
        var recorded = await context.Enterprise.Where(row => row.Id == enterpriseId && row.SaasStripeCheckoutSessionId == previousSessionId)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.SaasStripeCheckoutSessionId, session.Id), cancellationToken);
        if (recorded == 0)
        {
            await sessions.ExpireAsync(session.Id, cancellationToken: cancellationToken);
            throw new SaasBillingConflictException("Another billing checkout was just opened for this enterprise. Try again.");
        }
        return new SaasBillingCheckout(session.ClientSecret, GetPublishableKey());
    }

    public async Task<SaasBillingCheckout> CreateCardSetupCheckoutAsync(Guid enterpriseId, CancellationToken cancellationToken)
    {
        EnsureEnabled();
        var enterprise = await GetEnterpriseAsync(enterpriseId, cancellationToken);
        if (string.IsNullOrWhiteSpace(enterprise.SaasStripeCustomerId))
            throw new SaasBillingConflictException("Start the subscription checkout before adding a card.");
        var returnUrl = configuration[$"{ConfigPath}:ReturnUrl"];
        if (!Uri.TryCreate(returnUrl, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("https" or "http"))
            throw new InvalidOperationException("SaaS billing return URL is not configured.");
        var session = await new SessionService(await CreateClientAsync(cancellationToken)).CreateAsync(
            new SessionCreateOptions
            {
                Mode = "setup",
                UiMode = "embedded",
                Customer = enterprise.SaasStripeCustomerId,
                ReturnUrl = AddQuery(returnUrl, "billing", "card-updated"),
                PaymentMethodTypes = ["card"]
            },
            new RequestOptions { IdempotencyKey = $"erp-saas-card-setup:{enterpriseId:N}:{Guid.NewGuid():N}" }, cancellationToken);
        if (string.IsNullOrWhiteSpace(session.ClientSecret)) throw new InvalidOperationException("Stripe did not return an embedded card setup session.");
        return new SaasBillingCheckout(session.ClientSecret, GetPublishableKey());
    }

    public async Task SetDefaultPaymentMethodAsync(Guid enterpriseId, string paymentMethodId, CancellationToken cancellationToken)
    {
        EnsureEnabled();
        var enterprise = await GetEnterpriseAsync(enterpriseId, cancellationToken);
        var customerId = RequireCustomer(enterprise);
        var client = await CreateClientAsync(cancellationToken);
        var method = await RequireCustomerPaymentMethodAsync(client, customerId, paymentMethodId, cancellationToken);
        Subscription? subscription = null;
        var subscriptionService = new SubscriptionService(client);
        if (!string.IsNullOrWhiteSpace(enterprise.SaasStripeSubscriptionId))
        {
            subscription = await subscriptionService.GetAsync(enterprise.SaasStripeSubscriptionId, cancellationToken: cancellationToken);
            if (subscription.CustomerId != customerId)
                throw new SaasBillingConflictException("The subscription does not belong to this enterprise.");
        }
        await new CustomerService(client).UpdateAsync(customerId, new CustomerUpdateOptions
        {
            InvoiceSettings = new CustomerInvoiceSettingsOptions { DefaultPaymentMethod = method.Id }
        }, cancellationToken: cancellationToken);
        if (subscription is not null)
            await subscriptionService.UpdateAsync(subscription.Id, new SubscriptionUpdateOptions { DefaultPaymentMethod = method.Id }, cancellationToken: cancellationToken);
    }

    public async Task RemovePaymentMethodAsync(Guid enterpriseId, string paymentMethodId, CancellationToken cancellationToken)
    {
        EnsureEnabled();
        var enterprise = await GetEnterpriseAsync(enterpriseId, cancellationToken);
        var customerId = RequireCustomer(enterprise);
        var client = await CreateClientAsync(cancellationToken);
        var method = await RequireCustomerPaymentMethodAsync(client, customerId, paymentMethodId, cancellationToken);
        var customer = await new CustomerService(client).GetAsync(customerId, cancellationToken: cancellationToken);
        var isDefault = customer.InvoiceSettings?.DefaultPaymentMethodId == method.Id;
        if (!string.IsNullOrWhiteSpace(enterprise.SaasStripeSubscriptionId))
        {
            var subscription = await new SubscriptionService(client).GetAsync(enterprise.SaasStripeSubscriptionId, cancellationToken: cancellationToken);
            if (subscription.CustomerId != customerId)
                throw new SaasBillingConflictException("The subscription does not belong to this enterprise.");
            isDefault |= subscription.DefaultPaymentMethodId == method.Id;
        }
        var hasSubscription = enterprise.SaasSubscriptionStatus is "active" or "trialing" or "past_due" or "unpaid" or "paused" or "incomplete";
        if (hasSubscription)
        {
            var attachedCards = await new PaymentMethodService(client).ListAsync(new PaymentMethodListOptions
            {
                Customer = customerId, Type = "card", Limit = 2
            }, cancellationToken: cancellationToken);
            if (attachedCards.Data.Count <= 1)
                throw new SaasBillingConflictException("Add another card before removing the last card from an active subscription.");
            if (isDefault)
                throw new SaasBillingConflictException("Choose another default card before removing this card from an active subscription.");
        }
        if (isDefault)
            await new CustomerService(client).UpdateAsync(customerId,
                new CustomerUpdateOptions { InvoiceSettings = new CustomerInvoiceSettingsOptions { DefaultPaymentMethod = "" } },
                cancellationToken: cancellationToken);
        await new PaymentMethodService(client).DetachAsync(method.Id, cancellationToken: cancellationToken);
    }

    public async Task UpdateSubscriptionCancellationAsync(Guid enterpriseId, bool cancelAtPeriodEnd, CancellationToken cancellationToken)
    {
        EnsureEnabled();
        var enterprise = await GetEnterpriseAsync(enterpriseId, cancellationToken);
        if (string.IsNullOrWhiteSpace(enterprise.SaasStripeSubscriptionId) || string.IsNullOrWhiteSpace(enterprise.SaasStripeCustomerId))
            throw new SaasBillingConflictException("This enterprise has no subscription to update.");
        var client = await CreateClientAsync(cancellationToken);
        var subscription = await new SubscriptionService(client).GetAsync(enterprise.SaasStripeSubscriptionId, cancellationToken: cancellationToken);
        if (subscription.CustomerId != enterprise.SaasStripeCustomerId)
            throw new SaasBillingConflictException("The subscription does not belong to this enterprise.");
        if (subscription.Status is not ("active" or "trialing" or "past_due" or "unpaid" or "paused"))
            throw new SaasBillingConflictException("This subscription cannot be changed in its current status.");
        var updated = await new SubscriptionService(client).UpdateAsync(subscription.Id,
            new SubscriptionUpdateOptions { CancelAtPeriodEnd = cancelAtPeriodEnd }, cancellationToken: cancellationToken);
        enterprise.SaasSubscriptionCancelAtPeriodEnd = updated.CancelAtPeriodEnd;
        var periodEnd = updated.Items?.Data.FirstOrDefault()?.CurrentPeriodEnd;
        if (periodEnd.HasValue) enterprise.SaasSubscriptionPeriodEndUtc = periodEnd;
        await context.SaveChangesAsync(cancellationToken);
    }

    private static string RequireCustomer(Enterprise enterprise) =>
        !string.IsNullOrWhiteSpace(enterprise.SaasStripeCustomerId)
            ? enterprise.SaasStripeCustomerId
            : throw new SaasBillingConflictException("Start a subscription before managing payment methods.");

    private static async Task<PaymentMethod> RequireCustomerPaymentMethodAsync(IStripeClient client, string customerId,
        string paymentMethodId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(paymentMethodId)) throw new ArgumentException("A payment method is required.");
        var method = await new PaymentMethodService(client).GetAsync(paymentMethodId, cancellationToken: cancellationToken);
        if (method.CustomerId != customerId || method.Type != "card")
            throw new SaasBillingConflictException("This card does not belong to the enterprise.");
        return method;
    }

    private string GetPublishableKey()
    {
        var key = configuration[$"{ConfigPath}:PublishableKey"];
        if (string.IsNullOrWhiteSpace(key) || !key.StartsWith("pk_test_", StringComparison.Ordinal))
            throw new InvalidOperationException("SaaS billing publishable test key is not configured.");
        return key;
    }

    public async Task HandleWebhookAsync(string payload, string signature, CancellationToken cancellationToken)
    {
        var secretName = configuration[$"{ConfigPath}:WebhookSecretName"];
        if (string.IsNullOrWhiteSpace(secretName)) throw new InvalidOperationException("SaaS billing webhook is not configured.");
        var webhookSecret = await secrets.GetKMSKeyAsync(secretName, cancellationToken);
        Event stripeEvent;
        try { stripeEvent = EventUtility.ConstructEvent(payload, signature, webhookSecret, throwOnApiVersionMismatch: false); }
        catch (Exception exception) when (exception is StripeException or FormatException)
        { throw new StripeWebhookSignatureException("Invalid Stripe signature.", exception); }

        await context.InTransactionAsync(async (transaction, token) =>
        {
            var processed = new SaasStripeWebhookEvent { Id = Guid.NewGuid(), StripeEventId = stripeEvent.Id,
                Type = stripeEvent.Type, ProcessedAtUtc = DateTime.UtcNow };
            context.SaasStripeWebhookEvents.Add(processed);
            try { await context.SaveChangesAsync(token); }
            catch (DbUpdateException)
            {
                context.Entry(processed).State = EntityState.Detached;
                if (await context.SaasStripeWebhookEvents.AnyAsync(row => row.StripeEventId == stripeEvent.Id, token)) return;
                throw;
            }

            var createdAt = stripeEvent.Created;
            Enterprise? enterprise = null;
            string? customerId = null;
            string? subscriptionId = null;
            string? status = null;
            DateTime? periodEnd = null;
            var cancelAtPeriodEnd = false;
            string? interval = null;
            var checkoutExpired = false;
            string? checkoutSessionId = null;

            if (stripeEvent.Data.Object is Session session && session.Mode == "subscription")
            {
                customerId = session.CustomerId;
                subscriptionId = session.SubscriptionId;
                checkoutSessionId = session.Id;
                checkoutExpired = stripeEvent.Type == "checkout.session.expired";
                if (Guid.TryParse(session.ClientReferenceId, out var id))
                    enterprise = await context.Enterprise.IgnoreQueryFilters().SingleOrDefaultAsync(row => row.Id == id, token);
            }
            else if (stripeEvent.Data.Object is Subscription subscription)
            {
                customerId = subscription.CustomerId;
                subscriptionId = subscription.Id;
                status = subscription.Status;
                periodEnd = subscription.Items?.Data.FirstOrDefault()?.CurrentPeriodEnd;
                cancelAtPeriodEnd = subscription.CancelAtPeriodEnd;
                interval = subscription.Items?.Data.FirstOrDefault()?.Price?.Recurring?.Interval;
            }
            if (enterprise is null && !string.IsNullOrWhiteSpace(customerId))
                enterprise = await context.Enterprise.IgnoreQueryFilters().SingleOrDefaultAsync(row => row.SaasStripeCustomerId == customerId, token);
            if (checkoutExpired && string.IsNullOrWhiteSpace(enterprise?.SaasStripeSubscriptionId)) status = "incomplete_expired";

            var linked = true;
            if (enterprise is not null && stripeEvent.Data.Object is Subscription)
            {
                var deleted = stripeEvent.Type == "customer.subscription.deleted";
                if (!deleted && !(enterprise.SaasStripeLastSubscriptionEventCreatedUtc > createdAt))
                {
                    var current = await new SubscriptionService(await CreateClientAsync(token))
                        .GetAsync(subscriptionId, cancellationToken: token);
                    customerId = current.CustomerId ?? customerId;
                    status = current.Status;
                    periodEnd = current.Items?.Data.FirstOrDefault()?.CurrentPeriodEnd;
                    cancelAtPeriodEnd = current.CancelAtPeriodEnd;
                    interval = current.Items?.Data.FirstOrDefault()?.Price?.Recurring?.Interval;
                    deleted = status == "canceled";
                }
                var nextStatus = deleted ? "canceled" : NullIfBlank(status);
                var nextCustomer = NullIfBlank(customerId);
                var nextInterval = NullIfBlank(interval);
                linked = await context.Enterprise.IgnoreQueryFilters()
                    .Where(row => row.Id == enterprise.Id &&
                        (row.SaasStripeLastSubscriptionEventCreatedUtc == null || row.SaasStripeLastSubscriptionEventCreatedUtc <= createdAt) &&
                        (deleted || !(row.SaasStripeSubscriptionId == subscriptionId && row.SaasSubscriptionStatus == "canceled")) &&
                        (row.SaasStripeSubscriptionId == null || row.SaasStripeSubscriptionId == subscriptionId || !OngoingStatuses.Contains(row.SaasSubscriptionStatus)))
                    .ExecuteUpdateAsync(set => set
                        .SetProperty(row => row.SaasStripeCustomerId, row => nextCustomer ?? row.SaasStripeCustomerId)
                        .SetProperty(row => row.SaasStripeSubscriptionId, subscriptionId)
                        .SetProperty(row => row.SaasSubscriptionStatus, row => nextStatus ?? row.SaasSubscriptionStatus)
                        .SetProperty(row => row.SaasSubscriptionPeriodEndUtc, row => periodEnd ?? row.SaasSubscriptionPeriodEndUtc)
                        .SetProperty(row => row.SaasSubscriptionInterval, row => nextInterval ?? row.SaasSubscriptionInterval)
                        .SetProperty(row => row.SaasSubscriptionCancelAtPeriodEnd, cancelAtPeriodEnd)
                        .SetProperty(row => row.SaasStripeLastSubscriptionEventCreatedUtc, createdAt), token) == 1;
            }
            else if (enterprise is not null && (enterprise.SaasStripeLastEventCreatedUtc is null || createdAt >= enterprise.SaasStripeLastEventCreatedUtc))
            {
                if (!string.IsNullOrWhiteSpace(subscriptionId))
                    linked = await context.Enterprise.IgnoreQueryFilters()
                        .Where(row => row.Id == enterprise.Id &&
                            (row.SaasStripeSubscriptionId == null || row.SaasStripeSubscriptionId == subscriptionId || !OngoingStatuses.Contains(row.SaasSubscriptionStatus)))
                        .ExecuteUpdateAsync(set => set
                            .SetProperty(row => row.SaasStripeSubscriptionId, subscriptionId)
                            .SetProperty(row => row.SaasStripeCheckoutSessionId,
                                row => row.SaasStripeCheckoutSessionId == checkoutSessionId ? null : row.SaasStripeCheckoutSessionId), token) == 1;
                if (!string.IsNullOrWhiteSpace(customerId)) enterprise.SaasStripeCustomerId = customerId;
                if (!string.IsNullOrWhiteSpace(status)) enterprise.SaasSubscriptionStatus = status;
                enterprise.SaasStripeLastEventCreatedUtc = createdAt;
            }

            if (!linked && enterprise is not null && !string.IsNullOrWhiteSpace(subscriptionId))
            {
                var current = await context.Enterprise.IgnoreQueryFilters().AsNoTracking().SingleAsync(row => row.Id == enterprise.Id, token);
                if (current.SaasStripeSubscriptionId != subscriptionId && IsOngoing(current.SaasSubscriptionStatus))
                {
                    await CancelDuplicateSubscriptionAsync(current, subscriptionId, token);
                    if (checkoutSessionId is not null)
                        await context.Enterprise.IgnoreQueryFilters()
                            .Where(row => row.Id == enterprise.Id && row.SaasStripeCheckoutSessionId == checkoutSessionId)
                            .ExecuteUpdateAsync(set => set.SetProperty(row => row.SaasStripeCheckoutSessionId, (string?)null), token);
                }
            }

            await context.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }, cancellationToken);
    }

    private static async Task<bool> IsEndedAsync(IStripeClient client, string? subscriptionId, CancellationToken cancellationToken) =>
        subscriptionId is not null &&
        (await new SubscriptionService(client).GetAsync(subscriptionId, cancellationToken: cancellationToken)).Status is "canceled" or "incomplete_expired";

    private static readonly string[] OngoingStatuses = ["active", "trialing", "past_due", "unpaid", "paused", "incomplete"];
    private static bool IsOngoing(string? status) => status is not null && OngoingStatuses.Contains(status);

    /// <summary>
    /// A second subscription for an enterprise that already pays for one: tagged erp_duplicate_of and cancelled at Stripe
    /// (Stripe's defaults, no proration invoice), its paid latest invoice refunded, and never linked to the enterprise. A tagged
    /// duplicate already cancelled is refunded again (idempotently) so a redelivery after a crash still refunds; an untagged
    /// cancelled subscription is an ordinary old one and is left alone.
    /// </summary>
    private async Task CancelDuplicateSubscriptionAsync(Enterprise enterprise, string subscriptionId, CancellationToken cancellationToken)
    {
        var client = await CreateClientAsync(cancellationToken);
        var subscriptions = new SubscriptionService(client);
        var duplicate = await subscriptions.GetAsync(subscriptionId, cancellationToken: cancellationToken);
        if (duplicate.Status == "incomplete_expired") return;
        if (duplicate.Status == "canceled")
        {
            if (duplicate.Metadata?.ContainsKey(DuplicateTag) != true) return;
        }
        else
        {
            await subscriptions.UpdateAsync(subscriptionId,
                new SubscriptionUpdateOptions { Metadata = new Dictionary<string, string> { [DuplicateTag] = enterprise.SaasStripeSubscriptionId ?? "" } },
                new RequestOptions { IdempotencyKey = $"erp-saas-duplicate-tag:{subscriptionId}" }, cancellationToken);
            await subscriptions.CancelAsync(subscriptionId, cancellationToken: cancellationToken);
            Log.Logger.Error("SaaS enterprise [{EnterpriseId}] bought a second subscription [{Duplicate}] while [{Current}] is {Status}; cancelled it",
                enterprise.Id, subscriptionId, enterprise.SaasStripeSubscriptionId, enterprise.SaasSubscriptionStatus);
        }

        var who = $"A empresa {enterprise.Name} ({enterprise.Id}) já tinha a assinatura {enterprise.SaasStripeSubscriptionId} e contratou outra, {subscriptionId}";
        string? refunded;
        try
        {
            refunded = await RefundLatestInvoiceAsync(client, duplicate, cancellationToken);
        }
        catch (StripeException exception) when (exception.StripeError?.Code == "charge_already_refunded")
        {
            refunded = "já estornada";
        }
        catch (StripeException exception)
        {
            Log.Logger.Fatal(exception, "SaaS duplicate subscription [{Duplicate}] of enterprise [{EnterpriseId}] was cancelled but its refund failed",
                subscriptionId, enterprise.Id);
            await AlertOnceAsync(subscriptionId, "URGENTE: estorno de assinatura SaaS duplicada falhou",
                $"{who}, que foi cancelada na Stripe, mas o estorno falhou ({exception.Message}). Estorne a fatura {duplicate.LatestInvoiceId} manualmente.");
            return;
        }
        await AlertOnceAsync(subscriptionId, "Assinatura SaaS duplicada cancelada",
            $"{who}, que foi cancelada na Stripe{(refunded is null ? " sem cobrança a estornar." : $" e estornada ({refunded}).")}");
    }

    private const string DuplicateTag = "erp_duplicate_of";

    /// <summary>One alert per title and duplicate subscription; a failure to alert is logged and never rolls back the webhook.</summary>
    private async Task AlertOnceAsync(string subscriptionId, string title, string body)
    {
        try
        {
            if (await context.Notification.IgnoreQueryFilters()
                    .AnyAsync(n => n.EnterpriseId == platformEnterpriseId && n.Title == title && n.Body.Contains(subscriptionId)))
                return;
            await PlatformAlert.RaiseAsync(context, platformEnterpriseId, title, body, DateTime.UtcNow);
        }
        catch (Exception exception)
        {
            Log.Logger.Error(exception, "Could not alert the platform about SaaS duplicate subscription [{Duplicate}]: {Title}", subscriptionId, title);
            foreach (var entry in context.ChangeTracker.Entries<Notification>().Where(e => e.State == EntityState.Added).ToList())
                entry.State = EntityState.Detached;
        }
    }

    /// <summary>The refund id, or null when the duplicate's latest invoice charged nothing.</summary>
    private static async Task<string?> RefundLatestInvoiceAsync(IStripeClient client, Subscription duplicate, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(duplicate.LatestInvoiceId)) return null;
        var invoice = await new InvoiceService(client).GetAsync(duplicate.LatestInvoiceId,
            new InvoiceGetOptions { Expand = ["payments"] }, cancellationToken: cancellationToken);
        var paymentIntentId = invoice.AmountPaid > 0
            ? invoice.Payments?.Data.Select(payment => payment.Payment?.PaymentIntentId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id))
            : null;
        if (paymentIntentId is null) return null;
        var refund = await new RefundService(client).CreateAsync(new RefundCreateOptions { PaymentIntent = paymentIntentId },
            new RequestOptions { IdempotencyKey = $"erp-saas-duplicate-refund:{duplicate.Id}" }, cancellationToken);
        return refund.Id;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private Task<Enterprise> GetEnterpriseAsync(Guid enterpriseId, CancellationToken cancellationToken) => context.Enterprise
        .SingleAsync(row => row.Id == enterpriseId && row.IsActive == true, cancellationToken);

    private bool IsEnabled() => bool.TryParse(configuration[$"{ConfigPath}:Enabled"], out var enabled) && enabled;
    private void EnsureEnabled() { if (!IsEnabled()) throw new InvalidOperationException("SaaS Stripe billing is disabled."); }
    private long? ReadAmount(string name) => long.TryParse(configuration[$"{ConfigPath}:{name}"], NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    private async Task<IStripeClient> CreateClientAsync(CancellationToken cancellationToken)
    {
        var name = configuration[$"{ConfigPath}:SecretKeyName"];
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("SaaS Stripe credentials are not configured.");
        var key = await secrets.GetKMSKeyAsync(name, cancellationToken);
        if (!key.StartsWith("sk_test_", StringComparison.Ordinal)) throw new InvalidOperationException("SaaS billing currently requires a Stripe test-mode key.");
        return stripeClient ?? StripeClients.Create(key);
    }

    private static string AddQuery(string url, string key, string value) =>
        $"{url}{(url.Contains('?') ? '&' : '?')}{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}";
}

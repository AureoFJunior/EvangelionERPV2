using EvangelionERPV2.TestSupport;
using System.Security.Cryptography;
using System.Text;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Utils;
using EvangelionERPV2.StorefrontModule.Application.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using Stripe;
using Stripe.Checkout;

namespace EvangelionERPV2.StorefrontModule.Test;

public sealed class SaasBillingServiceTests : IDisposable
{
    private const string WebhookSecret = "whsec_saas-test-secret";
    private static readonly Guid PlatformId = StorefrontTestContext.PlatformEnterpriseId;
    private readonly StorefrontTestContext _db = new();
    private readonly string _secretName = $"saas-webhook-{Guid.NewGuid():N}";

    public void Dispose() => _db.Dispose();

    private readonly Mock<IStripeClient> _stripe = new(MockBehavior.Strict);

    private readonly string _keyName = $"saas-key-{Guid.NewGuid():N}";

    private SaasBillingService Service(string? publishableKey = "pk_test_saas", bool enabled = true, string? monthly = "9900",
        string apiKey = "sk_test_saas")
    {
        var secrets = new Mock<IAmazonSecretsManager>();
        secrets.Setup(client => client.GetSecretValueAsync(It.Is<GetSecretValueRequest>(request => request.SecretId == _keyName),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetSecretValueResponse { SecretString = apiKey });
        secrets.Setup(client => client.GetSecretValueAsync(It.Is<GetSecretValueRequest>(request => request.SecretId == _secretName),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetSecretValueResponse { SecretString = WebhookSecret });
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Stripe:SaasBilling:WebhookSecretName"] = _secretName,
            ["Stripe:SaasBilling:SecretKeyName"] = _keyName,
            ["Stripe:SaasBilling:Enabled"] = enabled.ToString(),
            ["Stripe:SaasBilling:MonthlyAmountMinor"] = monthly,
            ["Stripe:SaasBilling:AnnualAmountMinor"] = "99000",
            ["Stripe:SaasBilling:ReturnUrl"] = "https://erp.example/billing",
            ["Stripe:SaasBilling:PublishableKey"] = publishableKey,
            ["Storefront:SavedCards:StripeTest:PublishableKey"] = "pk_test_storefront",
            ["Storefront:PlatformEnterpriseId"] = PlatformId.ToString()
        }).Build();
        return new SaasBillingService(_db.CreateContext(), new AWSKMSKeyProvider(secrets.Object, configuration), configuration, _stripe.Object);
    }

    private static string Sign(string payload)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(WebhookSecret),
            Encoding.UTF8.GetBytes($"{timestamp}.{payload}")));
        return $"t={timestamp},v1={signature}";
    }

    private static string SubscriptionEvent(string eventId, string type, long created, string status, string customerId = "cus_saas",
        bool cancelAtPeriodEnd = false) => """
        {"id":"EVT","object":"event","api_version":"2020-08-27","created":CREATED,"type":"TYPE","request":null,
         "data":{"object":{"id":"sub_saas","object":"subscription","customer":"CUSTOMER","status":"STATUS",
         "cancel_at_period_end":CANCEL,"items":{"object":"list","data":[]}}}}
        """.Replace("EVT", eventId).Replace("CREATED", created.ToString()).Replace("TYPE", type)
        .Replace("CUSTOMER", customerId).Replace("STATUS", status).Replace("CANCEL", cancelAtPeriodEnd ? "true" : "false");

    private void StripeSays(string status, bool cancelAtPeriodEnd = false) =>
        StripeReturns(HttpMethod.Get, "/v1/subscriptions/sub_saas",
            new Subscription { Id = "sub_saas", CustomerId = "cus_saas", Status = status, CancelAtPeriodEnd = cancelAtPeriodEnd });

    private async Task<Enterprise> SeedEnterpriseAsync(string? status = null)
    {
        var enterprise = new Enterprise
        {
            Id = Guid.NewGuid(), Name = "Tenant", Email = "t@example.com", IsActive = true,
            SaasStripeCustomerId = "cus_saas", SaasStripeSubscriptionId = "sub_saas", SaasSubscriptionStatus = status
        };
        await _db.SeedAsync(enterprise);
        return enterprise;
    }

    private async Task<Enterprise> ReloadAsync(Guid id)
    {
        using var context = _db.CreateContext();
        return await context.Enterprise.IgnoreQueryFilters().AsNoTracking().SingleAsync(row => row.Id == id);
    }

    [Fact]
    public async Task Webhook_AcceptsValidSignatureWhenEventApiVersionDiffersFromSdk()
    {
        var enterprise = await SeedEnterpriseAsync();
        var payload = SubscriptionEvent("evt_saas_1", "customer.subscription.updated", 1_800_000_000, "active");
        StripeSays("active");

        await Service().HandleWebhookAsync(payload, Sign(payload), CancellationToken.None);

        Assert.Equal("active", (await ReloadAsync(enterprise.Id)).SaasSubscriptionStatus);
    }

    private void StripeReturns<T>(HttpMethod method, string path, T result) where T : IStripeEntity =>
        _stripe.Setup(client => client.RequestAsync<T>(method, path, It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

    private static PaymentMethod Card(string id, string customerId) =>
        new() { Id = id, Type = "card", CustomerId = customerId, Card = new PaymentMethodCard { Brand = "visa", Last4 = "4242" } };

    [Fact]
    public async Task Webhook_DuplicateDeliveryIsAcknowledgedWithoutReapplying()
    {
        var enterprise = await SeedEnterpriseAsync();
        var payload = SubscriptionEvent("evt_saas_dup", "customer.subscription.updated", 1_800_000_000, "active");
        StripeSays("active");
        await Service().HandleWebhookAsync(payload, Sign(payload), CancellationToken.None);
        using (var context = _db.CreateContext())
            await context.Enterprise.IgnoreQueryFilters().Where(row => row.Id == enterprise.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.SaasSubscriptionStatus, "changed-meanwhile"));

        await Service().HandleWebhookAsync(payload, Sign(payload), CancellationToken.None);

        Assert.Equal("changed-meanwhile", (await ReloadAsync(enterprise.Id)).SaasSubscriptionStatus);
        using var check = _db.CreateContext();
        Assert.Equal(1, await check.SaasStripeWebhookEvents.CountAsync(row => row.StripeEventId == "evt_saas_dup"));
    }

    [Theory]
    [InlineData(CommitFault.None)]
    [InlineData(CommitFault.RolledBack)]
    [InlineData(CommitFault.AcknowledgementLost)]
    public async Task Webhook_OlderEventArrivingLateDoesNotOverwriteNewerState(CommitFault fault)
    {
        var enterprise = await SeedEnterpriseAsync();
        var newer = SubscriptionEvent("evt_saas_newer", "customer.subscription.updated", 1_800_000_200, "past_due");
        var older = SubscriptionEvent("evt_saas_older", "customer.subscription.updated", 1_800_000_100, "active");
        StripeSays("past_due");

        _db.Commits.Fault = fault;
        await Service().HandleWebhookAsync(newer, Sign(newer), CancellationToken.None);
        await Service().HandleWebhookAsync(older, Sign(older), CancellationToken.None);

        Assert.Equal("past_due", (await ReloadAsync(enterprise.Id)).SaasSubscriptionStatus);
        Assert.Equal(fault != CommitFault.None, _db.Commits.Failed > 0);
    }

    [Fact]
    public async Task Webhook_TwoSubscriptionEventsAtOnce_LeaveTheNewerState_WhicheverSavesLast()
    {
        var enterprise = await SeedEnterpriseAsync();
        var newer = SubscriptionEvent("evt_saas_race_newer", "customer.subscription.updated", 1_800_000_200, "past_due");
        var older = SubscriptionEvent("evt_saas_race_older", "customer.subscription.updated", 1_800_000_100, "active");
        StripeSays("past_due");

        await Task.WhenAll(
            Task.Run(() => Service().HandleWebhookAsync(older, Sign(older), CancellationToken.None)),
            Task.Run(() => Service().HandleWebhookAsync(newer, Sign(newer), CancellationToken.None)));

        var saved = await ReloadAsync(enterprise.Id);
        Assert.Equal(("past_due", new DateTime(2027, 1, 15, 8, 3, 20)), (saved.SaasSubscriptionStatus, saved.SaasStripeLastSubscriptionEventCreatedUtc));
    }

    [Fact]
    public async Task Webhook_AnUpdateInTheSameSecondAfterTheDeletion_DoesNotReviveTheSubscription()
    {
        var enterprise = await SeedEnterpriseAsync("active");
        var deleted = SubscriptionEvent("evt_tie_deleted", "customer.subscription.deleted", 1_800_000_000, "canceled");
        var updated = SubscriptionEvent("evt_tie_updated", "customer.subscription.updated", 1_800_000_000, "active");
        StripeReturns(HttpMethod.Get, "/v1/subscriptions/sub_saas", new Subscription { Id = "sub_saas", Status = "active" });

        await Service().HandleWebhookAsync(deleted, Sign(deleted), CancellationToken.None);
        await Service().HandleWebhookAsync(updated, Sign(updated), CancellationToken.None);

        Assert.Equal("canceled", (await ReloadAsync(enterprise.Id)).SaasSubscriptionStatus);
    }

    [Fact]
    public async Task Webhook_ALateCreatedInTheSameSecondAsTheAppliedUpdate_TakesStripesCurrentState()
    {
        var enterprise = await SeedEnterpriseAsync();
        var updated = SubscriptionEvent("evt_tie_active", "customer.subscription.updated", 1_800_000_000, "active");
        var created = SubscriptionEvent("evt_tie_created", "customer.subscription.created", 1_800_000_000, "incomplete");
        StripeReturns(HttpMethod.Get, "/v1/subscriptions/sub_saas", new Subscription { Id = "sub_saas", CustomerId = "cus_saas", Status = "active" });

        await Service().HandleWebhookAsync(updated, Sign(updated), CancellationToken.None);
        await Service().HandleWebhookAsync(created, Sign(created), CancellationToken.None);

        Assert.Equal("active", (await ReloadAsync(enterprise.Id)).SaasSubscriptionStatus);
    }

    [Fact]
    public async Task Webhook_ATieWhereStripeSaysCanceled_EndsCanceled()
    {
        var enterprise = await SeedEnterpriseAsync();
        var first = SubscriptionEvent("evt_tie_first", "customer.subscription.updated", 1_800_000_000, "active");
        var second = SubscriptionEvent("evt_tie_second", "customer.subscription.updated", 1_800_000_000, "active");
        StripeReturns(HttpMethod.Get, "/v1/subscriptions/sub_saas", new Subscription { Id = "sub_saas", Status = "canceled" });

        await Service().HandleWebhookAsync(first, Sign(first), CancellationToken.None);
        await Service().HandleWebhookAsync(second, Sign(second), CancellationToken.None);

        Assert.Equal("canceled", (await ReloadAsync(enterprise.Id)).SaasSubscriptionStatus);
    }

    [Fact]
    public async Task Webhook_ParallelCreatedAndUpdatedInTheSameSecond_BothWriteStripesCurrentState()
    {
        var enterprise = await SeedEnterpriseAsync();
        var created = SubscriptionEvent("evt_par_created", "customer.subscription.created", 1_800_000_000, "incomplete");
        var updated = SubscriptionEvent("evt_par_updated", "customer.subscription.updated", 1_800_000_000, "active");
        StripeSays("active");

        await Task.WhenAll(
            Task.Run(() => Service().HandleWebhookAsync(created, Sign(created), CancellationToken.None)),
            Task.Run(() => Service().HandleWebhookAsync(updated, Sign(updated), CancellationToken.None)));

        Assert.Equal("active", (await ReloadAsync(enterprise.Id)).SaasSubscriptionStatus);
    }

    [Fact]
    public async Task Webhook_AStripeLookupError_Throws_SoStripeRedelivers()
    {
        var enterprise = await SeedEnterpriseAsync("active");
        var created = SubscriptionEvent("evt_lookup_fail", "customer.subscription.created", 1_800_000_000, "incomplete");
        _stripe.Setup(c => c.RequestAsync<Subscription>(HttpMethod.Get, "/v1/subscriptions/sub_saas", It.IsAny<BaseOptions>(),
            It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>())).ThrowsAsync(new StripeException("down"));

        await Assert.ThrowsAsync<StripeException>(() => Service().HandleWebhookAsync(created, Sign(created), CancellationToken.None));

        Assert.Equal("active", (await ReloadAsync(enterprise.Id)).SaasSubscriptionStatus);
        using var check = _db.CreateContext();
        Assert.False(await check.SaasStripeWebhookEvents.AnyAsync(row => row.StripeEventId == "evt_lookup_fail"));
    }

    [Theory]
    [InlineData(CommitFault.None)]
    [InlineData(CommitFault.RolledBack)]
    [InlineData(CommitFault.AcknowledgementLost)]
    public async Task Webhook_SubscriptionDeletedMarksEnterpriseCanceled(CommitFault fault)
    {
        var enterprise = await SeedEnterpriseAsync("active");
        var payload = SubscriptionEvent("evt_saas_deleted", "customer.subscription.deleted", 1_800_000_000, "active");

        _db.Commits.Fault = fault;
        await Service().HandleWebhookAsync(payload, Sign(payload), CancellationToken.None);

        Assert.Equal("canceled", (await ReloadAsync(enterprise.Id)).SaasSubscriptionStatus);
        Assert.Equal(fault != CommitFault.None, _db.Commits.Failed > 0);
    }

    [Fact]
    public async Task UpdateCancellation_SchedulesCancelAtPeriodEnd()
    {
        var enterprise = await SeedEnterpriseAsync("active");
        var periodEnd = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        StripeReturns(HttpMethod.Get, "/v1/subscriptions/sub_saas", new Subscription { Id = "sub_saas", CustomerId = "cus_saas", Status = "active" });
        StripeReturns(HttpMethod.Post, "/v1/subscriptions/sub_saas", new Subscription
        {
            Id = "sub_saas", CustomerId = "cus_saas", Status = "active", CancelAtPeriodEnd = true,
            Items = new StripeList<SubscriptionItem> { Data = [new SubscriptionItem { CurrentPeriodEnd = periodEnd }] }
        });

        await Service().UpdateSubscriptionCancellationAsync(enterprise.Id, true, CancellationToken.None);

        var saved = await ReloadAsync(enterprise.Id);
        Assert.True(saved.SaasSubscriptionCancelAtPeriodEnd);
        Assert.Equal(periodEnd, saved.SaasSubscriptionPeriodEndUtc);
    }

    [Fact]
    public async Task UpdateCancellation_RefusesSubscriptionOfAnotherCustomer()
    {
        var enterprise = await SeedEnterpriseAsync("active");
        StripeReturns(HttpMethod.Get, "/v1/subscriptions/sub_saas", new Subscription { Id = "sub_saas", CustomerId = "cus_other", Status = "active" });

        await Assert.ThrowsAsync<SaasBillingConflictException>(() =>
            Service().UpdateSubscriptionCancellationAsync(enterprise.Id, true, CancellationToken.None));

        _stripe.Verify(client => client.RequestAsync<Subscription>(HttpMethod.Post, It.IsAny<string>(), It.IsAny<BaseOptions>(),
            It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RemoveCard_RefusesTheLastCardOfAnActiveSubscription()
    {
        var enterprise = await SeedEnterpriseAsync("active");
        StripeReturns(HttpMethod.Get, "/v1/payment_methods/pm_only", Card("pm_only", "cus_saas"));
        StripeReturns(HttpMethod.Get, "/v1/customers/cus_saas", new Stripe.Customer { Id = "cus_saas" });
        StripeReturns(HttpMethod.Get, "/v1/subscriptions/sub_saas", new Subscription { Id = "sub_saas", CustomerId = "cus_saas", Status = "active" });
        StripeReturns(HttpMethod.Get, "/v1/payment_methods", new StripeList<PaymentMethod> { Data = [Card("pm_only", "cus_saas")] });

        var error = await Assert.ThrowsAsync<SaasBillingConflictException>(() =>
            Service().RemovePaymentMethodAsync(enterprise.Id, "pm_only", CancellationToken.None));

        Assert.Contains("last card", error.Message);
    }

    [Fact]
    public async Task RemoveCard_RefusesACardOfAnotherEnterprise()
    {
        var enterprise = await SeedEnterpriseAsync("active");
        StripeReturns(HttpMethod.Get, "/v1/payment_methods/pm_foreign", Card("pm_foreign", "cus_other"));

        await Assert.ThrowsAsync<SaasBillingConflictException>(() =>
            Service().RemovePaymentMethodAsync(enterprise.Id, "pm_foreign", CancellationToken.None));
    }

    [Fact]
    public async Task CardSetup_DoesNotBorrowTheStorefrontPublishableKey()
    {
        var enterprise = await SeedEnterpriseAsync("active");
        StripeReturns(HttpMethod.Post, "/v1/checkout/sessions", new Session { Id = "cs_saas", ClientSecret = "cs_secret" });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Service(publishableKey: null).CreateCardSetupCheckoutAsync(enterprise.Id, CancellationToken.None));
        Assert.Equal("pk_test_saas", (await Service().CreateCardSetupCheckoutAsync(enterprise.Id, CancellationToken.None)).PublishableKey);
    }

    private Func<BaseOptions?> Captures<T>(HttpMethod method, string path, T result) where T : IStripeEntity
    {
        BaseOptions? sent = null;
        _stripe.Setup(client => client.RequestAsync<T>(method, path, It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()))
            .Callback((HttpMethod _, string _, BaseOptions options, RequestOptions _, CancellationToken _) => sent = options)
            .ReturnsAsync(result);
        return () => sent;
    }

    private static PaymentMethod Card(string id, string customerId, string last4) =>
        new() { Id = id, Type = "card", CustomerId = customerId, Card = new PaymentMethodCard { Brand = "visa", Last4 = last4, ExpMonth = 1, ExpYear = 2031 } };

    [Fact]
    public async Task Overview_ListsCards_AndFallsBackToTheSubscriptionsDefaultCard()
    {
        var enterprise = await SeedEnterpriseAsync("active");
        StripeReturns(HttpMethod.Get, "/v1/customers/cus_saas", new Stripe.Customer { Id = "cus_saas", InvoiceSettings = new CustomerInvoiceSettings() });
        StripeReturns(HttpMethod.Get, "/v1/subscriptions/sub_saas", new Subscription { Id = "sub_saas", DefaultPaymentMethodId = "pm_b" });
        StripeReturns(HttpMethod.Get, "/v1/payment_methods",
            new StripeList<PaymentMethod> { Data = [Card("pm_a", "cus_saas", "1111"), Card("pm_b", "cus_saas", "2222")] });

        var overview = await Service().GetOverviewAsync(enterprise.Id, CancellationToken.None);

        Assert.True(overview.Enabled);
        Assert.Equal(("active", 9900L, 99000L), (overview.Status, overview.MonthlyAmountMinor!.Value, overview.AnnualAmountMinor!.Value));
        Assert.Equal([("pm_a", "1111", false), ("pm_b", "2222", true)], overview.Cards.Select(card => (card.Id, card.Last4, card.IsDefault)));
    }

    [Fact]
    public async Task Overview_WhenDisabled_ShowsNoCardsAndNeverCallsStripe()
    {
        var enterprise = await SeedEnterpriseAsync("active");

        var overview = await Service(enabled: false).GetOverviewAsync(enterprise.Id, CancellationToken.None);

        Assert.False(overview.Enabled);
        Assert.Empty(overview.Cards);
        _stripe.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Checkout_CreatesTheStripeCustomerOnce_AndAsksForAMonthlyBrlSubscription()
    {
        var enterprise = new Enterprise { Id = Guid.NewGuid(), Name = "Tenant", Email = "t@example.com", IsActive = true };
        await _db.SeedAsync(enterprise);
        var customer = Captures(HttpMethod.Post, "/v1/customers", new Stripe.Customer { Id = "cus_new" });
        var session = Captures(HttpMethod.Post, "/v1/checkout/sessions", new Session { Id = "cs_saas", ClientSecret = "cs_saas_secret" });

        var checkout = await Service().CreateCheckoutAsync(enterprise.Id, "month", CancellationToken.None);

        Assert.Equal(new SaasBillingCheckout("cs_saas_secret", "pk_test_saas"), checkout);
        Assert.Equal(enterprise.Id.ToString(), Assert.IsType<CustomerCreateOptions>(customer()).Metadata["erp_enterprise_id"]);
        var options = Assert.IsType<SessionCreateOptions>(session());
        var price = Assert.Single(options.LineItems).PriceData;
        Assert.Equal(("subscription", "cus_new", enterprise.Id.ToString(), "https://erp.example/billing?billing=complete"),
            (options.Mode, options.Customer, options.ClientReferenceId, options.ReturnUrl));
        Assert.Equal(("brl", 9900L, "month"), (price.Currency, price.UnitAmount!.Value, price.Recurring.Interval));
        var saved = await ReloadAsync(enterprise.Id);
        Assert.Equal(("cus_new", "cs_saas"), (saved.SaasStripeCustomerId, saved.SaasStripeCheckoutSessionId));
    }

    [Theory]
    [InlineData("week", null, typeof(ArgumentException))]
    [InlineData("month", null, typeof(InvalidOperationException))]
    [InlineData("month", "active", typeof(SaasBillingConflictException))]
    [InlineData("month", "past_due", typeof(SaasBillingConflictException))]
    public async Task Checkout_RefusesABadInterval_AMissingPrice_AndASecondSubscription(string interval, string? status, Type expected)
    {
        var enterprise = await SeedEnterpriseAsync(status);
        var service = Service(monthly: status is null && interval == "month" ? null : "9900");

        var error = await Record.ExceptionAsync(() => service.CreateCheckoutAsync(enterprise.Id, interval, CancellationToken.None));

        Assert.IsType(expected, error);
        _stripe.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EveryManagementCall_RefusesWhileBillingIsDisabled()
    {
        var enterprise = await SeedEnterpriseAsync("active");
        var service = Service(enabled: false);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateCheckoutAsync(enterprise.Id, "month", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateCardSetupCheckoutAsync(enterprise.Id, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetDefaultPaymentMethodAsync(enterprise.Id, "pm_a", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RemovePaymentMethodAsync(enterprise.Id, "pm_a", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateSubscriptionCancellationAsync(enterprise.Id, true, CancellationToken.None));
        _stripe.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SetDefaultCard_UpdatesTheCustomerAndTheSubscription()
    {
        var enterprise = await SeedEnterpriseAsync("active");
        StripeReturns(HttpMethod.Get, "/v1/payment_methods/pm_b", Card("pm_b", "cus_saas", "2222"));
        StripeReturns(HttpMethod.Get, "/v1/subscriptions/sub_saas", new Subscription { Id = "sub_saas", CustomerId = "cus_saas", Status = "active" });
        var customer = Captures(HttpMethod.Post, "/v1/customers/cus_saas", new Stripe.Customer { Id = "cus_saas" });
        var subscription = Captures(HttpMethod.Post, "/v1/subscriptions/sub_saas", new Subscription { Id = "sub_saas" });

        await Service().SetDefaultPaymentMethodAsync(enterprise.Id, "pm_b", CancellationToken.None);

        Assert.Equal("pm_b", Assert.IsType<CustomerUpdateOptions>(customer()).InvoiceSettings.DefaultPaymentMethod);
        Assert.Equal("pm_b", Assert.IsType<SubscriptionUpdateOptions>(subscription()).DefaultPaymentMethod);
    }

    [Fact]
    public async Task SetDefaultCard_RefusesACardOfAnotherCustomer_AndABlankId()
    {
        var enterprise = await SeedEnterpriseAsync("active");
        StripeReturns(HttpMethod.Get, "/v1/payment_methods/pm_x", Card("pm_x", "cus_other", "9999"));

        await Assert.ThrowsAsync<SaasBillingConflictException>(() => Service().SetDefaultPaymentMethodAsync(enterprise.Id, "pm_x", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => Service().SetDefaultPaymentMethodAsync(enterprise.Id, " ", CancellationToken.None));
    }

    [Fact]
    public async Task RemoveCard_DetachesASpareCard_OfAnActiveSubscription()
    {
        var enterprise = await SeedEnterpriseAsync("active");
        StripeReturns(HttpMethod.Get, "/v1/payment_methods/pm_a", Card("pm_a", "cus_saas", "1111"));
        StripeReturns(HttpMethod.Get, "/v1/customers/cus_saas", new Stripe.Customer
            { Id = "cus_saas", InvoiceSettings = new CustomerInvoiceSettings { DefaultPaymentMethodId = "pm_b" } });
        StripeReturns(HttpMethod.Get, "/v1/subscriptions/sub_saas",
            new Subscription { Id = "sub_saas", CustomerId = "cus_saas", Status = "active", DefaultPaymentMethodId = "pm_b" });
        StripeReturns(HttpMethod.Get, "/v1/payment_methods",
            new StripeList<PaymentMethod> { Data = [Card("pm_a", "cus_saas", "1111"), Card("pm_b", "cus_saas", "2222")] });
        StripeReturns(HttpMethod.Post, "/v1/payment_methods/pm_a/detach", Card("pm_a", "cus_saas", "1111"));

        await Service().RemovePaymentMethodAsync(enterprise.Id, "pm_a", CancellationToken.None);

        _stripe.Verify(client => client.RequestAsync<PaymentMethod>(HttpMethod.Post, "/v1/payment_methods/pm_a/detach", It.IsAny<BaseOptions>(),
            It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RemoveCard_RefusesTheDefaultCardOfAnActiveSubscription()
    {
        var enterprise = await SeedEnterpriseAsync("active");
        StripeReturns(HttpMethod.Get, "/v1/payment_methods/pm_b", Card("pm_b", "cus_saas", "2222"));
        StripeReturns(HttpMethod.Get, "/v1/customers/cus_saas", new Stripe.Customer
            { Id = "cus_saas", InvoiceSettings = new CustomerInvoiceSettings { DefaultPaymentMethodId = "pm_b" } });
        StripeReturns(HttpMethod.Get, "/v1/subscriptions/sub_saas", new Subscription { Id = "sub_saas", CustomerId = "cus_saas", Status = "active" });
        StripeReturns(HttpMethod.Get, "/v1/payment_methods",
            new StripeList<PaymentMethod> { Data = [Card("pm_a", "cus_saas", "1111"), Card("pm_b", "cus_saas", "2222")] });

        var error = await Assert.ThrowsAsync<SaasBillingConflictException>(() =>
            Service().RemovePaymentMethodAsync(enterprise.Id, "pm_b", CancellationToken.None));

        Assert.Contains("default card", error.Message);
    }

    [Fact]
    public async Task RemoveCard_WithoutASubscription_ClearsTheDefaultBeforeDetaching()
    {
        var enterprise = new Enterprise { Id = Guid.NewGuid(), Name = "Tenant", Email = "t@example.com", IsActive = true, SaasStripeCustomerId = "cus_saas" };
        await _db.SeedAsync(enterprise);
        StripeReturns(HttpMethod.Get, "/v1/payment_methods/pm_a", Card("pm_a", "cus_saas", "1111"));
        StripeReturns(HttpMethod.Get, "/v1/customers/cus_saas", new Stripe.Customer
            { Id = "cus_saas", InvoiceSettings = new CustomerInvoiceSettings { DefaultPaymentMethodId = "pm_a" } });
        var cleared = Captures(HttpMethod.Post, "/v1/customers/cus_saas", new Stripe.Customer { Id = "cus_saas" });
        StripeReturns(HttpMethod.Post, "/v1/payment_methods/pm_a/detach", Card("pm_a", "cus_saas", "1111"));

        await Service().RemovePaymentMethodAsync(enterprise.Id, "pm_a", CancellationToken.None);

        Assert.Equal("", Assert.IsType<CustomerUpdateOptions>(cleared()).InvoiceSettings.DefaultPaymentMethod);
    }

    [Fact]
    public async Task CardSetup_RequiresAStripeCustomerFirst_AndAsksForASetupSession()
    {
        var newcomer = new Enterprise { Id = Guid.NewGuid(), Name = "New", Email = "n@example.com", IsActive = true };
        await _db.SeedAsync(newcomer);
        var enterprise = await SeedEnterpriseAsync("active");
        var session = Captures(HttpMethod.Post, "/v1/checkout/sessions", new Session { Id = "cs_setup", ClientSecret = "cs_setup_secret" });

        await Assert.ThrowsAsync<SaasBillingConflictException>(() => Service().CreateCardSetupCheckoutAsync(newcomer.Id, CancellationToken.None));
        await Service().CreateCardSetupCheckoutAsync(enterprise.Id, CancellationToken.None);

        var options = Assert.IsType<SessionCreateOptions>(session());
        Assert.Equal(("setup", "cus_saas", "https://erp.example/billing?billing=card-updated"), (options.Mode, options.Customer, options.ReturnUrl));
    }

    [Fact]
    public async Task UpdateCancellation_RefusesWithoutASubscription_OrInAFinalStatus()
    {
        var newcomer = new Enterprise { Id = Guid.NewGuid(), Name = "New", Email = "n@example.com", IsActive = true };
        await _db.SeedAsync(newcomer);
        var enterprise = await SeedEnterpriseAsync("canceled");
        StripeReturns(HttpMethod.Get, "/v1/subscriptions/sub_saas", new Subscription { Id = "sub_saas", CustomerId = "cus_saas", Status = "canceled" });

        await Assert.ThrowsAsync<SaasBillingConflictException>(() => Service().UpdateSubscriptionCancellationAsync(newcomer.Id, true, CancellationToken.None));
        await Assert.ThrowsAsync<SaasBillingConflictException>(() => Service().UpdateSubscriptionCancellationAsync(enterprise.Id, false, CancellationToken.None));
    }

    [Theory]
    [InlineData(CommitFault.None)]
    [InlineData(CommitFault.RolledBack)]
    [InlineData(CommitFault.AcknowledgementLost)]
    public async Task Webhook_CompletedSubscriptionCheckout_LinksTheEnterpriseNamedInClientReference(CommitFault fault)
    {
        var enterprise = new Enterprise { Id = Guid.NewGuid(), Name = "Tenant", Email = "t@example.com", IsActive = true };
        await _db.SeedAsync(enterprise);
        var payload = """
            {"id":"evt_cs","object":"event","api_version":"2020-08-27","created":1800000000,"type":"checkout.session.completed","request":null,
             "data":{"object":{"id":"cs_saas","object":"checkout.session","mode":"subscription","customer":"cus_linked","subscription":"sub_linked",
             "client_reference_id":"ENTERPRISE"}}}
            """.Replace("ENTERPRISE", enterprise.Id.ToString());

        _db.Commits.Fault = fault;
        await Service().HandleWebhookAsync(payload, Sign(payload), CancellationToken.None);

        var saved = await ReloadAsync(enterprise.Id);
        Assert.Equal(("cus_linked", "sub_linked"), (saved.SaasStripeCustomerId, saved.SaasStripeSubscriptionId));
        Assert.Equal(fault != CommitFault.None, _db.Commits.Failed > 0);
    }

    private static string ExpiredCheckoutEvent(string eventId, Guid enterpriseId) => """
        {"id":"EVT","object":"event","api_version":"2020-08-27","created":1800000300,"type":"checkout.session.expired","request":null,
         "data":{"object":{"id":"cs_abandoned","object":"checkout.session","mode":"subscription","customer":"cus_saas","subscription":null,
         "client_reference_id":"ENTERPRISE"}}}
        """.Replace("EVT", eventId).Replace("ENTERPRISE", enterpriseId.ToString());

    [Fact]
    public async Task Webhook_AbandonedCheckoutExpiring_LeavesAnActiveSubscriptionAlone()
    {
        var enterprise = await SeedEnterpriseAsync("active");
        var payload = ExpiredCheckoutEvent("evt_cs_expired_active", enterprise.Id);

        await Service().HandleWebhookAsync(payload, Sign(payload), CancellationToken.None);

        var saved = await ReloadAsync(enterprise.Id);
        Assert.Equal(("active", "sub_saas"), (saved.SaasSubscriptionStatus, saved.SaasStripeSubscriptionId));
    }

    [Fact]
    public async Task Webhook_ExpiredCheckoutWithoutASubscription_MarksItIncompleteExpired()
    {
        var enterprise = new Enterprise { Id = Guid.NewGuid(), Name = "Tenant", Email = "t@example.com", IsActive = true, SaasStripeCustomerId = "cus_saas" };
        await _db.SeedAsync(enterprise);
        var payload = ExpiredCheckoutEvent("evt_cs_expired_new", enterprise.Id);

        await Service().HandleWebhookAsync(payload, Sign(payload), CancellationToken.None);

        Assert.Equal("incomplete_expired", (await ReloadAsync(enterprise.Id)).SaasSubscriptionStatus);
    }

    [Fact]
    public async Task Webhook_SubscriptionEventOlderThanALaterCheckoutEvent_IsStillApplied()
    {
        var enterprise = new Enterprise { Id = Guid.NewGuid(), Name = "Tenant", Email = "t@example.com", IsActive = true };
        await _db.SeedAsync(enterprise);
        var checkout = """
            {"id":"evt_cs_first","object":"event","api_version":"2020-08-27","created":1800000200,"type":"checkout.session.completed","request":null,
             "data":{"object":{"id":"cs_saas","object":"checkout.session","mode":"subscription","customer":"cus_saas","subscription":"sub_saas",
             "client_reference_id":"ENTERPRISE"}}}
            """.Replace("ENTERPRISE", enterprise.Id.ToString());
        var subscription = SubscriptionEvent("evt_sub_late", "customer.subscription.created", 1_800_000_100, "active", cancelAtPeriodEnd: true);
        var olderSubscription = SubscriptionEvent("evt_sub_older", "customer.subscription.created", 1_800_000_050, "incomplete");
        StripeSays("active", cancelAtPeriodEnd: true);

        await Service().HandleWebhookAsync(checkout, Sign(checkout), CancellationToken.None);
        await Service().HandleWebhookAsync(subscription, Sign(subscription), CancellationToken.None);
        await Service().HandleWebhookAsync(checkout.Replace("evt_cs_first", "evt_cs_again"), Sign(checkout.Replace("evt_cs_first", "evt_cs_again")), CancellationToken.None);
        await Service().HandleWebhookAsync(olderSubscription, Sign(olderSubscription), CancellationToken.None);

        var saved = await ReloadAsync(enterprise.Id);
        Assert.Equal(("active", true), (saved.SaasSubscriptionStatus, saved.SaasSubscriptionCancelAtPeriodEnd));
    }

    [Fact]
    public async Task AnInjectedClient_IsStillRefusedWithALiveKey()
    {
        var enterprise = await SeedEnterpriseAsync("active");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Service(apiKey: "sk_live_saas").UpdateSubscriptionCancellationAsync(enterprise.Id, true, CancellationToken.None));
        _stripe.VerifyNoOtherCalls();
    }

    private async Task<Enterprise> SeedWithOpenCheckoutAsync()
    {
        var enterprise = new Enterprise
        {
            Id = Guid.NewGuid(), Name = "Tenant", Email = "t@example.com", IsActive = true,
            SaasStripeCustomerId = "cus_saas", SaasStripeCheckoutSessionId = "cs_first"
        };
        await _db.SeedAsync(enterprise);
        return enterprise;
    }

    private static Session BillingSession(string status, string interval = "month") => new()
    {
        Id = "cs_first", Status = status, ClientSecret = "cs_first_secret",
        Metadata = new Dictionary<string, string> { ["billing_interval"] = interval }
    };

    [Fact]
    public async Task Checkout_InASecondTab_HandsBackTheStillOpenSession()
    {
        var enterprise = await SeedWithOpenCheckoutAsync();
        StripeReturns(HttpMethod.Get, "/v1/checkout/sessions/cs_first", BillingSession("open"));

        var checkout = await Service().CreateCheckoutAsync(enterprise.Id, "month", CancellationToken.None);

        Assert.Equal("cs_first_secret", checkout.ClientSecret);
        _stripe.Verify(c => c.RequestAsync<Session>(HttpMethod.Post, "/v1/checkout/sessions", It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Checkout_ForAnotherInterval_ExpiresTheOpenSessionBeforeOpeningANewOne()
    {
        var enterprise = await SeedWithOpenCheckoutAsync();
        StripeReturns(HttpMethod.Get, "/v1/checkout/sessions/cs_first", BillingSession("open", "year"));
        StripeReturns(HttpMethod.Post, "/v1/checkout/sessions/cs_first/expire", BillingSession("expired", "year"));
        StripeReturns(HttpMethod.Post, "/v1/checkout/sessions", new Session { Id = "cs_second", ClientSecret = "cs_second_secret" });

        var checkout = await Service().CreateCheckoutAsync(enterprise.Id, "month", CancellationToken.None);

        Assert.Equal(("cs_second_secret", "cs_second"), (checkout.ClientSecret, (await ReloadAsync(enterprise.Id)).SaasStripeCheckoutSessionId));
        _stripe.Verify(c => c.RequestAsync<Session>(HttpMethod.Post, "/v1/checkout/sessions/cs_first/expire", It.IsAny<BaseOptions>(),
            It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Checkout_RefusesWhileTheLastSessionIsCompleteButNotYetActive()
    {
        var enterprise = await SeedWithOpenCheckoutAsync();
        StripeReturns(HttpMethod.Get, "/v1/checkout/sessions/cs_first", BillingSession("complete"));

        await Assert.ThrowsAsync<SaasBillingConflictException>(() => Service().CreateCheckoutAsync(enterprise.Id, "month", CancellationToken.None));
    }

    [Fact]
    public async Task Checkout_LosingTheRaceToAnotherTab_ExpiresItsOwnNewSession()
    {
        var enterprise = await SeedWithOpenCheckoutAsync();
        StripeReturns(HttpMethod.Get, "/v1/checkout/sessions/cs_first", BillingSession("expired"));
        _stripe.Setup(c => c.RequestAsync<Session>(HttpMethod.Post, "/v1/checkout/sessions", It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                using var other = _db.CreateContext();
                await other.Enterprise.IgnoreQueryFilters().Where(row => row.Id == enterprise.Id)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.SaasStripeCheckoutSessionId, "cs_other_tab"));
                return new Session { Id = "cs_mine", ClientSecret = "cs_mine_secret" };
            });
        StripeReturns(HttpMethod.Post, "/v1/checkout/sessions/cs_mine/expire", new Session { Id = "cs_mine", Status = "expired" });

        await Assert.ThrowsAsync<SaasBillingConflictException>(() => Service().CreateCheckoutAsync(enterprise.Id, "month", CancellationToken.None));

        Assert.Equal("cs_other_tab", (await ReloadAsync(enterprise.Id)).SaasStripeCheckoutSessionId);
    }

    private static string CompletedCheckout(string eventId, Guid enterpriseId, string subscriptionId) => """
        {"id":"EVT","object":"event","api_version":"2020-08-27","created":1800000400,"type":"checkout.session.completed","request":null,
         "data":{"object":{"id":"cs_second","object":"checkout.session","mode":"subscription","customer":"cus_saas","subscription":"SUB",
         "client_reference_id":"ENTERPRISE"}}}
        """.Replace("EVT", eventId).Replace("SUB", subscriptionId).Replace("ENTERPRISE", enterpriseId.ToString());

    [Fact]
    public async Task Webhook_ASecondSubscriptionWhileOneIsActive_IsCancelledAtStripe_AndThePlatformAlerted()
    {
        var enterprise = await SeedEnterpriseAsync("active");
        await _db.SeedAsync(new User
        {
            Id = Guid.NewGuid(), FirstName = "Plat", LastName = "Form", UserName = "platform", Password = "x", Email = "p@erp.local",
            ProfilePicture = "", PhoneNumber = "", IsServiceAccount = true, EnterpriseId = PlatformId, IsActive = true
        });
        StripeReturns(HttpMethod.Get, "/v1/subscriptions/sub_second", new Subscription { Id = "sub_second", Status = "active" });
        StripeReturns(HttpMethod.Delete, "/v1/subscriptions/sub_second", new Subscription { Id = "sub_second", Status = "canceled" });
        StripeReturns(HttpMethod.Post, "/v1/subscriptions/sub_second", new Subscription { Id = "sub_second", Status = "active" });
        var completed = CompletedCheckout("evt_cs_dup", enterprise.Id, "sub_second");
        var deleted = SubscriptionEvent("evt_sub_dup_deleted", "customer.subscription.deleted", 1_800_000_500, "canceled")
            .Replace("\"id\":\"sub_saas\"", "\"id\":\"sub_second\"");

        await Service().HandleWebhookAsync(completed, Sign(completed), CancellationToken.None);
        StripeReturns(HttpMethod.Get, "/v1/subscriptions/sub_second", new Subscription { Id = "sub_second", Status = "canceled" });
        await Service().HandleWebhookAsync(deleted, Sign(deleted), CancellationToken.None);

        var saved = await ReloadAsync(enterprise.Id);
        Assert.Equal(("sub_saas", "active"), (saved.SaasStripeSubscriptionId, saved.SaasSubscriptionStatus));
        _stripe.Verify(c => c.RequestAsync<Subscription>(HttpMethod.Delete, "/v1/subscriptions/sub_second", It.IsAny<BaseOptions>(),
            It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        using var check = _db.CreateContext();
        Assert.Contains("sub_second", (await check.Notification.IgnoreQueryFilters().SingleAsync()).Body);
    }

    private async Task SeedPlatformAccountAsync() => await _db.SeedAsync(new User
    {
        Id = Guid.NewGuid(), FirstName = "Plat", LastName = "Form", UserName = "platform", Password = "x", Email = "p@erp.local",
        ProfilePicture = "", PhoneNumber = "", IsServiceAccount = true, EnterpriseId = PlatformId, IsActive = true
    });

    private static string SubscriptionCreated(string eventId, string subscriptionId) =>
        SubscriptionEvent(eventId, "customer.subscription.created", 1_800_000_000, "active")
            .Replace("\"id\":\"sub_saas\"", $"\"id\":\"{subscriptionId}\"");

    [Fact]
    public async Task Webhook_TwoNewSubscriptionsAtOnce_LinkOne_AndCancelTheOther()
    {
        var enterprise = new Enterprise { Id = Guid.NewGuid(), Name = "Tenant", Email = "t@example.com", IsActive = true, SaasStripeCustomerId = "cus_saas" };
        await _db.SeedAsync(enterprise);
        foreach (var id in new[] { "sub_a", "sub_b" })
        {
            StripeReturns(HttpMethod.Get, $"/v1/subscriptions/{id}", new Subscription { Id = id, Status = "active" });
            StripeReturns(HttpMethod.Delete, $"/v1/subscriptions/{id}", new Subscription { Id = id, Status = "canceled" });
            StripeReturns(HttpMethod.Post, $"/v1/subscriptions/{id}", new Subscription { Id = id, Status = "active" });
        }
        var a = SubscriptionCreated("evt_sub_a", "sub_a");
        var b = SubscriptionCreated("evt_sub_b", "sub_b");

        await Task.WhenAll(
            Task.Run(() => Service().HandleWebhookAsync(a, Sign(a), CancellationToken.None)),
            Task.Run(() => Service().HandleWebhookAsync(b, Sign(b), CancellationToken.None)));

        var linked = (await ReloadAsync(enterprise.Id)).SaasStripeSubscriptionId;
        var other = linked == "sub_a" ? "sub_b" : "sub_a";
        Assert.Contains(linked, new[] { "sub_a", "sub_b" });
        _stripe.Verify(c => c.RequestAsync<Subscription>(HttpMethod.Delete, $"/v1/subscriptions/{other}", It.IsAny<BaseOptions>(),
            It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        _stripe.Verify(c => c.RequestAsync<Subscription>(HttpMethod.Delete, $"/v1/subscriptions/{linked}", It.IsAny<BaseOptions>(),
            It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private void DuplicateWithPaidInvoice()
    {
        StripeReturns(HttpMethod.Get, "/v1/subscriptions/sub_second", new Subscription { Id = "sub_second", Status = "active", LatestInvoiceId = "in_second" });
        StripeReturns(HttpMethod.Delete, "/v1/subscriptions/sub_second", new Subscription { Id = "sub_second", Status = "canceled" });
        StripeReturns(HttpMethod.Post, "/v1/subscriptions/sub_second", new Subscription { Id = "sub_second", Status = "active" });
        StripeReturns(HttpMethod.Get, "/v1/invoices/in_second", new Invoice
        {
            Id = "in_second", AmountPaid = 9900,
            Payments = new StripeList<InvoicePayment> { Data = [new InvoicePayment { Payment = new InvoicePaymentPayment { PaymentIntentId = "pi_second" } }] }
        });
    }

    [Fact]
    public async Task Webhook_ACancelledDuplicate_HasItsPaidInvoiceRefunded_OncePerSubscription()
    {
        var enterprise = await SeedEnterpriseAsync("active");
        await SeedPlatformAccountAsync();
        DuplicateWithPaidInvoice();
        var (sent, request) = (default(RefundCreateOptions), default(RequestOptions));
        _stripe.Setup(c => c.RequestAsync<Refund>(HttpMethod.Post, "/v1/refunds", It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()))
            .Callback((HttpMethod _, string _, BaseOptions options, RequestOptions req, CancellationToken _) => (sent, request) = ((RefundCreateOptions)options, req))
            .ReturnsAsync(new Refund { Id = "re_second", Status = "succeeded" });
        var created = SubscriptionCreated("evt_sub_second", "sub_second");

        await Service().HandleWebhookAsync(created, Sign(created), CancellationToken.None);

        Assert.Equal(("pi_second", "erp-saas-duplicate-refund:sub_second"), (sent!.PaymentIntent, request!.IdempotencyKey));
        using var check = _db.CreateContext();
        var alert = await check.Notification.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("Assinatura SaaS duplicada cancelada", alert.Title);
        Assert.Contains("re_second", alert.Body);
        Assert.Equal("sub_saas", (await ReloadAsync(enterprise.Id)).SaasStripeSubscriptionId);
        _stripe.Verify(c => c.RequestAsync<Subscription>(HttpMethod.Post, "/v1/subscriptions/sub_second",
            It.Is<BaseOptions>(o => ((SubscriptionUpdateOptions)o).Metadata["erp_duplicate_of"] == "sub_saas"),
            It.Is<RequestOptions>(r => r.IdempotencyKey == "erp-saas-duplicate-tag:sub_second"), It.IsAny<CancellationToken>()), Times.Once);
    }

    private void TaggedCancelledDuplicate()
    {
        DuplicateWithPaidInvoice();
        StripeReturns(HttpMethod.Get, "/v1/subscriptions/sub_second", new Subscription
        {
            Id = "sub_second", Status = "canceled", LatestInvoiceId = "in_second",
            Metadata = new Dictionary<string, string> { ["erp_duplicate_of"] = "sub_saas" }
        });
    }

    [Fact]
    public async Task Webhook_ARedeliveryAfterTheDuplicateWasCancelled_StillRefunds_AndAlertsOnce()
    {
        await SeedEnterpriseAsync("active");
        await SeedPlatformAccountAsync();
        TaggedCancelledDuplicate();
        StripeReturns(HttpMethod.Post, "/v1/refunds", new Refund { Id = "re_second", Status = "succeeded" });
        var first = SubscriptionCreated("evt_dup_redelivered_1", "sub_second");
        var second = SubscriptionCreated("evt_dup_redelivered_2", "sub_second");

        await Service().HandleWebhookAsync(first, Sign(first), CancellationToken.None);
        await Service().HandleWebhookAsync(second, Sign(second), CancellationToken.None);

        _stripe.Verify(c => c.RequestAsync<Refund>(HttpMethod.Post, "/v1/refunds", It.IsAny<BaseOptions>(),
            It.Is<RequestOptions>(r => r.IdempotencyKey == "erp-saas-duplicate-refund:sub_second"), It.IsAny<CancellationToken>()), Times.Exactly(2));
        _stripe.Verify(c => c.RequestAsync<Subscription>(HttpMethod.Delete, It.IsAny<string>(), It.IsAny<BaseOptions>(),
            It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()), Times.Never);
        using var check = _db.CreateContext();
        Assert.Contains("re_second", (await check.Notification.IgnoreQueryFilters().SingleAsync()).Body);
    }

    [Fact]
    public async Task Webhook_ADuplicateStripeSaysIsAlreadyRefunded_IsANotice_NotUrgent()
    {
        await SeedEnterpriseAsync("active");
        await SeedPlatformAccountAsync();
        TaggedCancelledDuplicate();
        _stripe.Setup(c => c.RequestAsync<Refund>(HttpMethod.Post, "/v1/refunds", It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StripeException("Charge already refunded") { StripeError = new StripeError { Code = "charge_already_refunded" } });
        var created = SubscriptionCreated("evt_dup_already_refunded", "sub_second");

        await Service().HandleWebhookAsync(created, Sign(created), CancellationToken.None);

        using var check = _db.CreateContext();
        Assert.Equal("Assinatura SaaS duplicada cancelada", (await check.Notification.IgnoreQueryFilters().SingleAsync()).Title);
    }

    [Fact]
    public async Task Webhook_AFailingAlert_NeverRollsBackTheRefundedDuplicate()
    {
        await SeedEnterpriseAsync("active");
        await SeedPlatformAccountAsync();
        TaggedCancelledDuplicate();
        StripeReturns(HttpMethod.Post, "/v1/refunds", new Refund { Id = "re_second", Status = "succeeded" });
        using (var context = _db.CreateContext())
            await context.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER saas_notification_down BEFORE INSERT ON Notification BEGIN SELECT RAISE(ABORT, 'notifications down'); END;");
        var created = SubscriptionCreated("evt_dup_alert_down", "sub_second");

        await Service().HandleWebhookAsync(created, Sign(created), CancellationToken.None);

        using var check = _db.CreateContext();
        Assert.Equal(1, await check.SaasStripeWebhookEvents.CountAsync(row => row.StripeEventId == "evt_dup_alert_down"));
    }

    [Fact]
    public async Task Webhook_ACancelledDuplicateWhoseRefundFails_RaisesAnUrgentAlert()
    {
        await SeedEnterpriseAsync("active");
        await SeedPlatformAccountAsync();
        DuplicateWithPaidInvoice();
        _stripe.Setup(c => c.RequestAsync<Refund>(HttpMethod.Post, "/v1/refunds", It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StripeException("charge_already_refunded"));
        var created = SubscriptionCreated("evt_sub_second_fail", "sub_second");

        await Service().HandleWebhookAsync(created, Sign(created), CancellationToken.None);

        using var check = _db.CreateContext();
        var alert = await check.Notification.IgnoreQueryFilters().SingleAsync();
        Assert.StartsWith("URGENTE", alert.Title);
        Assert.Contains("in_second", alert.Body);
    }

    [Fact]
    public async Task Subscribe_Cancel_AndSubscribeAgain()
    {
        var enterprise = new Enterprise { Id = Guid.NewGuid(), Name = "Tenant", Email = "t@example.com", IsActive = true, SaasStripeCustomerId = "cus_saas" };
        await _db.SeedAsync(enterprise);
        StripeReturns(HttpMethod.Post, "/v1/checkout/sessions", new Session { Id = "cs_first", ClientSecret = "cs_first_secret" });
        await Service().CreateCheckoutAsync(enterprise.Id, "month", CancellationToken.None);
        var completed = """
            {"id":"evt_cs_first_done","object":"event","api_version":"2020-08-27","created":1800000000,"type":"checkout.session.completed","request":null,
             "data":{"object":{"id":"cs_first","object":"checkout.session","mode":"subscription","customer":"cus_saas","subscription":"sub_saas",
             "client_reference_id":"ENTERPRISE"}}}
            """.Replace("ENTERPRISE", enterprise.Id.ToString());
        await Service().HandleWebhookAsync(completed, Sign(completed), CancellationToken.None);
        Assert.Null((await ReloadAsync(enterprise.Id)).SaasStripeCheckoutSessionId);
        var deleted = SubscriptionEvent("evt_sub_first_deleted", "customer.subscription.deleted", 1_800_000_100, "canceled");
        await Service().HandleWebhookAsync(deleted, Sign(deleted), CancellationToken.None);
        StripeReturns(HttpMethod.Post, "/v1/checkout/sessions", new Session { Id = "cs_again", ClientSecret = "cs_again_secret" });

        var again = await Service().CreateCheckoutAsync(enterprise.Id, "month", CancellationToken.None);

        Assert.Equal("cs_again_secret", again.ClientSecret);
        Assert.Equal(("canceled", "cs_again"), ((await ReloadAsync(enterprise.Id)).SaasSubscriptionStatus, (await ReloadAsync(enterprise.Id)).SaasStripeCheckoutSessionId));
    }

    [Fact]
    public async Task Checkout_AfterACompletedSessionWhoseSubscriptionIsLinked_OpensANewOne()
    {
        var enterprise = await SeedEnterpriseAsync("canceled");
        using (var context = _db.CreateContext())
            await context.Enterprise.IgnoreQueryFilters().Where(row => row.Id == enterprise.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.SaasStripeCheckoutSessionId, "cs_done"));
        StripeReturns(HttpMethod.Get, "/v1/checkout/sessions/cs_done", new Session { Id = "cs_done", Status = "complete", SubscriptionId = "sub_saas" });
        StripeReturns(HttpMethod.Post, "/v1/checkout/sessions", new Session { Id = "cs_new", ClientSecret = "cs_new_secret" });

        Assert.Equal("cs_new_secret", (await Service().CreateCheckoutAsync(enterprise.Id, "month", CancellationToken.None)).ClientSecret);
    }

    [Fact]
    public async Task Checkout_AfterADuplicateWasCancelled_AndTheRealSubscriptionEnded_OpensANewOne()
    {
        var enterprise = await SeedEnterpriseAsync("active");
        using (var context = _db.CreateContext())
            await context.Enterprise.IgnoreQueryFilters().Where(row => row.Id == enterprise.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.SaasStripeCheckoutSessionId, "cs_second"));
        await SeedPlatformAccountAsync();
        DuplicateWithPaidInvoice();
        StripeReturns(HttpMethod.Post, "/v1/refunds", new Refund { Id = "re_second", Status = "succeeded" });
        var completed = CompletedCheckout("evt_cs_dup", enterprise.Id, "sub_second");
        await Service().HandleWebhookAsync(completed, Sign(completed), CancellationToken.None);
        Assert.Null((await ReloadAsync(enterprise.Id)).SaasStripeCheckoutSessionId);
        var deleted = SubscriptionEvent("evt_real_deleted", "customer.subscription.deleted", 1_800_000_600, "canceled");
        await Service().HandleWebhookAsync(deleted, Sign(deleted), CancellationToken.None);
        StripeReturns(HttpMethod.Post, "/v1/checkout/sessions", new Session { Id = "cs_new", ClientSecret = "cs_new_secret" });

        Assert.Equal("cs_new_secret", (await Service().CreateCheckoutAsync(enterprise.Id, "month", CancellationToken.None)).ClientSecret);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("incomplete_expired")]
    public async Task Checkout_AfterACompletedSessionWhoseSubscriptionEndedAtStripe_OpensANewOne(string ended)
    {
        var enterprise = await SeedEnterpriseAsync("canceled");
        using (var context = _db.CreateContext())
            await context.Enterprise.IgnoreQueryFilters().Where(row => row.Id == enterprise.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.SaasStripeCheckoutSessionId, "cs_dup"));
        StripeReturns(HttpMethod.Get, "/v1/checkout/sessions/cs_dup", new Session { Id = "cs_dup", Status = "complete", SubscriptionId = "sub_dup" });
        StripeReturns(HttpMethod.Get, "/v1/subscriptions/sub_dup", new Subscription { Id = "sub_dup", Status = ended });
        StripeReturns(HttpMethod.Post, "/v1/checkout/sessions", new Session { Id = "cs_new", ClientSecret = "cs_new_secret" });

        Assert.Equal("cs_new_secret", (await Service().CreateCheckoutAsync(enterprise.Id, "month", CancellationToken.None)).ClientSecret);
    }

    [Fact]
    public async Task Checkout_RefusesWhileTheCompletedSessionsOtherSubscriptionIsStillLive()
    {
        var enterprise = await SeedEnterpriseAsync("canceled");
        using (var context = _db.CreateContext())
            await context.Enterprise.IgnoreQueryFilters().Where(row => row.Id == enterprise.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.SaasStripeCheckoutSessionId, "cs_dup"));
        StripeReturns(HttpMethod.Get, "/v1/checkout/sessions/cs_dup", new Session { Id = "cs_dup", Status = "complete", SubscriptionId = "sub_dup" });
        StripeReturns(HttpMethod.Get, "/v1/subscriptions/sub_dup", new Subscription { Id = "sub_dup", Status = "active" });

        await Assert.ThrowsAsync<SaasBillingConflictException>(() => Service().CreateCheckoutAsync(enterprise.Id, "month", CancellationToken.None));
    }

    [Fact]
    public async Task Webhook_RefusesABadSignature()
    {
        var payload = SubscriptionEvent("evt_forged", "customer.subscription.updated", 1_800_000_000, "active");

        await Assert.ThrowsAsync<StripeWebhookSignatureException>(() =>
            Service().HandleWebhookAsync(payload, "t=1,v1=deadbeef", CancellationToken.None));
    }
}

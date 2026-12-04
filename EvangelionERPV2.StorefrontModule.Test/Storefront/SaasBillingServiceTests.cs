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
    private readonly StorefrontTestContext _db = new();
    private readonly string _secretName = $"saas-webhook-{Guid.NewGuid():N}";

    public void Dispose() => _db.Dispose();

    private readonly Mock<IStripeClient> _stripe = new(MockBehavior.Strict);

    private SaasBillingService Service(string? publishableKey = "pk_test_saas")
    {
        var secrets = new Mock<IAmazonSecretsManager>();
        secrets.Setup(client => client.GetSecretValueAsync(It.Is<GetSecretValueRequest>(request => request.SecretId == _secretName),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetSecretValueResponse { SecretString = WebhookSecret });
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Stripe:SaasBilling:WebhookSecretName"] = _secretName,
            ["Stripe:SaasBilling:Enabled"] = "true",
            ["Stripe:SaasBilling:ReturnUrl"] = "https://erp.example/billing",
            ["Stripe:SaasBilling:PublishableKey"] = publishableKey,
            ["Storefront:SavedCards:StripeTest:PublishableKey"] = "pk_test_storefront"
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
        await Service().HandleWebhookAsync(payload, Sign(payload), CancellationToken.None);
        using (var context = _db.CreateContext())
            await context.Enterprise.IgnoreQueryFilters().Where(row => row.Id == enterprise.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.SaasSubscriptionStatus, "changed-meanwhile"));

        await Service().HandleWebhookAsync(payload, Sign(payload), CancellationToken.None);

        Assert.Equal("changed-meanwhile", (await ReloadAsync(enterprise.Id)).SaasSubscriptionStatus);
        using var check = _db.CreateContext();
        Assert.Equal(1, await check.SaasStripeWebhookEvents.CountAsync(row => row.StripeEventId == "evt_saas_dup"));
    }

    [Fact]
    public async Task Webhook_OlderEventArrivingLateDoesNotOverwriteNewerState()
    {
        var enterprise = await SeedEnterpriseAsync();
        var newer = SubscriptionEvent("evt_saas_newer", "customer.subscription.updated", 1_800_000_200, "past_due");
        var older = SubscriptionEvent("evt_saas_older", "customer.subscription.updated", 1_800_000_100, "active");

        await Service().HandleWebhookAsync(newer, Sign(newer), CancellationToken.None);
        await Service().HandleWebhookAsync(older, Sign(older), CancellationToken.None);

        Assert.Equal("past_due", (await ReloadAsync(enterprise.Id)).SaasSubscriptionStatus);
    }

    [Fact]
    public async Task Webhook_SubscriptionDeletedMarksEnterpriseCanceled()
    {
        var enterprise = await SeedEnterpriseAsync("active");
        var payload = SubscriptionEvent("evt_saas_deleted", "customer.subscription.deleted", 1_800_000_000, "active");

        await Service().HandleWebhookAsync(payload, Sign(payload), CancellationToken.None);

        Assert.Equal("canceled", (await ReloadAsync(enterprise.Id)).SaasSubscriptionStatus);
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
}

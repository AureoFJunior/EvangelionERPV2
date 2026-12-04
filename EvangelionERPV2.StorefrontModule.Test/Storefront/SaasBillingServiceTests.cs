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

namespace EvangelionERPV2.StorefrontModule.Test;

public sealed class SaasBillingServiceTests : IDisposable
{
    private const string WebhookSecret = "whsec_saas-test-secret";
    private readonly StorefrontTestContext _db = new();
    private readonly string _secretName = $"saas-webhook-{Guid.NewGuid():N}";

    public void Dispose() => _db.Dispose();

    private SaasBillingService Service()
    {
        var secrets = new Mock<IAmazonSecretsManager>();
        secrets.Setup(client => client.GetSecretValueAsync(It.Is<GetSecretValueRequest>(request => request.SecretId == _secretName),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetSecretValueResponse { SecretString = WebhookSecret });
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Stripe:SaasBilling:WebhookSecretName"] = _secretName
        }).Build();
        return new SaasBillingService(_db.CreateContext(), new AWSKMSKeyProvider(secrets.Object, configuration), configuration);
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

    private async Task<Enterprise> SeedEnterpriseAsync()
    {
        var enterprise = new Enterprise { Id = Guid.NewGuid(), Name = "Tenant", Email = "t@example.com", IsActive = true, SaasStripeCustomerId = "cus_saas" };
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
}

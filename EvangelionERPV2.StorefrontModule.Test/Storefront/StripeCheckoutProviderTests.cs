using System.Security.Cryptography;
using System.Text;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using EvangelionERPV2.Shared.Utils;
using EvangelionERPV2.StorefrontModule.Application.Services;
using Microsoft.Extensions.Configuration;
using Moq;
using Stripe;

namespace EvangelionERPV2.StorefrontModule.Test;

public sealed class StripeCheckoutProviderTests
{
    [Fact]
    public async Task VerifyWebhook_AcceptsValidSignatureWhenEventApiVersionDiffersFromSdk()
    {
        const string webhookSecret = "whsec_test-signing-secret";
        var checkoutId = Guid.NewGuid();
        var payload = """
            {"id":"evt_test","object":"event","api_version":"2020-08-27","type":"checkout.session.completed","request":null,"data":{"object":{"id":"cs_test_123","object":"checkout.session","payment_intent":"pi_test_123","payment_status":"paid","amount_total":3990,"currency":"brl","status":"complete","metadata":{"checkout_id":"__CHECKOUT_ID__"}}}}
            """.Replace("__CHECKOUT_ID__", checkoutId.ToString(), StringComparison.Ordinal);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signedPayload = Encoding.UTF8.GetBytes($"{timestamp}.{payload}");
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(webhookSecret), signedPayload));

        var secrets = new Mock<IAmazonSecretsManager>(MockBehavior.Strict);
        secrets.Setup(client => client.GetSecretValueAsync(It.Is<GetSecretValueRequest>(request => request.SecretId == "checkout-webhook"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetSecretValueResponse { SecretString = webhookSecret });
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storefront:Checkout:StripeTest:WebhookSecretName"] = "checkout-webhook"
        }).Build();
        var provider = new StripeCheckoutProvider(new AWSKMSKeyProvider(secrets.Object, configuration), configuration);

        var result = await provider.VerifyWebhookAsync(payload, $"t={timestamp},v1={signature}", CancellationToken.None);

        Assert.Equal(("evt_test", "checkout.session.completed", "cs_test_123", "pi_test_123", "paid", checkoutId.ToString()),
            (result.EventId, result.Type, result.SessionId, result.PaymentIntentId, result.PaymentStatus, result.CheckoutId));
        Assert.Equal(3990, result.AmountTotal);
        Assert.Equal("brl", result.Currency);
        secrets.VerifyAll();
    }

    [Fact]
    public async Task VerifyWebhook_ReadsARefundUpdate()
    {
        const string webhookSecret = "whsec_test-signing-secret";
        var checkoutId = Guid.NewGuid();
        var payload = """
            {"id":"evt_refund","object":"event","api_version":"2020-08-27","type":"charge.refund.updated","request":null,"data":{"object":{"id":"re_123","object":"refund","amount":1360,"currency":"brl","payment_intent":"pi_test_123","status":"failed","metadata":{"checkout_id":"__CHECKOUT_ID__"}}}}
            """.Replace("__CHECKOUT_ID__", checkoutId.ToString(), StringComparison.Ordinal);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(webhookSecret), Encoding.UTF8.GetBytes($"{timestamp}.{payload}")));
        var secrets = new Mock<IAmazonSecretsManager>();
        secrets.Setup(client => client.GetSecretValueAsync(It.IsAny<GetSecretValueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetSecretValueResponse { SecretString = webhookSecret });
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storefront:Checkout:StripeTest:WebhookSecretName"] = "checkout-webhook-refund"
        }).Build();

        var result = await new StripeCheckoutProvider(new AWSKMSKeyProvider(secrets.Object, configuration), configuration)
            .VerifyWebhookAsync(payload, $"t={timestamp},v1={signature}", CancellationToken.None);

        Assert.Null(result.SessionId);
        Assert.Equal(new StripeRefundSnapshot("re_123", "failed", checkoutId.ToString()), result.Refund);
    }

    private static StripeCheckoutProvider ProviderWith(IStripeClient client)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storefront:Checkout:StripeTest:Currency"] = "brl"
        }).Build();
        return new StripeCheckoutProvider(new AWSKMSKeyProvider(Mock.Of<IAmazonSecretsManager>(), configuration), configuration, client);
    }

    private static void Returns<T>(Mock<IStripeClient> client, HttpMethod method, string path, T result) where T : IStripeEntity =>
        client.Setup(c => c.RequestAsync<T>(method, path, It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

    private static Dictionary<string, string> StoreMetadata(Guid checkoutId, Guid enterpriseId) =>
        new() { ["checkout_id"] = checkoutId.ToString(), ["enterprise_id"] = enterpriseId.ToString() };

    [Fact]
    public async Task CreateTransfer_AdoptsATransferStripeAlreadyHas_InsteadOfCreatingASecondOne()
    {
        var (checkoutId, enterpriseId) = (Guid.NewGuid(), Guid.NewGuid());
        var client = new Mock<IStripeClient>(MockBehavior.Strict);
        TransferListOptions? listed = null;
        client.Setup(c => c.RequestAsync<StripeList<Transfer>>(HttpMethod.Get, "/v1/transfers", It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback((HttpMethod _, string _, BaseOptions options, RequestOptions _, CancellationToken _) => listed = (TransferListOptions)options)
            .ReturnsAsync(new StripeList<Transfer> { Data =
            [
                new Transfer { Id = "tr_other_store", Metadata = StoreMetadata(checkoutId, Guid.NewGuid()) },
                new Transfer { Id = "tr_existing", Metadata = StoreMetadata(checkoutId, enterpriseId) }
            ] });

        var id = await ProviderWith(client.Object).CreateTransferAsync(checkoutId, enterpriseId, "acct_store", "pi_1", 9479, CancellationToken.None);

        Assert.Equal("tr_existing", id);
        Assert.Equal(($"limen-{checkoutId:N}", "acct_store"), (listed!.TransferGroup, listed.Destination));
        client.Verify(c => c.RequestAsync<Transfer>(HttpMethod.Post, It.IsAny<string>(), It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateTransfer_CreatesWithGroupAndMetadata_WhenStripeHasNone()
    {
        var (checkoutId, enterpriseId) = (Guid.NewGuid(), Guid.NewGuid());
        var client = new Mock<IStripeClient>(MockBehavior.Strict);
        Returns(client, HttpMethod.Get, "/v1/transfers", new StripeList<Transfer> { Data = [] });
        Returns(client, HttpMethod.Get, "/v1/payment_intents/pi_1", new PaymentIntent { Id = "pi_1", LatestChargeId = "ch_1" });
        TransferCreateOptions? created = null;
        client.Setup(c => c.RequestAsync<Transfer>(HttpMethod.Post, "/v1/transfers", It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback((HttpMethod _, string _, BaseOptions options, RequestOptions _, CancellationToken _) => created = (TransferCreateOptions)options)
            .ReturnsAsync(new Transfer { Id = "tr_new" });

        var id = await ProviderWith(client.Object).CreateTransferAsync(checkoutId, enterpriseId, "acct_store", "pi_1", 9479, CancellationToken.None);

        Assert.Equal("tr_new", id);
        Assert.Equal($"limen-{checkoutId:N}", created!.TransferGroup);
        Assert.Equal(StoreMetadata(checkoutId, enterpriseId), created.Metadata);
    }

    [Fact]
    public async Task CreateRefund_AdoptsALiveRefundStripeAlreadyHas_ButNotAFailedOne()
    {
        var (checkoutId, enterpriseId) = (Guid.NewGuid(), Guid.NewGuid());
        var client = new Mock<IStripeClient>(MockBehavior.Strict);
        Returns(client, HttpMethod.Get, "/v1/refunds", new StripeList<Refund> { Data =
        [
            new Refund { Id = "re_failed", Status = "failed", Metadata = StoreMetadata(checkoutId, enterpriseId) },
            new Refund { Id = "re_existing", Status = "pending", Metadata = StoreMetadata(checkoutId, enterpriseId) }
        ] });

        var refund = await ProviderWith(client.Object).CreateRefundAsync(checkoutId, enterpriseId, "pi_1", 13600, CancellationToken.None);

        Assert.Equal(new StripeRefundSnapshot("re_existing", "pending", checkoutId.ToString()), refund);
        client.Verify(c => c.RequestAsync<Refund>(HttpMethod.Post, It.IsAny<string>(), It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateRefund_CreatesWithEnterpriseMetadata_WhenOnlyAFailedRefundExists()
    {
        var (checkoutId, enterpriseId) = (Guid.NewGuid(), Guid.NewGuid());
        var client = new Mock<IStripeClient>(MockBehavior.Strict);
        Returns(client, HttpMethod.Get, "/v1/refunds", new StripeList<Refund> { Data =
            [new Refund { Id = "re_failed", Status = "failed", Metadata = StoreMetadata(checkoutId, enterpriseId) }] });
        RefundCreateOptions? created = null;
        client.Setup(c => c.RequestAsync<Refund>(HttpMethod.Post, "/v1/refunds", It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback((HttpMethod _, string _, BaseOptions options, RequestOptions _, CancellationToken _) => created = (RefundCreateOptions)options)
            .ReturnsAsync(new Refund { Id = "re_new", Status = "succeeded" });

        var refund = await ProviderWith(client.Object).CreateRefundAsync(checkoutId, enterpriseId, "pi_1", 13600, CancellationToken.None);

        Assert.Equal("re_new", refund.Id);
        Assert.Equal("pi_1", created!.PaymentIntent);
        Assert.Equal(StoreMetadata(checkoutId, enterpriseId), created.Metadata);
    }
}

using System.Security.Cryptography;
using System.Text;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using EvangelionERPV2.Shared.Utils;
using EvangelionERPV2.StorefrontModule.Application.Services;
using Microsoft.Extensions.Configuration;
using Moq;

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
}

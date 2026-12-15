using System.Security.Cryptography;
using System.Text;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using EvangelionERPV2.Shared.Entities;
using EvangelionERPV2.Shared.Utils;
using EvangelionERPV2.StorefrontModule.Application.DTOs;
using EvangelionERPV2.StorefrontModule.Application.Services;
using Microsoft.Extensions.Configuration;
using Moq;
using Stripe;
using Stripe.Checkout;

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

    private static StripeCheckoutProvider ProviderWith(IStripeClient client, bool enabled = true, string apiKey = "sk_test_checkout")
    {
        var secretName = $"checkout-key-{Guid.NewGuid():N}";
        var secrets = new Mock<IAmazonSecretsManager>();
        secrets.Setup(c => c.GetSecretValueAsync(It.Is<GetSecretValueRequest>(r => r.SecretId == secretName), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetSecretValueResponse { SecretString = apiKey });
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storefront:Checkout:StripeTest:Currency"] = "brl",
            ["Storefront:Checkout:StripeTest:Enabled"] = enabled.ToString(),
            ["Storefront:Checkout:StripeTest:SecretKeyName"] = secretName
        }).Build();
        return new StripeCheckoutProvider(new AWSKMSKeyProvider(secrets.Object, configuration), configuration, client);
    }

    [Fact]
    public void ServerSideStripeClients_RetryANetworkFailureOnce()
    {
        var client = Assert.IsType<StripeClient>(StripeClients.Create("sk_test_checkout"));

        Assert.Equal(1, Assert.IsType<SystemNetHttpClient>(client.HttpClient).MaxNetworkRetries);
    }

    [Fact]
    public async Task AnInjectedClient_IsStillRefusedWithALiveKey()
    {
        var client = new Mock<IStripeClient>(MockBehavior.Strict);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ProviderWith(client.Object, apiKey: "sk_live_checkout").GetChargeFeeAsync("pi_1", CancellationToken.None));
        client.VerifyNoOtherCalls();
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
        var pages = new Queue<StripeList<Transfer>>([
            new StripeList<Transfer> { HasMore = true, Data =
                [new Transfer { Id = "tr_other_store", Amount = 9479, Metadata = StoreMetadata(checkoutId, Guid.NewGuid()) }] },
            new StripeList<Transfer> { Data =
                [new Transfer { Id = "tr_existing", Amount = 9479, Metadata = StoreMetadata(checkoutId, enterpriseId) }] }]);
        client.Setup(c => c.RequestAsync<StripeList<Transfer>>(HttpMethod.Get, "/v1/transfers", It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback((HttpMethod _, string _, BaseOptions options, RequestOptions _, CancellationToken _) => listed ??= (TransferListOptions)options)
            .ReturnsAsync(() => pages.Dequeue());

        var id = await ProviderWith(client.Object).CreateTransferAsync(checkoutId, enterpriseId, "acct_store", "pi_1", 9479, CancellationToken.None);

        Assert.Equal(("tr_existing", 0), (id, pages.Count));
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
            new Refund { Id = "re_existing", Status = "pending", Amount = 13600, Metadata = StoreMetadata(checkoutId, enterpriseId) }
        ] });

        var refund = await ProviderWith(client.Object).CreateRefundAsync(checkoutId, enterpriseId, "pi_1", 13600, CancellationToken.None);

        Assert.Equal(new StripeRefundSnapshot("re_existing", "pending", checkoutId.ToString()), refund);
        client.Verify(c => c.RequestAsync<Refund>(HttpMethod.Post, It.IsAny<string>(), It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    public static TheoryData<long, bool, long> MismatchedTransfers => new() { { 9000, false, 0 }, { 9479, true, 9479 }, { 9479, false, 100 } };

    [Theory]
    [MemberData(nameof(MismatchedTransfers))]
    public async Task CreateTransfer_RefusesToAdoptATransferOfAnotherAmount_OrOneReversed(long amount, bool reversed, long amountReversed)
    {
        var (checkoutId, enterpriseId) = (Guid.NewGuid(), Guid.NewGuid());
        var client = new Mock<IStripeClient>(MockBehavior.Strict);
        Returns(client, HttpMethod.Get, "/v1/transfers", new StripeList<Transfer> { Data =
            [new Transfer { Id = "tr_existing", Amount = amount, Reversed = reversed, AmountReversed = amountReversed, Metadata = StoreMetadata(checkoutId, enterpriseId) }] });

        await Assert.ThrowsAsync<StripeAdoptionMismatchException>(() =>
            ProviderWith(client.Object).CreateTransferAsync(checkoutId, enterpriseId, "acct_store", "pi_1", 9479, CancellationToken.None));
    }

    [Fact]
    public async Task CreateRefund_RefusesToAdoptARefundOfAnotherAmount()
    {
        var (checkoutId, enterpriseId) = (Guid.NewGuid(), Guid.NewGuid());
        var client = new Mock<IStripeClient>(MockBehavior.Strict);
        Returns(client, HttpMethod.Get, "/v1/refunds", new StripeList<Refund> { Data =
            [new Refund { Id = "re_existing", Status = "succeeded", Amount = 500, Metadata = StoreMetadata(checkoutId, enterpriseId) }] });

        await Assert.ThrowsAsync<StripeAdoptionMismatchException>(() =>
            ProviderWith(client.Object).CreateRefundAsync(checkoutId, enterpriseId, "pi_1", 13600, CancellationToken.None));
    }

    [Fact]
    public async Task FindRefund_ReturnsNull_WhenStripeHasNoLiveRefundForTheStore()
    {
        var (checkoutId, enterpriseId) = (Guid.NewGuid(), Guid.NewGuid());
        var client = new Mock<IStripeClient>(MockBehavior.Strict);
        Returns(client, HttpMethod.Get, "/v1/refunds", new StripeList<Refund> { Data =
        [
            new Refund { Id = "re_canceled", Status = "canceled", Metadata = StoreMetadata(checkoutId, enterpriseId) },
            new Refund { Id = "re_other_store", Status = "succeeded", Metadata = StoreMetadata(checkoutId, Guid.NewGuid()) }
        ] });

        Assert.Null(await ProviderWith(client.Object).FindRefundAsync(checkoutId, enterpriseId, "pi_1", CancellationToken.None));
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

    private static Func<BaseOptions?> Captures<T>(Mock<IStripeClient> client, HttpMethod method, string path, T result, Action<RequestOptions>? request = null)
        where T : IStripeEntity
    {
        BaseOptions? sent = null;
        client.Setup(c => c.RequestAsync<T>(method, path, It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()))
            .Callback((HttpMethod _, string _, BaseOptions options, RequestOptions requestOptions, CancellationToken _) =>
            {
                sent = options;
                request?.Invoke(requestOptions);
            })
            .ReturnsAsync(result);
        return () => sent;
    }

    private static readonly StorefrontQuoteDTO NoQuote = new([], 0, 0, 0, []);

    [Fact]
    public async Task CreateSession_ChargesTheTotalWithInterestOnACard_OfferingOnlyRedisplayableSavedCards()
    {
        var checkout = new StorefrontCheckout
        {
            Id = Guid.NewGuid(), Email = "ana@example.com", PaymentMethod = (int)StorefrontPaymentMethod.Card, TotalValue = 235m, TotalWithInterest = 243.17m
        };
        var client = new Mock<IStripeClient>(MockBehavior.Strict);
        string? idempotencyKey = null;
        var sent = Captures(client, HttpMethod.Post, "/v1/checkout/sessions", new Session
        {
            Id = "cs_1", Url = "https://checkout.stripe.com/cs_1", ClientSecret = "cs_1_secret", PaymentIntentId = "pi_1"
        }, request => idempotencyKey = request.IdempotencyKey);

        var session = await ProviderWith(client.Object).CreateSessionAsync(checkout, NoQuote, "https://limen.example/", "cus_saved", CancellationToken.None);

        Assert.Equal(new StripeCheckoutSessionSnapshot("cs_1", "https://checkout.stripe.com/cs_1", "cs_1_secret", "pi_1", "unpaid"), session);
        var options = Assert.IsType<SessionCreateOptions>(sent());
        Assert.Equal(("payment", "embedded", "card", 24317L, "brl"), (options.Mode, options.UiMode, Assert.Single(options.PaymentMethodTypes),
            options.LineItems[0].PriceData.UnitAmount!.Value, options.LineItems[0].PriceData.Currency));
        Assert.Equal(("cus_saved", null, "always", "disabled"), (options.Customer, options.CustomerEmail,
            Assert.Single(options.SavedPaymentMethodOptions.AllowRedisplayFilters), options.SavedPaymentMethodOptions.PaymentMethodSave));
        Assert.Equal($"https://limen.example/checkout/{checkout.Id}?payment=complete&session_id={{CHECKOUT_SESSION_ID}}", options.ReturnUrl);
        Assert.Equal(($"limen-{checkout.Id:N}", checkout.Id.ToString()), (options.PaymentIntentData.TransferGroup, options.Metadata["checkout_id"]));
        Assert.Equal($"limen-checkout-session:{checkout.Id:N}", idempotencyKey);
    }

    [Fact]
    public async Task CreateSession_ReplacingAnExpiredSession_UsesAKeyTiedToThatSession_AndGetSessionReadsItsStatus()
    {
        var checkout = new StorefrontCheckout
        {
            Id = Guid.NewGuid(), Email = "ana@example.com", PaymentMethod = (int)StorefrontPaymentMethod.Pix, TotalValue = 99m,
            StripeCheckoutSessionId = "cs_expired"
        };
        var client = new Mock<IStripeClient>(MockBehavior.Strict);
        string? idempotencyKey = null;
        Captures(client, HttpMethod.Post, "/v1/checkout/sessions", new Session { Id = "cs_new", Status = "open" },
            request => idempotencyKey = request.IdempotencyKey);
        Returns(client, HttpMethod.Get, "/v1/checkout/sessions/cs_expired", new Session { Id = "cs_expired", Status = "expired" });

        var created = await ProviderWith(client.Object).CreateSessionAsync(checkout, NoQuote, "https://limen.example", null, CancellationToken.None);
        var read = await ProviderWith(client.Object, enabled: false).GetSessionAsync("cs_expired", CancellationToken.None);

        Assert.Equal(("cs_new", "open"), (created.Id, created.Status));
        Assert.Equal($"limen-checkout-session:{checkout.Id:N}:cs_expired", idempotencyKey);
        Assert.Equal(("cs_expired", "expired"), (read.Id, read.Status));
    }

    [Fact]
    public async Task CreateSession_ForAGuestPix_UsesTheirEmailAndNoSavedCards()
    {
        var checkout = new StorefrontCheckout { Id = Guid.NewGuid(), Email = "guest@example.com", PaymentMethod = (int)StorefrontPaymentMethod.Pix, TotalValue = 99m };
        var client = new Mock<IStripeClient>(MockBehavior.Strict);
        var sent = Captures(client, HttpMethod.Post, "/v1/checkout/sessions", new Session { Id = "cs_2", PaymentStatus = "unpaid" });

        await ProviderWith(client.Object).CreateSessionAsync(checkout, NoQuote, "https://limen.example", null, CancellationToken.None);

        var options = Assert.IsType<SessionCreateOptions>(sent());
        Assert.Equal(("pix", 9900L, null, "guest@example.com"), (Assert.Single(options.PaymentMethodTypes),
            options.LineItems[0].PriceData.UnitAmount!.Value, options.Customer, options.CustomerEmail));
        Assert.Null(options.SavedPaymentMethodOptions);
    }

    [Fact]
    public async Task NewSessionsAndConnectChecks_RefuseWhileCheckoutIsDisabled()
    {
        var client = new Mock<IStripeClient>(MockBehavior.Strict);
        var provider = ProviderWith(client.Object, enabled: false);

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.CreateSessionAsync(
            new StorefrontCheckout { Id = Guid.NewGuid() }, NoQuote, "https://limen.example", null, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.ValidateConnectedAccountsAsync(["acct_1"], CancellationToken.None));
        client.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ValidateConnectedAccounts_ChecksEachAccountOnce_AndRefusesOneWithoutActiveTransfers()
    {
        var client = new Mock<IStripeClient>(MockBehavior.Strict);
        Returns(client, HttpMethod.Get, "/v1/accounts/acct_ok", new Account { Id = "acct_ok", Capabilities = new AccountCapabilities { Transfers = "active" } });
        Returns(client, HttpMethod.Get, "/v1/accounts/acct_pending", new Account { Id = "acct_pending", Capabilities = new AccountCapabilities { Transfers = "pending" } });
        var provider = ProviderWith(client.Object);

        await provider.ValidateConnectedAccountsAsync(["acct_ok", "acct_ok"], CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.ValidateConnectedAccountsAsync(["acct_ok", "acct_pending"], CancellationToken.None));

        client.Verify(c => c.RequestAsync<Account>(HttpMethod.Get, "/v1/accounts/acct_ok", It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ChargeFee_IsReadFromTheChargesBalanceTransaction()
    {
        var client = new Mock<IStripeClient>(MockBehavior.Strict);
        var sent = Captures(client, HttpMethod.Get, "/v1/payment_intents/pi_1", new PaymentIntent
        {
            Id = "pi_1", LatestCharge = new Charge { Id = "ch_1", BalanceTransaction = new BalanceTransaction { Fee = 1234, Currency = "brl" } }
        });

        Assert.Equal(1234, await ProviderWith(client.Object).GetChargeFeeAsync("pi_1", CancellationToken.None));
        Assert.Contains("latest_charge.balance_transaction", Assert.IsType<PaymentIntentGetOptions>(sent()).Expand);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("usd")]
    public async Task ChargeFee_RefusesAMissingBalanceTransaction_OrAnotherCurrency(string? currency)
    {
        var client = new Mock<IStripeClient>(MockBehavior.Strict);
        Returns(client, HttpMethod.Get, "/v1/payment_intents/pi_1", new PaymentIntent
        {
            Id = "pi_1", LatestCharge = new Charge { Id = "ch_1", BalanceTransaction = currency is null ? null : new BalanceTransaction { Fee = 1, Currency = currency } }
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => ProviderWith(client.Object).GetChargeFeeAsync("pi_1", CancellationToken.None));
    }

    [Fact]
    public async Task CreateTransfer_RefusesANonPositiveAmount_AndAPaymentWithoutACharge()
    {
        var client = new Mock<IStripeClient>(MockBehavior.Strict);
        Returns(client, HttpMethod.Get, "/v1/transfers", new StripeList<Transfer> { Data = [] });
        Returns(client, HttpMethod.Get, "/v1/payment_intents/pi_1", new PaymentIntent { Id = "pi_1" });
        var provider = ProviderWith(client.Object);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            provider.CreateTransferAsync(Guid.NewGuid(), Guid.NewGuid(), "acct_1", "pi_1", 0, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.CreateTransferAsync(Guid.NewGuid(), Guid.NewGuid(), "acct_1", "pi_1", 100, CancellationToken.None));
    }

    [Fact]
    public async Task CreateRefund_RefusesARefundStripeDidNotAccept()
    {
        var client = new Mock<IStripeClient>(MockBehavior.Strict);
        Returns(client, HttpMethod.Get, "/v1/refunds", new StripeList<Refund> { Data = [] });
        Returns(client, HttpMethod.Post, "/v1/refunds", new Refund { Id = "re_failed", Status = "failed" });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ProviderWith(client.Object).CreateRefundAsync(Guid.NewGuid(), Guid.NewGuid(), "pi_1", 100, CancellationToken.None));
    }

    private static StripeCheckoutProvider WebhookProvider(string? secretName, string secret)
    {
        var secrets = new Mock<IAmazonSecretsManager>();
        secrets.Setup(c => c.GetSecretValueAsync(It.IsAny<GetSecretValueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetSecretValueResponse { SecretString = secret });
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storefront:Checkout:StripeTest:WebhookSecretName"] = secretName
        }).Build();
        return new StripeCheckoutProvider(new AWSKMSKeyProvider(secrets.Object, configuration), configuration);
    }

    private static string Signed(string payload, string secret, out string signature)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        signature = $"t={timestamp},v1=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestamp}.{payload}")));
        return payload;
    }

    [Fact]
    public async Task VerifyWebhook_RefusesAMissingOrNonTestSecret_AndABadSignature()
    {
        const string payload = """{"id":"evt_1","object":"event","type":"checkout.session.completed","data":{"object":{"id":"cs_1","object":"checkout.session"}}}""";

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WebhookProvider(null, "whsec_x").VerifyWebhookAsync(payload, "t=1,v1=0", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WebhookProvider($"live-{Guid.NewGuid():N}", "not-a-webhook-secret").VerifyWebhookAsync(payload, "t=1,v1=0", CancellationToken.None));
        await Assert.ThrowsAsync<StripeWebhookSignatureException>(() =>
            WebhookProvider($"bad-sig-{Guid.NewGuid():N}", "whsec_real").VerifyWebhookAsync(payload, "t=1,v1=0", CancellationToken.None));
    }

    [Fact]
    public async Task VerifyWebhook_HandsBackAnEventThatIsNeitherSessionNorRefund_WithoutASession()
    {
        const string secret = "whsec_other_events";
        var payload = Signed("""
            {"id":"evt_pi","object":"event","api_version":"2020-08-27","type":"payment_intent.created","request":null,"data":{"object":{"id":"pi_1","object":"payment_intent"}}}
            """, secret, out var signature);

        var result = await WebhookProvider($"other-{Guid.NewGuid():N}", secret).VerifyWebhookAsync(payload, signature, CancellationToken.None);

        Assert.Equal(("evt_pi", "payment_intent.created", null, null, null), (result.EventId, result.Type, result.SessionId, result.Mode, result.Refund));
    }
}

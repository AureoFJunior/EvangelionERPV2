using System.Net;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using EvangelionERPV2.Shared.Utils;
using EvangelionERPV2.StorefrontModule.Application.Services;
using Microsoft.Extensions.Configuration;
using Moq;
using Stripe;

namespace EvangelionERPV2.StorefrontModule.Test;

public sealed class StripeSavedCardProviderTests
{
    private readonly Mock<IStripeClient> _stripe = new(MockBehavior.Strict);

    private StripeSavedCardProvider Provider(bool enabled = true, string apiKey = "sk_test_saved", string publishableKey = "pk_test_saved")
    {
        var secretName = $"saved-cards-{Guid.NewGuid():N}";
        var secrets = new Mock<IAmazonSecretsManager>();
        secrets.Setup(client => client.GetSecretValueAsync(It.Is<GetSecretValueRequest>(request => request.SecretId == secretName),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetSecretValueResponse { SecretString = apiKey });
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storefront:SavedCards:StripeTest:Enabled"] = enabled.ToString(),
            ["Storefront:SavedCards:StripeTest:PublishableKey"] = publishableKey,
            ["Storefront:SavedCards:StripeTest:SecretKeyName"] = secretName
        }).Build();
        return new StripeSavedCardProvider(new AWSKMSKeyProvider(secrets.Object, configuration), configuration, _stripe.Object);
    }

    private (Func<BaseOptions?> Options, Func<RequestOptions?> Request) Returns<T>(HttpMethod method, string path, T result) where T : IStripeEntity
    {
        BaseOptions? options = null;
        RequestOptions? request = null;
        _stripe.Setup(client => client.RequestAsync<T>(method, path, It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()))
            .Callback((HttpMethod _, string _, BaseOptions sent, RequestOptions sentRequest, CancellationToken _) => (options, request) = (sent, sentRequest))
            .ReturnsAsync(result);
        return (() => options, () => request);
    }

    private void Throws<T>(HttpMethod method, string path, string code) where T : IStripeEntity =>
        _stripe.Setup(client => client.RequestAsync<T>(method, path, It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StripeException(HttpStatusCode.BadRequest, new StripeError { Code = code }, code));

    [Theory]
    [InlineData(false, "sk_test_saved", "pk_test_saved")]
    [InlineData(true, "sk_test_saved", "pk_live_saved")]
    [InlineData(true, "sk_live_saved", "pk_test_saved")]
    public async Task EveryCall_RefusesADisabledFeatureOrANonTestKey(bool enabled, string apiKey, string publishableKey)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Provider(enabled, apiKey, publishableKey).CreateCustomerAsync(Guid.NewGuid(), CancellationToken.None));
        _stripe.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Cleanup_StillWorksWithTheFeatureOff_ButNeverWithALiveKey()
    {
        Returns(HttpMethod.Get, "/v1/setup_intents/seti_1",
            new SetupIntent { Id = "seti_1", CustomerId = "cus_1", Status = "succeeded", PaymentMethodId = "pm_1" });

        var intent = await Provider(enabled: false).GetSetupIntentForCleanupAsync("seti_1", CancellationToken.None);

        Assert.Equal(new StripeSetupIntentSnapshot("seti_1", null, "cus_1", "succeeded", "pm_1"), intent);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Provider(enabled: false, apiKey: "sk_live_saved").GetSetupIntentForCleanupAsync("seti_1", CancellationToken.None));
    }

    [Fact]
    public async Task CreateCustomer_IsIdempotentPerShopper()
    {
        var shopper = Guid.NewGuid();
        var sent = Returns(HttpMethod.Post, "/v1/customers", new Customer { Id = "cus_new" });

        Assert.Equal("cus_new", await Provider().CreateCustomerAsync(shopper, CancellationToken.None));
        Assert.Equal($"limen-saved-card-customer:{shopper:N}", sent.Request()!.IdempotencyKey);
    }

    [Fact]
    public async Task CreateSetupIntent_AsksForAnOnSessionCardForTheCustomer_IdempotentPerRequest()
    {
        var (shopper, request) = (Guid.NewGuid(), Guid.NewGuid());
        var sent = Returns(HttpMethod.Post, "/v1/setup_intents",
            new SetupIntent { Id = "seti_new", ClientSecret = "seti_secret", CustomerId = "cus_1", Status = "requires_payment_method" });

        var intent = await Provider().CreateSetupIntentAsync("cus_1", shopper, request, CancellationToken.None);

        Assert.Equal(new StripeSetupIntentSnapshot("seti_new", "seti_secret", "cus_1", "requires_payment_method", null), intent);
        var options = Assert.IsType<SetupIntentCreateOptions>(sent.Options());
        Assert.Equal(("cus_1", "on_session", "card"), (options.Customer, options.Usage, Assert.Single(options.PaymentMethodTypes)));
        Assert.Equal($"limen-saved-card-setup:{shopper:N}:{request:N}", sent.Request()!.IdempotencyKey);
    }

    [Fact]
    public async Task GetPaymentMethod_MapsTheCard_AndRedisplayIsAllowedExplicitly()
    {
        Returns(HttpMethod.Get, "/v1/payment_methods/pm_1", new PaymentMethod
        {
            Id = "pm_1", Type = "card", CustomerId = "cus_1",
            Card = new PaymentMethodCard { Brand = "visa", Last4 = "4242", ExpMonth = 12, ExpYear = 2030 }
        });
        var update = Returns(HttpMethod.Post, "/v1/payment_methods/pm_1", new PaymentMethod { Id = "pm_1" });

        var card = await Provider().GetPaymentMethodAsync("pm_1", CancellationToken.None);
        await Provider().SetAllowRedisplayAsync("pm_1", CancellationToken.None);

        Assert.Equal(new StripeSavedCardSnapshot("pm_1", "card", "cus_1", "visa", "4242", 12, 2030), card);
        Assert.Equal("always", Assert.IsType<PaymentMethodUpdateOptions>(update.Options()).AllowRedisplay);
    }

    [Fact]
    public async Task Cleanup_TreatsAlreadyGoneStripeObjectsAsDone()
    {
        Throws<SetupIntent>(HttpMethod.Post, "/v1/setup_intents/seti_gone/cancel", "resource_missing");
        Throws<PaymentMethod>(HttpMethod.Post, "/v1/payment_methods/pm_gone/detach", "resource_missing");
        Throws<Customer>(HttpMethod.Delete, "/v1/customers/cus_gone", "resource_missing");
        var provider = Provider(enabled: false);

        await provider.CancelSetupIntentAsync("seti_gone", CancellationToken.None);
        await provider.DetachPaymentMethodAsync("pm_gone", CancellationToken.None);
        await provider.DeleteCustomerAsync("cus_gone", CancellationToken.None);

        _stripe.Verify(client => client.RequestAsync<Customer>(HttpMethod.Delete, "/v1/customers/cus_gone", It.IsAny<BaseOptions>(),
            It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Cleanup_SurfacesEveryOtherStripeError()
    {
        Throws<SetupIntent>(HttpMethod.Post, "/v1/setup_intents/seti_1/cancel", "rate_limit");
        Throws<PaymentMethod>(HttpMethod.Post, "/v1/payment_methods/pm_1/detach", "rate_limit");
        Throws<Customer>(HttpMethod.Delete, "/v1/customers/cus_1", "rate_limit");
        var provider = Provider();

        await Assert.ThrowsAsync<StripeException>(() => provider.CancelSetupIntentAsync("seti_1", CancellationToken.None));
        await Assert.ThrowsAsync<StripeException>(() => provider.DetachPaymentMethodAsync("pm_1", CancellationToken.None));
        await Assert.ThrowsAsync<StripeException>(() => provider.DeleteCustomerAsync("cus_1", CancellationToken.None));
    }
}

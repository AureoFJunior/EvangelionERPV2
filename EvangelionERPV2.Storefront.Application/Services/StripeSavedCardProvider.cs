using EvangelionERPV2.Shared.Utils;
using Microsoft.Extensions.Configuration;
using Stripe;

namespace EvangelionERPV2.StorefrontModule.Application.Services;

public sealed class StripeSavedCardProvider(AWSKMSKeyProvider secrets, IConfiguration configuration, IStripeClient? stripeClient = null)
    : IStripeSavedCardProvider
{
    public async Task<string> CreateCustomerAsync(Guid shopperId, CancellationToken cancellationToken)
    {
        var client = await CreateClientAsync(cancellationToken);
        var customer = await new CustomerService(client).CreateAsync(new CustomerCreateOptions
        {
        }, new RequestOptions { IdempotencyKey = $"limen-saved-card-customer:{shopperId:N}" }, cancellationToken);
        return customer.Id;
    }

    public async Task<StripeSetupIntentSnapshot> CreateSetupIntentAsync(
        string customerId, Guid shopperId, Guid requestId, CancellationToken cancellationToken)
    {
        var client = await CreateClientAsync(cancellationToken);
        var intent = await new SetupIntentService(client).CreateAsync(new SetupIntentCreateOptions
        {
            Customer = customerId,
            Usage = "on_session",
            PaymentMethodTypes = ["card"]
        }, new RequestOptions { IdempotencyKey = $"limen-saved-card-setup:{shopperId:N}:{requestId:N}" }, cancellationToken);
        return Snapshot(intent);
    }

    public async Task<StripeSetupIntentSnapshot> GetSetupIntentAsync(string setupIntentId, CancellationToken cancellationToken)
    {
        var intent = await new SetupIntentService(await CreateClientAsync(cancellationToken))
            .GetAsync(setupIntentId, cancellationToken: cancellationToken);
        return Snapshot(intent);
    }

    public async Task<StripeSetupIntentSnapshot> GetSetupIntentForCleanupAsync(string setupIntentId, CancellationToken cancellationToken)
    {
        var intent = await new SetupIntentService(await CreateCleanupClientAsync(cancellationToken))
            .GetAsync(setupIntentId, cancellationToken: cancellationToken);
        return Snapshot(intent);
    }

    public async Task CancelSetupIntentAsync(string setupIntentId, CancellationToken cancellationToken)
    {
        try
        {
            _ = await new SetupIntentService(await CreateCleanupClientAsync(cancellationToken))
                .CancelAsync(setupIntentId, cancellationToken: cancellationToken);
        }
        catch (StripeException exception) when (exception.StripeError?.Code == "resource_missing") { }
    }

    public async Task<StripeSavedCardSnapshot> GetPaymentMethodAsync(string paymentMethodId, CancellationToken cancellationToken)
    {
        var method = await new PaymentMethodService(await CreateClientAsync(cancellationToken))
            .GetAsync(paymentMethodId, cancellationToken: cancellationToken);
        var card = method.Card;
        return new StripeSavedCardSnapshot(
            method.Id,
            method.Type,
            method.CustomerId,
            card?.Brand,
            card?.Last4,
            card?.ExpMonth is { } month ? checked((int)month) : null,
            card?.ExpYear is { } year ? checked((int)year) : null);
    }

    public async Task SetAllowRedisplayAsync(string paymentMethodId, CancellationToken cancellationToken) =>
        _ = await new PaymentMethodService(await CreateClientAsync(cancellationToken)).UpdateAsync(
            paymentMethodId,
            new PaymentMethodUpdateOptions { AllowRedisplay = "always" },
            cancellationToken: cancellationToken);

    public async Task DetachPaymentMethodAsync(string paymentMethodId, CancellationToken cancellationToken)
    {
        try
        {
            _ = await new PaymentMethodService(await CreateCleanupClientAsync(cancellationToken))
                .DetachAsync(paymentMethodId, cancellationToken: cancellationToken);
        }
        catch (StripeException exception) when (exception.StripeError?.Code == "resource_missing")
        {
        }
    }

    public async Task DeleteCustomerAsync(string customerId, CancellationToken cancellationToken)
    {
        try
        {
            _ = await new CustomerService(await CreateCleanupClientAsync(cancellationToken))
                .DeleteAsync(customerId, cancellationToken: cancellationToken);
        }
        catch (StripeException exception) when (exception.StripeError?.Code == "resource_missing")
        {
        }
    }

    private async Task<IStripeClient> CreateClientAsync(CancellationToken cancellationToken)
    {
        var secretName = configuration["Storefront:SavedCards:StripeTest:SecretKeyName"];
        if (!bool.TryParse(configuration["Storefront:SavedCards:StripeTest:Enabled"], out var enabled) || !enabled ||
            configuration["Storefront:SavedCards:StripeTest:PublishableKey"] is not { } publishableKey ||
            !publishableKey.StartsWith("pk_test_", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(secretName))
            throw new InvalidOperationException("Stripe test saved cards are disabled or not configured.");

        return await CreateTestClientAsync(secretName, cancellationToken);
    }

    // Account deletion must remain possible after the feature flag is turned off. This path
    // bypasses only the feature flag and still refuses every non-test credential.
    private async Task<IStripeClient> CreateCleanupClientAsync(CancellationToken cancellationToken)
    {
        var secretName = configuration["Storefront:SavedCards:StripeTest:SecretKeyName"];
        if (string.IsNullOrWhiteSpace(secretName))
            throw new InvalidOperationException("Stripe test credentials are unavailable for saved-card cleanup.");
        return await CreateTestClientAsync(secretName, cancellationToken);
    }

    private async Task<IStripeClient> CreateTestClientAsync(string secretName, CancellationToken cancellationToken)
    {
        var apiKey = await secrets.GetKMSKeyAsync(secretName, cancellationToken);
        if (!apiKey.StartsWith("sk_test_", StringComparison.Ordinal))
            throw new InvalidOperationException("Stripe saved cards require a test-mode API key.");
        return stripeClient ?? StripeClients.Create(apiKey);
    }

    private static StripeSetupIntentSnapshot Snapshot(SetupIntent intent) => new(
        intent.Id,
        intent.ClientSecret,
        intent.CustomerId,
        intent.Status,
        intent.PaymentMethodId);
}

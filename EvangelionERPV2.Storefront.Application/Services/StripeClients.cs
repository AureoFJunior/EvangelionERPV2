using Stripe;

namespace EvangelionERPV2.StorefrontModule.Application.Services;

/// <summary>Server-side Stripe clients share one HttpClient with a 30-second timeout and one network retry.</summary>
public static class StripeClients
{
    private static readonly IHttpClient Http =
        new SystemNetHttpClient(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, maxNetworkRetries: 1);

    public static IStripeClient Create(string apiKey) => new StripeClient(apiKey, httpClient: Http);
}

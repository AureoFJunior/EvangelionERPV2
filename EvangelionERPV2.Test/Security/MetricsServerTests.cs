using System.Net;
using System.Net.Http.Headers;
using EvangelionERPV2.Shared.Utils;
using Microsoft.Extensions.Configuration;

namespace EvangelionERPV2.Test.Security
{
    public class MetricsServerTests
    {
        [Fact]
        public async Task WithoutAToken_ThePortStaysClosed() =>
            Assert.Null(await MetricsServer.StartAsync(Configuration(null), port: 0));

        [Theory]
        [InlineData(null, HttpStatusCode.Unauthorized)]
        [InlineData("another-token", HttpStatusCode.Unauthorized)]
        [InlineData("scrape-token", HttpStatusCode.OK)]
        public async Task OnlyTheConfiguredTokenReadsTheMetrics(string? token, HttpStatusCode expected)
        {
            await using var server = await MetricsServer.StartAsync(Configuration("scrape-token"), port: 0);
            using var client = new HttpClient();
            if (token != null)
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await client.GetAsync(server!.Urls.Single().Replace("0.0.0.0", "127.0.0.1") + "/metrics");

            Assert.Equal(expected, response.StatusCode);
            Assert.Equal(expected == HttpStatusCode.OK, (await response.Content.ReadAsStringAsync()).Contains("# TYPE"));
        }

        private static IConfiguration Configuration(string? token) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Metrics:ScrapeToken"] = token })
            .Build();
    }
}

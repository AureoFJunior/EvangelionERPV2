using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Prometheus;
using Serilog;

namespace EvangelionERPV2.Shared.Utils
{
    /// <summary>
    /// The Prometheus scrape endpoint, on its own unpublished port. It answers only the bearer token in
    /// <c>Metrics:ScrapeToken</c>, and does not listen at all when none is configured.
    /// </summary>
    public static class MetricsServer
    {
        public static async Task<WebApplication?> StartAsync(IConfiguration configuration, int port = 9101)
        {
            var token = configuration["Metrics:ScrapeToken"];
            if (string.IsNullOrWhiteSpace(token))
            {
                Log.Information("Metrics:ScrapeToken is not set; the metrics port stays closed.");
                return null;
            }

            var expected = SHA256.HashData(Encoding.UTF8.GetBytes($"Bearer {token.Trim()}"));

            var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
            builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
            {
                options.AddServerHeader = false;
                options.Listen(IPAddress.Any, port);
            });

            var app = builder.Build();
            app.Run(async context =>
            {
                var given = SHA256.HashData(Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString()));
                if (!CryptographicOperations.FixedTimeEquals(given, expected))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                context.Response.ContentType = "text/plain; version=0.0.4; charset=utf-8";
                await Metrics.DefaultRegistry.CollectAndExportAsTextAsync(context.Response.Body, context.RequestAborted);
            });

            await app.StartAsync();
            return app;
        }
    }
}

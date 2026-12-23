using System.Net;
using Asp.Versioning;
using EvangelionERPV2.Web.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace EvangelionERPV2.Test.Security
{
    /// <summary>Production's limits belong to the endpoint: however the URL is spelled, one counter.</summary>
    public class EndpointRateLimitHttpTests
    {
        [ApiController]
        [ApiVersion("1.0")]
        [Route("api/v{version:apiVersion}/User/[action]")]
        public class RateLimitProbeController : ControllerBase
        {
            [HttpPost] public IActionResult LogInto() => Ok();
            [HttpPost] public IActionResult VerifyMfa() => Ok();
            [HttpGet("{id}")] public IActionResult GetUser(string id) => Ok(id);
        }

        [Theory]
        [InlineData("LogInto", 5)]
        [InlineData("VerifyMfa", 10)]
        public async Task EverySpellingOfAnEndpoint_SharesItsLimit(string action, int limit)
        {
            using var host = await StartAsync();
            using var client = host.GetTestClient();
            string[] spellings = [$"/api/v1/User/{action}", $"/api/v1.0/User/{action}", $"/api/v1/user/{action.ToUpperInvariant()}", $"/API/V1/User/{action}/", $"/api/v1.0/User/{action}/"];

            for (var i = 0; i < limit; i++)
                Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(spellings[i % spellings.Length], null)).StatusCode);

            foreach (var spelling in spellings)
                Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsync(spelling, null)).StatusCode);
        }

        [Fact]
        public async Task DifferentResources_KeepTheirOwnCounters()
        {
            using var host = await StartAsync();
            using var client = host.GetTestClient();

            for (var i = 0; i < 70; i++)
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/v1/User/GetUser/{i}")).StatusCode);
        }

        private static async Task<IHost> StartAsync()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(dir.FullName, "EvangelionERPV2.sln"))) dir = dir.Parent!;
            var configuration = new ConfigurationBuilder()
                .AddJsonFile(Path.Combine(dir.FullName, "EvangelionERPV2.Web", "appsettings.Production.json"))
                .Build();

            return await new HostBuilder()
                .ConfigureWebHost(web => web
                    .UseTestServer()
                    .ConfigureServices(services =>
                    {
                        StorefrontRateLimit.AddIpRateLimiting(services, configuration);
                        services.AddControllers().ConfigureApplicationPartManager(manager =>
                        {
                            manager.ApplicationParts.Clear();
                            manager.FeatureProviders.Clear();
                            manager.FeatureProviders.Add(new ProbeOnly());
                            manager.ApplicationParts.Add(new Microsoft.AspNetCore.Mvc.ApplicationParts.AssemblyPart(typeof(RateLimitProbeController).Assembly));
                        });
                        services.AddApiVersioning(options => options.ApiVersionReader = new UrlSegmentApiVersionReader()).AddMvc();
                    })
                    .Configure(app =>
                    {
                        app.Use((context, next) =>
                        {
                            context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.9");
                            return next();
                        });
                        app.UseRouting();
                        app.UseMiddleware<EndpointIpRateLimitMiddleware>();
                        app.UseEndpoints(endpoints => endpoints.MapControllers());
                    }))
                .StartAsync();
        }

        private sealed class ProbeOnly : Microsoft.AspNetCore.Mvc.Controllers.ControllerFeatureProvider
        {
            protected override bool IsController(System.Reflection.TypeInfo type) => type.AsType() == typeof(RateLimitProbeController);
        }
    }
}

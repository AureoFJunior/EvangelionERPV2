using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using EvangelionERPV2.Shared.Exceptions;
using EvangelionERPV2.Shared.Utils;
using EvangelionERPV2.Web.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Moq;
using StackExchange.Redis;

namespace EvangelionERPV2.Test.Security
{
    public class RedisAttemptLimiterTests
    {
        [Fact]
        public async Task AFailedFirstConnection_IsReportedAsUnavailable_AndTriedAgain()
        {
            var secrets = new Mock<IAmazonSecretsManager>();
            secrets.SetupSequence(x => x.GetSecretValueAsync(It.IsAny<GetSecretValueRequest>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new AmazonSecretsManagerException("unavailable"))
                .ReturnsAsync(new GetSecretValueResponse { SecretString = "127.0.0.1:1,connectTimeout=200,syncTimeout=200,asyncTimeout=200,connectRetry=0" });
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RedisSettings:ConnectionString"] = $"redis-{Guid.NewGuid():N}"
            }).Build();
            var limiter = new RedisAttemptLimiter(new AWSKMSKeyProvider(secrets.Object, configuration), configuration);

            var first = await Assert.ThrowsAsync<AttemptLimiterUnavailableException>(Take);
            var second = await Assert.ThrowsAsync<AttemptLimiterUnavailableException>(Take);

            Assert.IsNotAssignableFrom<RedisException>(first.InnerException);
            Assert.IsAssignableFrom<RedisException>(second.InnerException);

            var http = new DefaultHttpContext();
            await new ExceptionHandlingMiddleware(_ => Task.FromException(first), Mock.Of<IHostEnvironment>()).InvokeAsync(http);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, http.Response.StatusCode);

            Task Take() => limiter.TryTakeAsync("key", 1, TimeSpan.FromMinutes(1));
        }
    }
}

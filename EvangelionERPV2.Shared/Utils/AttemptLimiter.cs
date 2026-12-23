using EvangelionERPV2.Shared.Exceptions;
using Microsoft.Extensions.Configuration;
using StackExchange.Redis;

namespace EvangelionERPV2.Shared.Utils
{
    /// <summary>
    /// Attempts against a key inside a fixed window, shared by every replica. The attempt is counted
    /// before it is judged, so parallel requests cannot all pass on the same stale count.
    /// While Redis is down every call throws <see cref="AttemptLimiterUnavailableException"/> (a 503), so an
    /// attempt is refused rather than left uncounted.
    /// </summary>
    public interface IAttemptLimiter
    {
        /// <summary>Counts one attempt. False when the key has already used <paramref name="max"/> in this window.</summary>
        Task<bool> TryTakeAsync(string key, int max, TimeSpan window);

        /// <summary>Gives back one attempt that turned out not to be a failure.</summary>
        Task RefundAsync(string key);
    }

    public sealed class RedisAttemptLimiter : IAttemptLimiter
    {
        private const string Prefix = "attempts:";

        private const string TakeScript =
            "local n = redis.call('incr', KEYS[1]) if n == 1 then redis.call('pexpire', KEYS[1], ARGV[1]) end return n";

        private const string RefundScript =
            "if tonumber(redis.call('get', KEYS[1]) or '0') > 0 then return redis.call('decr', KEYS[1]) else return 0 end";

        private readonly Lazy<IConnectionMultiplexer> _connection;

        public RedisAttemptLimiter(AWSKMSKeyProvider kmsProvider, IConfiguration configuration)
        {
            _connection = RedisLease.Connect(kmsProvider, configuration);
        }

        public async Task<bool> TryTakeAsync(string key, int max, TimeSpan window) =>
            (long)await RunAsync(database => database.ScriptEvaluateAsync(
                TakeScript, [Prefix + key], [(long)window.TotalMilliseconds])) <= max;

        public Task RefundAsync(string key) =>
            RunAsync(database => database.ScriptEvaluateAsync(RefundScript, [Prefix + key]));

        private async Task<TResult> RunAsync<TResult>(Func<IDatabase, Task<TResult>> command)
        {
            IDatabase database;
            try
            {
                database = _connection.Value.GetDatabase();
            }
            catch (Exception ex)
            {
                throw new AttemptLimiterUnavailableException(ex);
            }

            try
            {
                return await command(database);
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                throw new AttemptLimiterUnavailableException(ex);
            }
        }
    }
}

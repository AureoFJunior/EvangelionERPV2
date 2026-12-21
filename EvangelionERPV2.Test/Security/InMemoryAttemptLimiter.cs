using EvangelionERPV2.Shared.Utils;

namespace EvangelionERPV2.Test.Security
{
    internal sealed class InMemoryAttemptLimiter : IAttemptLimiter
    {
        public Dictionary<string, int> Counts { get; } = [];

        public Task<bool> TryTakeAsync(string key, int max, TimeSpan window) =>
            Task.FromResult((Counts[key] = Counts.GetValueOrDefault(key) + 1) <= max);

        public Task RefundAsync(string key)
        {
            Counts[key]--;
            return Task.CompletedTask;
        }

        public Task ClearAsync(string key)
        {
            Counts.Remove(key);
            return Task.CompletedTask;
        }
    }
}

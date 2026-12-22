using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using GameHubz.Common.Interfaces;

namespace GameHubz.Logic.Test.Bracket
{
    /// <summary>
    /// Fully working in-memory <see cref="ICacheService"/> for tests. Behaves like a real cache
    /// (get-after-set returns the stored value, remove evicts) so that the BracketService caching
    /// branches are exercised the same way they are in production, just without Redis.
    /// </summary>
    internal sealed class FakeCacheService : ICacheService
    {
        private readonly Dictionary<string, object?> store = new();
        private readonly List<string> removedKeys = new();
        private readonly List<string> removedPatterns = new();

        public int SetCount { get; private set; }
        public int RemoveCount { get; private set; }
        public IReadOnlyList<string> RemovedKeys => removedKeys;
        public IReadOnlyList<string> RemovedPatterns => removedPatterns;

        public Task<T?> GetAsync<T>(string key)
        {
            if (store.TryGetValue(key, out var value) && value is T typed)
            {
                return Task.FromResult<T?>(typed);
            }

            return Task.FromResult<T?>(default);
        }

        /// <summary>Runs once, right before a key with this prefix is stored: what another request does at that moment.</summary>
        public (string Prefix, Func<Task> Run)? BeforeSetOf { get; set; }

        public async Task SetAsync<T>(string key, T value, TimeSpan? expiry = null)
        {
            if (BeforeSetOf is { } hook && key.StartsWith(hook.Prefix, StringComparison.Ordinal))
            {
                BeforeSetOf = null;
                await hook.Run();
            }

            store[key] = value;
            SetCount++;
        }

        public Task RemoveAsync(string key)
        {
            store.Remove(key);
            removedKeys.Add(key);
            RemoveCount++;
            return Task.CompletedTask;
        }

        // Counters live in the same store as everything else here; the real implementation keeps
        // them as plain Redis strings so RemoveAsync resets them, and that holds in-memory too.
        public Task<long> IncrementAsync(string key, TimeSpan window)
        {
            long next = (store.TryGetValue(key, out var existing) && existing is long current ? current : 0) + 1;

            store[key] = next;

            return Task.FromResult(next);
        }

        public Task DecrementCounterAsync(string key)
        {
            if (store.TryGetValue(key, out var existing) && existing is long current && current > 0)
            {
                store[key] = current - 1;
            }

            return Task.CompletedTask;
        }

        public Task<long> GetCounterAsync(string key)
        {
            return Task.FromResult(store.TryGetValue(key, out var value) && value is long counter ? counter : 0);
        }

        public Task RemoveCounterAsync(string key)
        {
            store.Remove(key);
            return Task.CompletedTask;
        }

        public Task<string?> GetRemovalStampAsync(string pattern)
        {
            int removals = removedPatterns.Count(p => p == pattern);
            return Task.FromResult(removals == 0 ? null : removals.ToString());
        }

        public Task RemoveByPatternAsync(string pattern)
        {
            removedPatterns.Add(pattern);
            int star = pattern.IndexOf('*');
            if (star < 0)
            {
                store.Remove(pattern);
                return Task.CompletedTask;
            }

            string prefix = pattern.Substring(0, star);
            foreach (var key in store.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            {
                store.Remove(key);
            }

            return Task.CompletedTask;
        }
    }
}

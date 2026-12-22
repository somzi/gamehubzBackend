namespace GameHubz.Logic.Utility
{
    internal static class CacheServiceExtensions
    {
        /// <summary>
        /// Stores a value built from a database read, unless it was invalidated since
        /// <paramref name="stamp"/> (<see cref="ICacheService.GetRemovalStampAsync"/>) was taken BEFORE that
        /// read. A result saved in between clears the cache first, and the older bracket was then stored on
        /// top of it for the next five minutes.
        ///
        /// The second look closes the gap between the first one and the write: an invalidation leaves its
        /// stamp before it deletes, so it either is seen here or deletes what was just stored.
        /// </summary>
        public static async Task SetUnlessRemovedAsync<T>(
            this ICacheService cache, string key, T value, TimeSpan expiry, string pattern, string? stamp)
        {
            if (await cache.GetRemovalStampAsync(pattern) != stamp) return;

            await cache.SetAsync(key, value, expiry);

            if (await cache.GetRemovalStampAsync(pattern) != stamp) await cache.RemoveAsync(key);
        }
    }
}

using System.Globalization;
using GameHub.Server.Infrastructure;

namespace GameHub.Server.Redis;

internal sealed class SteamNewsCache(RedisCache redis, TimeSpan ttl)
{
    public Task<SteamPost[]> GetOrCreateAsync(uint appId, Func<Task<SteamPost[]>> load, CancellationToken token) =>
        redis.GetOrCreateAsync(() => $"gamehub:steam:news:v1:{appId.ToString(CultureInfo.InvariantCulture)}", ttl, load, token);
}

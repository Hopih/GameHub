using System.Security.Cryptography;
using System.Text.Json;

namespace GameHub.Server.Redis;

public sealed class RecommendationCache
{
    private readonly RedisCache _redis;
    private readonly TimeSpan _ttl;
    private readonly string _prefix;

    internal RecommendationCache(RedisCache redis, TimeSpan ttl, Uri embeddingsUrl, Uri qdrantUrl, Uri? rerankerUrl)
    {
        _redis = redis;
        _ttl = ttl;
        var scope = Hash(new { embeddingsUrl, qdrantUrl, rerankerUrl });
        _prefix = $"gamehub:recommendations:v1:{scope}";
    }

    public Task<T> GetOrCreateAsync<T>(string kind, object inputs, Func<Task<T>> load, CancellationToken token)
        where T : class => _redis.GetOrCreateAsync(() => $"{_prefix}:{kind}:{Hash(inputs)}", _ttl, load, token);

    private static string Hash(object value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}

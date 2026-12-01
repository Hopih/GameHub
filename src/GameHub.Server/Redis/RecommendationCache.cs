using System.Security.Cryptography;
using System.Text.Json;
using StackExchange.Redis;

namespace GameHub.Server.Redis;

public sealed class RecommendationCache : IDisposable
{
    private readonly ConnectionMultiplexer? _connection;
    private readonly TimeSpan _ttl;
    private readonly string _prefix;

    private RecommendationCache(ConnectionMultiplexer? connection, TimeSpan ttl, string scope)
    {
        _connection = connection;
        _ttl = ttl;
        _prefix = $"gamehub:recommendations:v1:{scope}";
    }

    public static async Task<RecommendationCache> ConnectAsync(Uri embeddingsUrl, Uri qdrantUrl, Uri? rerankerUrl)
    {
        var seconds = int.Parse(Environment.GetEnvironmentVariable("GAMEHUB_CACHE_TTL_SECONDS") ?? "300");
        ArgumentOutOfRangeException.ThrowIfNegative(seconds);
        var scope = Hash(new { embeddingsUrl, qdrantUrl, rerankerUrl });
        if (seconds == 0)
            return new RecommendationCache(null, TimeSpan.Zero, scope);

        var redisConnection = Environment.GetEnvironmentVariable("GAMEHUB_REDIS_CONNECTION");
        var options = ConfigurationOptions.Parse(redisConnection ?? "127.0.0.1:6379");
        options.AbortOnConnectFail = false;
        options.ConnectRetry = 0;
        options.ConnectTimeout = 1000;
        options.AsyncTimeout = 500;
        options.BacklogPolicy = BacklogPolicy.FailFast;
        var connection = await ConnectionMultiplexer.ConnectAsync(options);
        if (redisConnection is null && !connection.IsConnected && await LocalRedis.StartAsync())
        {
            connection.Dispose();
            connection = await ConnectionMultiplexer.ConnectAsync(options);
        }

        return new RecommendationCache(connection, TimeSpan.FromSeconds(seconds), scope);
    }

    public async Task<T> GetOrCreateAsync<T>(string kind, object inputs, Func<Task<T>> load, CancellationToken token)
        where T : class
    {
        if (_connection?.IsConnected != true)
            return await load();

        var key = $"{_prefix}:{kind}:{Hash(inputs)}";
        var db = _connection.GetDatabase();
        try
        {
            var value = await db.StringGetAsync(key).WaitAsync(token);
            if (value.HasValue && JsonSerializer.Deserialize<T>((byte[])value!, JsonSerializerOptions.Web) is { } hit)
                return hit;
        }
        catch (Exception error) when (error is RedisException or TimeoutException or JsonException)
        {
            Console.Error.WriteLine($"Ошибка чтения кеша рекомендаций ({error.GetType().Name}).");
        }

        var result = await load();
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(result, JsonSerializerOptions.Web);
            await db.StringSetAsync(key, bytes, _ttl).WaitAsync(token);
        }
        catch (Exception error) when (error is RedisException or TimeoutException)
        {
            Console.Error.WriteLine($"Ошибка записи кеша рекомендаций ({error.GetType().Name}).");
        }
        return result;
    }

    private static string Hash(object value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    public void Dispose() => _connection?.Dispose();
}

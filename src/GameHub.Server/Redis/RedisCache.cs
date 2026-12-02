using System.Text.Json;
using StackExchange.Redis;

namespace GameHub.Server.Redis;

internal sealed class RedisCache(ConnectionMultiplexer? connection) : IDisposable
{
    public static async Task<RedisCache> ConnectAsync(bool enabled)
    {
        if (!enabled)
            return new RedisCache(null);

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

        return new RedisCache(connection);
    }

    public async Task<T> GetOrCreateAsync<T>(Func<RedisKey> getKey, TimeSpan ttl, Func<Task<T>> load, CancellationToken token)
        where T : class
    {
        if (ttl == TimeSpan.Zero || connection?.IsConnected != true)
            return await load();

        var key = getKey();
        var db = connection.GetDatabase();
        try
        {
            var value = await db.StringGetAsync(key).WaitAsync(token);
            if (value.HasValue && JsonSerializer.Deserialize<T>((byte[])value!, JsonSerializerOptions.Web) is { } hit)
                return hit;
        }
        catch (Exception error) when (error is RedisException or TimeoutException or JsonException)
        {
            Console.Error.WriteLine($"Ошибка чтения кеша Redis ({error.GetType().Name}).");
        }

        var result = await load();
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(result, JsonSerializerOptions.Web);
            await db.StringSetAsync(key, bytes, ttl).WaitAsync(token);
        }
        catch (Exception error) when (error is RedisException or TimeoutException)
        {
            Console.Error.WriteLine($"Ошибка записи кеша Redis ({error.GetType().Name}).");
        }
        return result;
    }

    public void Dispose() => connection?.Dispose();
}

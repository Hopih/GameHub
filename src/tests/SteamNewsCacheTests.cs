using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using GameHub.Server.Infrastructure;
using GameHub.Server.Redis;
using StackExchange.Redis;

namespace GameHub.Server.Tests;

public sealed class SteamNewsCacheTests
{
    [RedisFact]
    public async Task CachesSuccessfulNewsByAppIdWithExpiryAndRetriesSteamFailures()
    {
        var connection = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable("GAMEHUB_TEST_REDIS")!);
        using var redis = new RedisCache(connection);
        var db = connection.GetDatabase();
        var ttl = TimeSpan.FromMinutes(10);
        var appId = (uint)Random.Shared.NextInt64(int.MaxValue, uint.MaxValue);
        var emptyAppId = appId + 1;
        var key = $"gamehub:steam:news:v1:{appId.ToString(CultureInfo.InvariantCulture)}";
        var emptyKey = $"gamehub:steam:news:v1:{emptyAppId.ToString(CultureInfo.InvariantCulture)}";
        using var handler = new SteamHandler(emptyAppId);
        using var http = new HttpClient(handler);
        var steam = new SteamClient(http, new SteamNewsCache(redis, ttl));
        var token = CancellationToken.None;

        try
        {
            var fresh = Assert.Single(await steam.GetNewsAsync(appId, token));
            Assert.Equal(fresh, Assert.Single(await steam.GetNewsAsync(appId, token)));
            Assert.InRange((await db.KeyTimeToLiveAsync(key)).GetValueOrDefault(), TimeSpan.FromSeconds(1), ttl);

            handler.Fail = true;
            await Assert.ThrowsAsync<HttpRequestException>(() => steam.GetNewsAsync(emptyAppId, token));
            Assert.False(await db.KeyExistsAsync(emptyKey));

            handler.Fail = false;
            Assert.Empty(await steam.GetNewsAsync(emptyAppId, token));
            Assert.Empty(await steam.GetNewsAsync(emptyAppId, token));
            Assert.Equal(new[] { appId, emptyAppId, emptyAppId }, handler.Requests);
        }
        finally
        {
            await db.KeyDeleteAsync([key, emptyKey]);
        }
    }

    [Fact]
    public async Task LoadsSteamNewsWhenRedisIsUnavailable()
    {
        using var redis = new RedisCache(null);
        using var handler = new SteamHandler(401);
        using var http = new HttpClient(handler);
        var steam = new SteamClient(http, new SteamNewsCache(redis, TimeSpan.FromMinutes(10)));

        Assert.Single(await steam.GetNewsAsync(400, CancellationToken.None));
        Assert.Single(await steam.GetNewsAsync(400, CancellationToken.None));
        Assert.Equal(new[] { 400u, 400u }, handler.Requests);
    }

    private sealed class SteamHandler(uint emptyAppId) : HttpMessageHandler
    {
        public List<uint> Requests { get; } = [];
        public bool Fail { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var appIdParameter = request.RequestUri!.Query.Split('&')[0];
            var appId = uint.Parse(appIdParameter["?appid=".Length..], CultureInfo.InvariantCulture);
            Requests.Add(appId);
            if (Fail)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));

            var post = new { title = "Patch", url = "https://example.org/patch", date = 42 };
            var newsitems = appId == emptyAppId ? [] : new[] { post };
            var payload = new { appnews = new { appid = appId, newsitems } };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(payload) });
        }
    }

    private sealed class RedisFactAttribute : FactAttribute
    {
        public RedisFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GAMEHUB_TEST_REDIS")))
                Skip = "Set GAMEHUB_TEST_REDIS to a test Redis instance.";
        }
    }
}

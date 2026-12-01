using System.Net;
using System.Net.Http.Json;
using GameHub.Orm;
using GameHub.Server.Infrastructure;
using GameHub.Server.Models;

namespace GameHub.Server.Tests;

public sealed class FavoriteSteamNewsTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RequiresOneMatchingSteamApp(int matchingApps)
    {
        using var http = new HttpClient(new StoreHandler(101) { MatchingApps = matchingApps });
        var match = await new SteamClient(http).FindUniqueGameAsync("Portal", CancellationToken.None);
        Assert.Equal(matchingApps == 1 ? (uint?)400 : null, match?.AppId);
    }

    [PostgresFact]
    public async Task AmbiguityIsRetriedAndTheConfirmedMappingSurvivesReopeningTheDatabase()
    {
        var connection = Environment.GetEnvironmentVariable("GAMEHUB_TEST_DATABASE")!;
        await using var db = new PgDb(connection);
        var gameId = Random.Shared.Next(1, int.MaxValue);
        var mappings = db.Table<SteamGameMapping, int>();
        Assert.Null(await mappings.FindAsync(gameId));
        var users = db.Table<User, Guid>();
        var name = Guid.NewGuid().ToString("N");
        var user = await users.InsertReturningAsync(new User { Nickname = name, Email = name + "@example.org", PasswordHash = "test" });
        using var handler = new StoreHandler(gameId) { MatchingApps = 2 };
        using var http = new HttpClient(handler);
        var rawg = new RawgClient(http, "test");
        var steam = new SteamClient(http);
        try
        {
            await new FavoritesRepository(db).SaveAsync(user.Id, gameId, """{"name":"User-supplied title"}""");
            var service = new FavoriteSteamNews(db, rawg, steam);

            Assert.Empty(await service.LoadAsync(user.Id, CancellationToken.None));
            Assert.Null(await mappings.FindAsync(gameId));

            handler.MatchingApps = 1;
            var first = Assert.Single(await service.LoadAsync(user.Id, CancellationToken.None));
            Assert.Equal("Portal", first.GameName);
            Assert.Equal(400u, first.AppId);

            await using var reopened = new PgDb(connection);
            var second = await new FavoriteSteamNews(reopened, rawg, steam).LoadAsync(user.Id, CancellationToken.None);
            Assert.Equal(first, Assert.Single(second));
            Assert.Equal(2, handler.CatalogRequests);
            Assert.Equal(2, handler.SearchRequests);
            Assert.Equal(2, handler.NewsRequests);
        }
        finally
        {
            await mappings.DeleteAsync(gameId);
            await users.DeleteAsync(user.Id);
        }
    }

    private sealed class StoreHandler(int gameId) : HttpMessageHandler
    {
        public int MatchingApps { get; set; }
        public int CatalogRequests { get; private set; }
        public int SearchRequests { get; private set; }
        public int NewsRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!;
            object payload;
            switch (url.Host)
            {
                case "api.rawg.io":
                    Assert.Equal($"/api/games/{gameId}", url.AbsolutePath);
                    CatalogRequests++;
                    payload = new { id = gameId, name = "Portal" };
                    break;
                case "store.steampowered.com":
                    Assert.Contains("term=Portal", url.Query);
                    SearchRequests++;
                    var items = Enumerable.Range(0, MatchingApps)
                        .Select(i => new { id = 400 + i, name = "PORTAL", type = "app" })
                        .Append(new { id = 599, name = "Portal 2", type = "app" });
                    payload = new { items };
                    break;
                case "api.steampowered.com":
                    Assert.Contains("appid=400", url.Query);
                    NewsRequests++;
                    var post = new { title = "Patch", url = "https://example.org/patch", date = 42 };
                    payload = new { appnews = new { appid = 400, newsitems = new[] { post } } };
                    break;
                default:
                    throw new InvalidOperationException(url.Host);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(payload) });
        }
    }

    private sealed class PostgresFactAttribute : FactAttribute
    {
        public PostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GAMEHUB_TEST_DATABASE")))
                Skip = "Set GAMEHUB_TEST_DATABASE to a test database initialized with schema.sql.";
        }
    }
}

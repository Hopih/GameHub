using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using GameHub.Orm;
using GameHub.Server.Models;

namespace GameHub.Server.Infrastructure;

internal sealed class FavoriteSteamNews(PgDb database, RawgClient rawg, SteamClient steam)
{
    private PgTable<SteamGameMapping, int> Mappings => database.Table<SteamGameMapping, int>();

    public async Task<FavoritePost[]> LoadAsync(Guid userId, CancellationToken token)
    {
        var favorites = await database.Table<UserFavorite, (Guid, int)>()
            .Where(row => row.UserId == userId)
            .LeftJoinAsync(Mappings.Query(), row => row.GameId, mapping => mapping.RawgGameId, token);
        var posts = new ConcurrentBag<FavoritePost>();
        Exception? firstFailure = null;
        await Parallel.ForEachAsync(favorites, new ParallelOptions
        {
            CancellationToken = token,
            MaxDegreeOfParallelism = 6
        }, async (favorite, cancellation) =>
        {
            try
            {
                var mapping = favorite.Right ?? await MatchGameAsync(favorite.Left.GameId, cancellation);
                if (mapping is null) return;

                var appId = checked((uint)mapping.AppId);
                var news = await steam.GetNewsAsync(appId, cancellation);
                if (news.Length > 0)
                {
                    var post = news[0];
                    posts.Add(new FavoritePost(appId, mapping.Name, post.Title, post.Url, post.PublishedAt));
                }
            }
            catch (Exception error) when (error is HttpRequestException or JsonException)
            {
                Interlocked.CompareExchange(ref firstFailure, error, null);
            }
        });

        if (posts.IsEmpty && firstFailure is not null)
            ExceptionDispatchInfo.Throw(firstFailure);

        return posts.OrderByDescending(post => post.PublishedAt)
            .ThenBy(post => post.GameName, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(post => post.AppId)
            .ToArray();
    }

    private async Task<SteamGameMapping?> MatchGameAsync(int rawgId, CancellationToken token)
    {
        // The shared mapping must use the catalog title, not a user-supplied favorite snapshot.
        string json;
        try
        {
            json = await rawg.GetGameAsync(rawgId.ToString(CultureInfo.InvariantCulture), token);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var game = JsonSerializer.Deserialize<CatalogGame>(json, JsonSerializerOptions.Web);
        if (game?.Id != rawgId || string.IsNullOrWhiteSpace(game.Name))
            return null;

        var match = await steam.FindUniqueGameAsync(game.Name, token);
        if (match is null) return null;

        var mapping = new SteamGameMapping { RawgGameId = rawgId, AppId = match.AppId, Name = game.Name };
        await Mappings.UpsertAsync(mapping, token);
        return mapping;
    }

    private sealed record CatalogGame(int Id, string? Name);
}

internal sealed record FavoritePost(uint AppId, string GameName, string Title, string Url, long PublishedAt);

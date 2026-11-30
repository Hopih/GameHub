using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using GameHub.Server.Infrastructure;
using Npgsql;

namespace GameHub.Server.Controllers;

internal sealed class SteamNewsController(SteamClient steam, Database database)
{
    public Task SearchAsync(HttpListenerContext context)
    {
        var title = context.Request.QueryString["q"]?.Trim();
        if (title is null || title.Length is 0 or > 100)
            return ResponseWriter.SendAsync(context.Response, "Введите название игры длиной до 100 символов.", HttpStatusCode.BadRequest);

        return SendResultsAsync(context.Response, token => steam.SearchAsync(title, token));
    }

    public Task FavoritesAsync(HttpListenerContext context, Guid userId, ClaimsIdentity identity) =>
        SendResultsAsync(context.Response, async token =>
        {
            var titles = new List<string>();
            await using (var connection = await database.OpenConnectionAsync(token))
            {
                await using var command = new NpgsqlCommand("""
                    SELECT game->>'name' FROM public.user_favorites WHERE user_id = @userId;
                    """, connection);
                command.Parameters.AddWithValue("userId", userId);

                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    if (!reader.IsDBNull(0) && reader.GetString(0).Trim() is { Length: > 0 } title)
                        titles.Add(title);
                }
            }

            return await LoadFavoritePostsAsync(titles, token);
        }, TimeSpan.FromSeconds(20));

    private async Task<FavoritePost[]> LoadFavoritePostsAsync(IEnumerable<string> titles, CancellationToken token)
    {
        var posts = new ConcurrentBag<FavoritePost>();
        var failures = 0;
        await Parallel.ForEachAsync(titles.DistinctBy(NormalizeTitle), new ParallelOptions
        {
            CancellationToken = token,
            MaxDegreeOfParallelism = 6
        }, async (title, cancellation) =>
        {
            try
            {
                var matches = await steam.SearchAsync(title, cancellation);
                var key = NormalizeTitle(title);
                var game = matches.FirstOrDefault(match => NormalizeTitle(match.Name) == key);
                if (game is null) return;

                var news = await steam.GetNewsAsync(game.AppId, cancellation);
                if (news.Length > 0)
                {
                    var post = news[0];
                    posts.Add(new FavoritePost(game.AppId, title, post.Title, post.Url, post.PublishedAt));
                }
            }
            catch (Exception error) when (error is HttpRequestException or JsonException)
            {
                Interlocked.Increment(ref failures);
            }
        });

        if (posts.IsEmpty && failures > 0)
            throw new HttpRequestException("Steam did not return any favorite game news.");

        return posts.OrderByDescending(post => post.PublishedAt)
            .ThenBy(post => post.GameName, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(post => post.AppId)
            .ToArray();
    }

    private static string NormalizeTitle(string title) =>
        string.Concat(title.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    public Task GetNewsAsync(HttpListenerContext context)
    {
        if (!uint.TryParse(context.Request.QueryString["appid"], out uint appId) || appId == 0)
            return ResponseWriter.SendAsync(context.Response, "Укажите действительный Steam AppID.", HttpStatusCode.BadRequest);

        return SendResultsAsync(context.Response, token => steam.GetNewsAsync(appId, token));
    }

    private static async Task SendResultsAsync<T>(HttpListenerResponse response, Func<CancellationToken, Task<T[]>> load,
        TimeSpan? requestTimeout = null)
    {
        using var timeout = new CancellationTokenSource(requestTimeout ?? TimeSpan.FromSeconds(8));
        T[] results;
        try
        {
            results = await load(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            await ResponseWriter.SendAsync(response, "Steam не ответил вовремя.", HttpStatusCode.GatewayTimeout);
            return;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException)
        {
            await ResponseWriter.SendAsync(response, "Не удалось получить данные из Steam.", HttpStatusCode.BadGateway);
            return;
        }

        await ResponseWriter.SendAsync(response, JsonSerializer.Serialize(new { results }, JsonSerializerOptions.Web),
            HttpStatusCode.OK, "application/json; charset=utf-8");
    }

    private sealed record FavoritePost(uint AppId, string GameName, string Title, string Url, long PublishedAt);
}

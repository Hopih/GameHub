using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using GameHub.Orm;
using GameHub.Server.Models;

namespace GameHub.Server.Controllers;

public sealed class FavoritesController(PgDb database)
{
    private const int MaxGameJsonBytes = 16_384;

    public async Task ListAsync(HttpListenerContext context, Guid userId, ClaimsIdentity identity)
    {
        var cards = await Favorites.Where(row => row.UserId == userId)
            .OrderByDescending(row => row.AddedAt)
            .ThenBy(row => row.GameId)
            .SelectAsync(row => row.GameJson);
        var games = cards.Select(card => JsonSerializer.Deserialize<JsonElement>(card)).ToArray();

        await ResponseWriter.SendAsync(
            context.Response, JsonSerializer.Serialize(games, JsonSerializerOptions.Web),
            HttpStatusCode.OK, "application/json; charset=utf-8");
    }

    public async Task SaveAsync(HttpListenerContext context, Guid userId, ClaimsIdentity identity)
    {
        FavoriteGame? game = null;
        var buffer = new byte[MaxGameJsonBytes + 1];
        var bytesRead = await context.Request.InputStream.ReadAtLeastAsync(buffer, buffer.Length, false);
        if (bytesRead <= MaxGameJsonBytes)
        {
            try
            {
                game = JsonSerializer.Deserialize<FavoriteGame>(buffer.AsSpan(0, bytesRead), JsonSerializerOptions.Web);
            }
            catch (JsonException)
            {
                // Неподходящее тело запроса обрабатывается как 400 ниже.
            }
        }

        if (game is null || game.Id <= 0 || string.IsNullOrWhiteSpace(game.Name))
        {
            await ResponseWriter.SendAsync(
                context.Response, "Укажите игру из каталога", HttpStatusCode.BadRequest);
            return;
        }

        // На карточках используются только жанры с названием и RAWG slug.
        game = game with
        {
            Genres = game.Genres?.OfType<FavoriteGenre>()
                .Where(genre => !string.IsNullOrWhiteSpace(genre.Slug) && !string.IsNullOrWhiteSpace(genre.Name))
                .ToArray() ?? []
        };

        await Favorites.UpsertAsync(new UserFavorite
        {
            UserId = userId,
            GameId = game.Id,
            GameJson = JsonSerializer.Serialize(game, JsonSerializerOptions.Web)
        });
        SendNoContent(context.Response);
    }

    public async Task DeleteAsync(HttpListenerContext context, Guid userId, ClaimsIdentity identity)
    {
        if (!int.TryParse(context.Request.QueryString["id"], out var gameId) || gameId <= 0)
        {
            await ResponseWriter.SendAsync(
                context.Response, "Укажите ID игры", HttpStatusCode.BadRequest);
            return;
        }

        await Favorites.DeleteAsync((userId, gameId));
        SendNoContent(context.Response);
    }

    public async Task ClearAsync(HttpListenerContext context, Guid userId, ClaimsIdentity identity)
    {
        await Favorites.Where(row => row.UserId == userId).DeleteAsync();
        SendNoContent(context.Response);
    }

    private PgTable<UserFavorite, (Guid, int)> Favorites => database.Table<UserFavorite, (Guid, int)>();

    private static void SendNoContent(HttpListenerResponse response)
    {
        response.StatusCode = (int)HttpStatusCode.NoContent;
        response.Close();
    }

    private sealed record FavoriteGame(
        int Id,
        string? Name,
        string? Slug,
        [property: JsonPropertyName("background_image")] string? BackgroundImage,
        int? Metacritic,
        string? Released,
        int? Added,
        FavoriteGenre?[]? Genres);

    private sealed record FavoriteGenre(string? Slug, string? Name);
}

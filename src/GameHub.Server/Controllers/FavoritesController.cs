using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using GameHub.Orm;
using Npgsql;
using NpgsqlTypes;

namespace GameHub.Server.Controllers;

public sealed class FavoritesController(PgDb database)
{
    private const int MaxGameJsonBytes = 16_384;

    public async Task ListAsync(HttpListenerContext context, Guid userId, ClaimsIdentity identity)
    {
        var games = await database.QueryAsync(
            """
            SELECT game FROM public.user_favorites
            WHERE user_id = $1 ORDER BY added_at DESC, rawg_game_id;
            """,
            static reader => JsonSerializer.Deserialize<JsonElement>(reader.GetString(0)),
            parameters: new NpgsqlParameter<Guid> { TypedValue = userId });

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

        await database.ExecuteAsync(
            """
            INSERT INTO public.user_favorites (user_id, rawg_game_id, game)
            VALUES ($1, $2, $3)
            ON CONFLICT (user_id, rawg_game_id) DO UPDATE SET game = excluded.game;
            """,
            parameters:
            [
                new NpgsqlParameter<Guid> { TypedValue = userId },
                new NpgsqlParameter<int> { TypedValue = game.Id },
                new NpgsqlParameter<string>
                {
                    NpgsqlDbType = NpgsqlDbType.Jsonb,
                    TypedValue = JsonSerializer.Serialize(game, JsonSerializerOptions.Web)
                }
            ]);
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

        await database.ExecuteAsync(
            "DELETE FROM public.user_favorites WHERE user_id = $1 AND rawg_game_id = $2;",
            parameters:
            [
                new NpgsqlParameter<Guid> { TypedValue = userId },
                new NpgsqlParameter<int> { TypedValue = gameId }
            ]);
        SendNoContent(context.Response);
    }

    public async Task ClearAsync(HttpListenerContext context, Guid userId, ClaimsIdentity identity)
    {
        await database.ExecuteAsync(
            "DELETE FROM public.user_favorites WHERE user_id = $1;",
            parameters: new NpgsqlParameter<Guid> { TypedValue = userId });
        SendNoContent(context.Response);
    }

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

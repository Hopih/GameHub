using System.Net;
using System.Security.Claims;
using System.Text.Json;
using GameHub.Server.Infrastructure;
using GameHub.Server.Redis;
using Npgsql;

namespace GameHub.Server.Controllers;

public sealed class RecommendationsController(SemanticRecommendations recommendations, Database database, RecommendationCache cache)
{
    public async Task PersonalAsync(HttpListenerContext context, Guid userId, ClaimsIdentity identity)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var favorites = new List<(int Id, JsonElement Game)>();
        bool enabled;
        await using (var connection = await database.OpenConnectionAsync(timeout.Token))
        {
            // При включённой настройке LEFT JOIN вернёт строку даже с пустым избранным.
            await using var command = new NpgsqlCommand("""
                SELECT f.rawg_game_id, f.game
                FROM public.user_recommendation_settings s
                LEFT JOIN public.user_favorites f USING (user_id)
                WHERE s.user_id = @userId AND s.by_personal AND NOT s.by_description
                ORDER BY f.added_at DESC, f.rawg_game_id;
                """, connection);
            command.Parameters.AddWithValue("userId", userId);

            await using var reader = await command.ExecuteReaderAsync(timeout.Token);
            enabled = await reader.ReadAsync(timeout.Token);
            if (enabled && !reader.IsDBNull(0))
            {
                do
                {
                    favorites.Add((reader.GetInt32(0), JsonSerializer.Deserialize<JsonElement>(reader.GetString(1))));
                } while (await reader.ReadAsync(timeout.Token));
            }
        }

        JsonElement[] results;
        try
        {
            results = favorites.Count == 0 ? [] : await cache.GetOrCreateAsync("personal",
                new { userId, games = favorites.Select(f => new { f.Id, f.Game }) },
                () => recommendations.FindForFavoritesAsync(favorites, timeout.Token), timeout.Token);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException)
        {
            Console.Error.WriteLine($"Рекомендации по избранному недоступны ({error.GetType().Name}).");
            await ResponseWriter.SendAsync(context.Response, "Не удалось загрузить рекомендации по избранному.",
                HttpStatusCode.ServiceUnavailable);
            return;
        }

        var result = new { enabled, hasFavorites = favorites.Count > 0, results };
        await ResponseWriter.SendAsync(context.Response, JsonSerializer.Serialize(result, JsonSerializerOptions.Web),
            HttpStatusCode.OK, "application/json; charset=utf-8");
    }

    public async Task SearchAsync(HttpListenerContext context)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        if (context.Request.ContentLength64 is < 0 or > 8192)
        {
            await ResponseWriter.SendAsync(context.Response, "Слишком большой запрос.", HttpStatusCode.RequestEntityTooLarge);
            return;
        }

        string description;
        string[] tags;
        try
        {
            var request = await JsonSerializer.DeserializeAsync<SearchRequest>(
                context.Request.InputStream, JsonSerializerOptions.Web, timeout.Token);
            description = request?.Description?.Trim() ?? "";
            tags = request?.Tags?.Select(tag => tag?.Trim() ?? "").ToArray() ?? [];
        }
        catch (JsonException)
        {
            await ResponseWriter.SendAsync(context.Response, "Ожидается JSON с описанием игры или списком тегов.", HttpStatusCode.BadRequest);
            return;
        }

        if (description.Length > 1000 || tags.Length > 6 || tags.Any(tag => tag.Length is 0 or > 100)
            || description.Length == 0 && tags.Length == 0)
        {
            await ResponseWriter.SendAsync(context.Response, "Введите описание до 1000 символов или до 6 тегов по 100 символов.", HttpStatusCode.BadRequest);
            return;
        }

        SemanticRecommendations.RecommendationResult result;
        try
        {
            tags = tags.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            result = await cache.GetOrCreateAsync("search", new { description, tags },
                () => recommendations.FindAsync(description, tags, timeout.Token), timeout.Token);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidDataException)
        {
            Console.Error.WriteLine($"Сервис рекомендаций недоступен ({error.GetType().Name}).");
            await ResponseWriter.SendAsync(
                context.Response, "Поиск игр временно недоступен. Попробуй ещё раз.", HttpStatusCode.ServiceUnavailable);
            return;
        }

        await ResponseWriter.SendAsync(context.Response, JsonSerializer.Serialize(result, JsonSerializerOptions.Web),
            HttpStatusCode.OK, "application/json; charset=utf-8");
    }

    private sealed record SearchRequest(string? Description, string?[]? Tags);
}

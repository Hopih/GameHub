using System.Net;
using System.Security.Claims;
using System.Text.Json;
using GameHub.Orm;
using GameHub.Server.Infrastructure;
using GameHub.Server.Redis;
using GameHub.Server.Models;

namespace GameHub.Server.Controllers;

public sealed class RecommendationsController(SemanticRecommendations recommendations, PgDb database, RecommendationCache cache)
{
    public async Task PersonalAsync(HttpListenerContext context, Guid userId, ClaimsIdentity identity)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        // При включённой настройке LEFT JOIN вернёт строку даже с пустым избранным.
        var sortedFavorites = database.Table<UserFavorite, (Guid, int)>().Query()
            .OrderByDescending(row => row.AddedAt)
            .ThenBy(row => row.GameId);
        var rows = await database.Table<UserRecommendationSettings, Guid>()
            .Where(settings => settings.UserId == userId && settings.ByPersonal && !settings.ByDescription)
            .LeftJoinAsync(sortedFavorites, settings => settings.UserId, favorite => favorite.UserId, timeout.Token);
        var enabled = rows.Count != 0;
        var favorites = rows.Select(row => row.Right).OfType<UserFavorite>()
            .Select(favorite => (Id: favorite.GameId, Game: JsonSerializer.Deserialize<JsonElement>(favorite.GameJson)))
            .ToArray();

        JsonElement[] results;
        try
        {
            results = favorites.Length == 0 ? [] : await cache.GetOrCreateAsync("personal",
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

        var result = new { enabled, hasFavorites = favorites.Length > 0, results };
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

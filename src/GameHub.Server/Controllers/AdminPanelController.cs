using System.Net;
using System.Text.Json;
using GameHub.Server.Infrastructure;

namespace GameHub.Server.Controllers;

internal sealed class AdminPanelController
{
    private const int PageSize = 40;

    private GameSearchIndex _index;
    private EmbeddingClient _embeddings;
    public AdminPanelController(GameSearchIndex index , EmbeddingClient embeddingClient)
    {
        _index = index;
        _embeddings = embeddingClient;
    }
    
    public async Task GetGamesAsync(HttpListenerContext context)
    {
        var pageParameter = context.Request.QueryString["page"] ?? "1";
        if (!int.TryParse(pageParameter, out var page) || page < 1)
        {
            await ResponseWriter.SendAsync(context.Response,
                "Параметр page должен быть целым числом больше нуля.", HttpStatusCode.BadRequest);
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        var version = await _embeddings.GetModelVersionAsync(token);
        var collection = GameSearchIndex.Alias(version);

        JsonElement result;
        JsonElement? offset = null;
        var currentPage = 0;
        do
        {
            result = await _index.GetAllAsync(collection, PageSize, token, offset);
            offset = result.TryGetProperty("next_page_offset", out var nextOffset)
                     && nextOffset.ValueKind != JsonValueKind.Null ? nextOffset : null;
            currentPage++;
        } while (currentPage < page && offset.HasValue);

        IEnumerable<JsonElement> points = currentPage == page ? result.GetProperty("points").EnumerateArray() : [];
        var results = points.Select(point =>
        {
            var payload = point.GetProperty("payload");
            var game = payload.GetProperty("game");

            return new
            {
                id = game.GetProperty("id").GetInt32(),
                name = game.GetProperty("name").GetString(),
                tagSlugs = payload.TryGetProperty("tag_slugs", out var tags)
                    ? tags.Deserialize<string[]>() ?? Array.Empty<string>()
                    : Array.Empty<string>()
            };
        }).ToArray();

        await ResponseWriter.SendAsync(context.Response,
            JsonSerializer.Serialize(new { results, page, hasNext = offset.HasValue }),
            HttpStatusCode.OK, "application/json; charset=utf-8");
    }
    
}

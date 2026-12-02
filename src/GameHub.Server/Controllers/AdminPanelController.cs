using System.Net;
using System.Text.Json;
using GameHub.Server.Infrastructure;

namespace GameHub.Server.Controllers;

internal sealed class AdminPanelController
{
    private GameSearchIndex _index;
    private EmbeddingClient _embeddings;
    private int _page = 1;
    
    public AdminPanelController(GameSearchIndex index , EmbeddingClient embeddingClient)
    {
        _index = index;
        _embeddings = embeddingClient;
    }
    
    public async Task GetGamesAsync(HttpListenerContext context)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        var version = await _embeddings.GetModelVersionAsync(token);
        var collection = GameSearchIndex.Alias(version);
        var result = await _index.GetAllAsync(collection, limit: 40, token: token);
        var results = result.GetProperty("points").EnumerateArray().Select(point =>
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

        var hasNext = result.TryGetProperty("next_page_offset", out var offset)
                      && offset.ValueKind != JsonValueKind.Null;
        
        await ResponseWriter.SendAsync(context.Response, JsonSerializer.Serialize(new { results, _page, hasNext }), HttpStatusCode.OK);
    }
    
}
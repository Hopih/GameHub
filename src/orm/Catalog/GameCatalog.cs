using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameHub.Orm.Catalog;

public sealed class GameCatalog(PgDb db)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Guid CatalogNamespace = new("d99913f7-1056-47e1-a511-2d46ddd175da");

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default) =>
        db.ApplySchemaAsync("GameHub.Orm.Catalog.Schema", cancellationToken);

    public async Task ImportAsync(Stream json, CancellationToken cancellationToken = default)
    {
        var catalog = await JsonSerializer.DeserializeAsync<CatalogFile>(json, JsonOptions, cancellationToken);
        if (catalog?.Tags is null || catalog.Games is null)
            throw new InvalidDataException("A catalog must contain the tags and games arrays.");

        var tags = new Dictionary<string, Tag>(StringComparer.Ordinal);
        foreach (var tag in catalog.Tags)
        {
            if (tag is null || string.IsNullOrWhiteSpace(tag.Id) || string.IsNullOrWhiteSpace(tag.Name) || tag.Description is null)
                throw new InvalidDataException("A tag must have an ID, a name, and a description.");

            var entity = new Tag { Id = tag.Id, Name = tag.Name, Description = tag.Description };
            if (!tags.TryAdd(tag.Id, entity))
                throw new InvalidDataException($"Duplicate tag ID '{tag.Id}'.");
        }

        var games = new Dictionary<Guid, (Game Game, string[] TagIds)>();
        foreach (var entry in catalog.Games)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Title) || entry.Description is null || entry.TagIds is null)
                throw new InvalidDataException("A game must have a title, a description, and a tags array.");

            var id = entry.Id ?? CreateGameId(entry.Title);
            foreach (var tagId in entry.TagIds)
            {
                if (tagId is null || !tags.ContainsKey(tagId))
                    throw new InvalidDataException($"Unknown tag '{tagId}' for game '{entry.Title}'.");
            }

            var game = new Game { Id = id, Title = entry.Title, Description = entry.Description };
            var tagIds = entry.TagIds.Distinct(StringComparer.Ordinal).ToArray();
            if (id == Guid.Empty || !games.TryAdd(id, (game, tagIds)))
                throw new InvalidDataException($"Empty or duplicate ID for game '{entry.Title}'.");
        }

        await db.InTransactionAsync(async (session, token) =>
        {
            var tagTable = session.Table<Tag, string>();
            var gameTable = session.Table<Game, Guid>();
            var linkTable = session.Table<GameTag, (Guid, string)>();

            foreach (var tag in tags.Values.OrderBy(tag => tag.Id, StringComparer.Ordinal))
                await tagTable.UpsertAsync(tag, token);

            foreach (var (game, tagIds) in games.Values.OrderBy(entry => entry.Game.Id))
            {
                await gameTable.UpsertAsync(game, token);
                await linkTable.Where(link => link.GameId == game.Id).DeleteAsync(token);
                await linkTable.InsertManyAsync(
                    tagIds.Select(tagId => new GameTag { GameId = game.Id, TagId = tagId }), token);
            }
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<Game>> FindByTagAsync(string tagId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tagId);

        var links = db.Table<GameTag, (Guid, string)>().Where(link => link.TagId == tagId);
        var rows = await db.Table<Game, Guid>().Query()
            .OrderBy(game => game.Title)
            .ThenBy(game => game.Id)
            .InnerJoinAsync(links, game => game.Id, link => link.GameId, cancellationToken);
        return rows.Select(row => row.Left).ToArray();
    }

    private static Guid CreateGameId(string title)
    {
        var normalizedTitle = string.Join(' ', title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToUpperInvariant();

        // UUID v5 keeps IDs stable when importing legacy files without IDs.
        var input = new byte[16 + Encoding.UTF8.GetByteCount(normalizedTitle)];
        CatalogNamespace.TryWriteBytes(input, bigEndian: true, out _);
        Encoding.UTF8.GetBytes(normalizedTitle, input.AsSpan(16));
        var hash = SHA1.HashData(input);
        hash[6] = (byte)((hash[6] & 0x0f) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }

    private sealed record CatalogFile(CatalogTag?[]? Tags, CatalogGame?[]? Games);

    private sealed record CatalogTag(string? Id, string? Name, string? Description);

    private sealed record CatalogGame(
        Guid? Id,
        string? Title,
        string? Description,
        [property: JsonPropertyName("tags")] string[]? TagIds);
}

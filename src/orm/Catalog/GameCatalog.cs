using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace GameHub.Orm.Catalog;

public sealed class GameCatalog(PgDb db)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Guid CatalogNamespace = new("d99913f7-1056-47e1-a511-2d46ddd175da");

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        await using var schema = typeof(GameCatalog).Assembly.GetManifestResourceStream("GameHub.Orm.Catalog.Schema")
            ?? throw new InvalidOperationException("The catalog schema was not embedded.");
        using var reader = new StreamReader(schema);
        var sql = await reader.ReadToEndAsync(cancellationToken);
        await db.InTransactionAsync((session, token) => session.ExecuteAsync(sql, token), cancellationToken);
    }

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

            foreach (var tag in tags.Values.OrderBy(tag => tag.Id, StringComparer.Ordinal))
                await tagTable.UpsertAsync(tag, token);

            foreach (var (game, tagIds) in games.Values.OrderBy(entry => entry.Game.Id))
            {
                await gameTable.UpsertAsync(game, token);
                await session.ExecuteAsync(
                    "DELETE FROM public.game_tags WHERE game_id = $1",
                    token,
                    new NpgsqlParameter<Guid> { TypedValue = game.Id });

                if (tagIds.Length != 0)
                {
                    await session.ExecuteAsync(
                        "INSERT INTO public.game_tags (game_id, tag_id) SELECT $1, unnest($2::text[])",
                        token,
                        new NpgsqlParameter<Guid> { TypedValue = game.Id },
                        new NpgsqlParameter<string[]> { TypedValue = tagIds });
                }
            }
        }, cancellationToken);
    }

    public Task<IReadOnlyList<Game>> FindByTagAsync(string tagId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tagId);

        return db.Table<Game, Guid>().QueryAsync(
            """
            SELECT g.id, g.title, g.description
            FROM public.game_tags AS gt
            JOIN public.games AS g ON g.id = gt.game_id
            WHERE gt.tag_id = $1
            ORDER BY g.title, g.id
            """,
            cancellationToken,
            new NpgsqlParameter<string> { TypedValue = tagId });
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

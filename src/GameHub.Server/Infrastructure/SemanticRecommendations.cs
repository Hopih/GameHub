using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameHub.Server.Infrastructure;

public sealed class SemanticRecommendations
{
    private const int GameLimit = 12;
    private const int FavoriteSeedLimit = 8;
    private const int FavoriteGenreLimit = 5;
    private const int RawgPageSize = 40;
    private const int RawgPageLimit = 3;

    private readonly RawgClient _rawgClient;
    private readonly EmbeddingClient _embeddings;
    private readonly GameSearchIndex _games;
    private readonly GameReranker? _reranker;
    private readonly RecommendationTagResolver _tagResolver;

    public SemanticRecommendations(HttpClient httpClient, RawgClient rawgClient, Uri embeddingsUrl, Uri qdrantUrl, Uri? rerankerUrl = null)
    {
        _rawgClient = rawgClient;
        _embeddings = new EmbeddingClient(httpClient, embeddingsUrl);
        _games = new GameSearchIndex(httpClient, qdrantUrl);
        _reranker = rerankerUrl is null ? null : new GameReranker(httpClient, rerankerUrl, rawgClient, _games);
        _tagResolver = new RecommendationTagResolver(httpClient, _embeddings, qdrantUrl);
    }

    public async Task<JsonElement[]> FindForFavoritesAsync(IReadOnlyList<(int Id, JsonElement Game)> favorites,
        CancellationToken cancellationToken)
    {
        if (favorites.Count == 0)
            return [];

        // Контроллер передаёт игры от новых отметок к старым. Для поиска берём последние восемь.
        var seeds = favorites.Take(FavoriteSeedLimit).ToArray();
        var seedIds = seeds.Select(game => game.Id).ToArray();
        // Из выдачи исключаем всё избранное, включая игры за пределами восьми последних.
        var excludedIds = favorites.Select(game => game.Id).ToHashSet();
        using (var lookup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            // Если индекс долго отвечает, оставляем время на поиск по жанрам в RAWG.
            lookup.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var version = await _embeddings.GetModelVersionAsync(lookup.Token);
                var indexed = await _games.FindSimilarAsync(version, seedIds, excludedIds.ToArray(), GameLimit, lookup.Token);
                if (indexed.Length > 0)
                    return indexed;
            }
            catch (Exception error) when (error is HttpRequestException or JsonException or InvalidDataException
                || error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                Console.Error.WriteLine($"Поиск по индексу избранного недоступен ({error.GetType().Name}). Используем каталог RAWG.");
            }
        }

        var genres = seeds.ToDictionary(seed => seed.Id, seed => ReadGenreSlugs(seed.Game));
        // Если в сохранённой карточке нет жанров, загружаем их из RAWG по ID игры.
        var missing = seedIds.Where(id => genres[id].Count == 0).ToArray();
        if (missing.Length > 0)
        {
            var json = await _rawgClient.GetGamesAsync(pageSize: missing.Length, ids: missing, cancellationToken: cancellationToken);
            var data = JsonSerializer.Deserialize<JsonElement>(json);
            foreach (var game in data.GetProperty("results").EnumerateArray())
            {
                var id = game.GetProperty("id").GetInt32();
                if (missing.Contains(id))
                    genres[id] = ReadGenreSlugs(game);
            }
        }

        var topGenres = genres.Values.SelectMany(slugs => slugs).GroupBy(slug => slug)
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal)
            .Take(FavoriteGenreLimit).Select(group => group.Key);
        var pages = await Task.WhenAll(topGenres.Select(async genre =>
        {
            var json = await _rawgClient.GetGamesAsync(pageSize: RawgPageSize, genre: genre, cancellationToken: cancellationToken);
            return JsonSerializer.Deserialize<JsonElement>(json).GetProperty("results").EnumerateArray().ToArray();
        }));

        return pages.SelectMany(page => page)
            // Набор уже содержит избранное. Add также отсекает повторы между страницами жанров.
            .Where(game => excludedIds.Add(game.GetProperty("id").GetInt32()))
            .Select(game =>
            {
                var slugs = ReadGenreSlugs(game);
                // Берём лучшее совпадение с одной из избранных игр по доле общих жанров.
                var score = genres.Values.Max(seed =>
                {
                    var overlap = seed.Count(slugs.Contains);
                    return (double)overlap / Math.Max(1, seed.Count + slugs.Count - overlap);
                });
                return (Game: game, Score: score);
            })
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => candidate.Game.GetProperty("added").GetInt32())
            .ThenBy(candidate => candidate.Game.GetProperty("id").GetInt32())
            .Take(GameLimit)
            .Select(candidate => candidate.Game).ToArray();
    }

    private static HashSet<string> ReadGenreSlugs(JsonElement game) =>
        game.ValueKind == JsonValueKind.Object && game.TryGetProperty("genres", out var genres) && genres.ValueKind == JsonValueKind.Array
            ? genres.EnumerateArray().Where(genre => genre.ValueKind == JsonValueKind.Object
                    && genre.TryGetProperty("slug", out var slug) && slug.ValueKind == JsonValueKind.String)
                .Select(genre => genre.GetProperty("slug").GetString()!).Where(slug => !string.IsNullOrWhiteSpace(slug))
                .ToHashSet(StringComparer.Ordinal)
            : [];

    public async Task<RecommendationResult> FindAsync(string description, string[] terms, CancellationToken cancellationToken)
    {
        if (terms.Length == 0)
            return await FindAsync(description, cancellationToken);

        var (tags, unresolved, version) = await _tagResolver.ResolveAsync(terms, cancellationToken);
        var names = tags.Select(tag => tag.Name).ToArray();
        if (unresolved.Length > 0)
            return new RecommendationResult(names, [], unresolved);

        var rerank = description.Length > 0 && _reranker is not null;
        var limit = rerank ? GameReranker.CandidateLimit : GameLimit;
        IndexedGame[]? candidates = null;
        string? rankingCacheVersion = null;
        try
        {
            version ??= await _embeddings.GetModelVersionAsync(cancellationToken);
            if (tags.All(tag => tag.IsGenre)
                || await _games.FindGamesWithoutTagsAsync(GameSearchIndex.Alias(version), 1, cancellationToken) is { Length: 0 })
            {
                var vector = description.Length > 0
                    ? (await _embeddings.EmbedAsync([$"query: {description}"], cancellationToken))[0]
                    : null;
                candidates = await _games.SearchAsync(version, vector, limit, rerank, cancellationToken,
                    tags.Select(tag => new GameTagFilter(tag.Slug, tag.IsGenre)).ToArray());
                rankingCacheVersion = version;
            }
        }
        catch (Exception error) when (error is HttpRequestException or InvalidDataException)
        {
            Console.Error.WriteLine($"Поиск по индексу тегов недоступен ({error.GetType().Name}). Используем каталог RAWG.");
        }

        candidates ??= await FindRawgGamesByTagsAsync(tags, limit, rerank, cancellationToken);
        if (rerank)
            candidates = await _reranker!.RankAsync(description, rankingCacheVersion, candidates, cancellationToken);
        return new RecommendationResult(names, candidates.Take(GameLimit).Select(candidate => candidate.Game).ToArray());
    }

    private async Task<IndexedGame[]> FindRawgGamesByTagsAsync(RecommendationTag[] tags, int limit, bool includeRankingText,
        CancellationToken cancellationToken)
    {
        var tagSlugs = string.Join(',', tags.Where(tag => !tag.IsGenre).Select(tag => tag.Slug));
        var genreSlugs = string.Join(',', tags.Where(tag => tag.IsGenre).Select(tag => tag.Slug));
        var results = new List<IndexedGame>(limit);
        var ids = new HashSet<int>();
        for (var page = 1; page <= RawgPageLimit && results.Count < limit; page++)
        {
            var json = await _rawgClient.GetGamesAsync(page, RawgPageSize, tag: tagSlugs, genre: genreSlugs,
                cancellationToken: cancellationToken);
            var data = JsonSerializer.Deserialize<JsonElement>(json);
            foreach (var game in data.GetProperty("results").EnumerateArray())
            {
                var id = game.GetProperty("id").GetInt32();
                // RAWG can return games matching only part of a comma-separated filter.
                if (!tags.All(tag => MatchesTag(game, tag)) || !ids.Add(id))
                    continue;
                var text = includeRankingText
                    ? GameRankingText.Create(game, game.GetProperty("name").GetString() ?? "", GameRankingText.ReadDescription(game))
                    : null;
                results.Add(new IndexedGame(id, game, text));
                if (results.Count == limit)
                    break;
            }

            if (!data.TryGetProperty("next", out var next) || next.ValueKind != JsonValueKind.String)
                break;
        }
        return results.ToArray();
    }

    public async Task<RecommendationResult> FindAsync(string description, CancellationToken cancellationToken)
    {
        var modelVersion = await _embeddings.GetModelVersionAsync(cancellationToken);
        var queryVector = (await _embeddings.EmbedAsync([$"query: {description}"], cancellationToken))[0];
        var candidateLimit = _reranker is null ? GameLimit : GameReranker.CandidateLimit;
        var indexed = await _games.SearchAsync(modelVersion, queryVector, candidateLimit, _reranker is not null, cancellationToken);
        if (indexed.Length > 0)
        {
            if (_reranker is not null)
                indexed = await _reranker.RankAsync(description, modelVersion, indexed, cancellationToken);
            return new RecommendationResult([], indexed.Take(GameLimit).Select(candidate => candidate.Game).ToArray());
        }

        var (matches, related) = await _tagResolver.MatchDescriptionAsync(description, modelVersion, queryVector, cancellationToken);
        var pages = await Task.WhenAll(matches.Select(match => FindGamesAsync(match.Tag, cancellationToken)));
        var ranked = pages.SelectMany(page => page)
            .DistinctBy(game => game.GetProperty("id").GetInt32())
            .Select(game => new
            {
                Game = game,
                Tags = matches.Where(match => MatchesTag(game, match.Tag)).ToArray()
            })
            .Where(candidate => candidate.Tags.Length > 0)
            .OrderByDescending(candidate => candidate.Tags.Any(match => match.Preferred))
            .ThenByDescending(candidate => candidate.Tags.Sum(match => match.Weight))
            .ThenByDescending(candidate => related.Where(match => MatchesTag(candidate.Game, match.Tag))
                .Sum(match => match.Weight))
            .ThenByDescending(candidate => candidate.Game.GetProperty("added").GetInt32())
            .Take(GameLimit)
            .ToArray();

        return new RecommendationResult(
            matches.Where(match => ranked.Any(candidate => candidate.Tags.Contains(match)))
                .Select(match => match.Tag.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            ranked.Select(candidate => candidate.Game).ToArray());
    }

    private async Task<JsonElement[]> FindGamesAsync(RecommendationTag tag, CancellationToken cancellationToken)
    {
        var json = await _rawgClient.GetGamesAsync(
            pageSize: GameLimit * 2,
            tag: tag.IsGenre ? null : tag.Slug,
            genre: tag.IsGenre ? tag.Slug : null,
            cancellationToken: cancellationToken);
        return JsonSerializer.Deserialize<JsonElement>(json).GetProperty("results").EnumerateArray().ToArray();
    }

    private static bool MatchesTag(JsonElement game, RecommendationTag tag) =>
        game.TryGetProperty(tag.IsGenre ? "genres" : "tags", out var taxonomy)
        && taxonomy.ValueKind == JsonValueKind.Array
        && taxonomy.EnumerateArray().Any(item => item.GetProperty("slug").GetString() == tag.Slug);

    public sealed record RecommendationResult(string[] Tags, JsonElement[] Results,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UnresolvedTag[]? UnresolvedTags = null);
}

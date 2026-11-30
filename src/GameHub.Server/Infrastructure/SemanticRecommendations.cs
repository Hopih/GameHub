using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace GameHub.Server.Infrastructure;

public sealed class SemanticRecommendations
{
    private const int PointBatchSize = 128;
    private const int TagLimit = 3;
    private const int TagSearchLimit = 8;
    private const int GameLimit = 12;
    private const int FavoriteSeedLimit = 8;
    private const int FavoriteGenreLimit = 5;
    private const int RawgPageSize = 40;
    private const int RawgPageLimit = 3;
    private const double MinBestTagScore = 0.82;
    private const double MinTagScore = 0.80;
    private const double MaxTagScoreGap = 0.027;
    private const double MaxRelatedTagScoreGap = 0.065;
    private const double MinRawgTagScore = 0.85;
    private const double MinNamedRawgTagScore = 0.78;
    private const double MinExplicitTagScore = 0.82;
    private const double MinExplicitTagLead = 0.02;
    private static readonly Regex WordSeparator = new(@"[^\p{L}\p{N}]+", RegexOptions.CultureInvariant);

    private readonly HttpClient _httpClient;
    private readonly RawgClient _rawgClient;
    private readonly EmbeddingClient _embeddings;
    private readonly GameSearchIndex _games;
    private readonly GameReranker? _reranker;
    private readonly Uri _qdrantUrl;
    private readonly RecommendationTag[] _tags;
    private readonly RecommendationTag[] _rawgTags;
    private readonly RawgTag[] _rawgSource;
    private readonly Dictionary<string, RecommendationTag> _tagIds;
    private readonly ILookup<string, RecommendationTag> _tagNames;
    private readonly string _tagVersion;
    private readonly string _rawgTagVersion;
    private readonly SemaphoreSlim _indexLock = new(1);
    private readonly SemaphoreSlim _rawgIndexLock = new(1);

    public SemanticRecommendations(HttpClient httpClient, RawgClient rawgClient, Uri embeddingsUrl, Uri qdrantUrl, Uri? rerankerUrl = null)
    {
        _httpClient = httpClient;
        _rawgClient = rawgClient;
        _embeddings = new EmbeddingClient(httpClient, embeddingsUrl);
        _games = new GameSearchIndex(httpClient, qdrantUrl);
        _reranker = rerankerUrl is null ? null : new GameReranker(httpClient, rerankerUrl, rawgClient, _games);
        _qdrantUrl = qdrantUrl;
        var directory = Path.Combine(AppContext.BaseDirectory, "Infrastructure");
        var path = Path.Combine(directory, "RecommendationTags.json");
        _tags = JsonSerializer.Deserialize<RecommendationTag[]>(File.ReadAllBytes(path), JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Каталог тегов рекомендаций пуст.");
        _tagVersion = EmbeddingClient.VersionHash(JsonSerializer.Serialize(_tags));

        var rawgPath = Path.Combine(directory, "RawgRecommendationTags.json");
        var rawgTags = JsonSerializer.Deserialize<RawgTag[]>(File.ReadAllBytes(rawgPath), JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Каталог тегов RAWG пуст.");
        var curatedSlugs = _tags.Where(tag => !tag.IsGenre).Select(tag => tag.Slug)
            .ToHashSet(StringComparer.Ordinal);
        _rawgSource = rawgTags.Where(tag => !curatedSlugs.Contains(tag.Slug))
            .DistinctBy(tag => tag.Slug)
            .ToArray();
        _rawgTags = _rawgSource
            .Select(tag => new RecommendationTag(
                tag.Slug,
                tag.RussianName ?? tag.Name,
                tag.RussianName is null ? $"Video games featuring {tag.Name}." : $"Игры на тему «{tag.RussianName}». {tag.Name}.",
                false))
            .ToArray();
        _rawgTagVersion = EmbeddingClient.VersionHash(JsonSerializer.Serialize(_rawgTags));

        _tagIds = _tags.Concat(_rawgTags).DistinctBy(TagId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(TagId, StringComparer.OrdinalIgnoreCase);
        var names = _tagIds.Values.SelectMany(tag => new[] { (tag.Name, tag), (tag.Slug, tag) });
        var rawgNames = from source in rawgTags
            let tag = _tagIds.GetValueOrDefault($"tag:{source.Slug}")
            where tag is not null
            from name in new[] { source.Name, source.RussianName }.Concat(source.Aliases ?? [])
            where !string.IsNullOrWhiteSpace(name)
            select (name, tag);
        _tagNames = names.Concat(rawgNames).ToLookup(entry => NormalizeWords(entry.Item1), entry => entry.Item2);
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

        var explicitTags = terms.Select(FindExactTags).ToArray();
        var unknown = Enumerable.Range(0, terms.Length).Where(i => explicitTags[i].Length == 0).ToArray();
        string? version = null;
        if (unknown.Length > 0)
        {
            version = await _embeddings.GetModelVersionAsync(cancellationToken);
            var vectors = await _embeddings.EmbedAsync(unknown.Select(i => $"query: {terms[i]}").ToArray(), cancellationToken);
            var curatedCollection = $"gamehub_recommendation_tags_{version}_{_tagVersion}";
            var rawgCollection = $"gamehub_recommendation_rawg_tags_{version}_{_rawgTagVersion}";
            await EnsureIndexAsync(curatedCollection, vectors[0].Length, cancellationToken);
            var rawgReady = await GetPointCountAsync(rawgCollection, cancellationToken) == _rawgTags.Length;
            if (!rawgReady)
                _ = BuildRawgIndexAsync(rawgCollection, vectors[0].Length);

            for (var i = 0; i < unknown.Length; i++)
                explicitTags[unknown[i]] = await ResolveTagVectorAsync(
                    curatedCollection, rawgReady ? rawgCollection : null, vectors[i], cancellationToken);
        }

        var selected = new List<RecommendationTag>();
        var unresolved = new List<UnresolvedTag>();
        for (var i = 0; i < terms.Length; i++)
        {
            var matches = explicitTags[i];
            if (matches.Length == 1 && matches[0].Confident)
                selected.Add(matches[0].Tag);
            else
                unresolved.Add(new UnresolvedTag(terms[i], matches.Take(4)
                    .Select(match => new TagOption(TagId(match.Tag), match.Tag.Name, match.Tag.IsGenre)).ToArray()));
        }

        var tags = selected.DistinctBy(TagId).ToArray();
        var names = tags.Select(tag => tag.Name).ToArray();
        if (unresolved.Count > 0)
            return new RecommendationResult(names, [], unresolved.ToArray());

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

    private ExplicitTagMatch[] FindExactTags(string term)
    {
        if (_tagIds.TryGetValue(term, out var tagged))
            return [new ExplicitTagMatch(tagged, true)];

        var key = NormalizeWords(term);
        if (key.Length == 0)
            return [];

        var matches = _tagNames[key].DistinctBy(TagId).ToArray();
        return matches.Select(tag => new ExplicitTagMatch(tag, matches.Length == 1)).ToArray();
    }

    private async Task<ExplicitTagMatch[]> ResolveTagVectorAsync(string curated, string? rawg, float[] vector, CancellationToken token)
    {
        var curatedHits = FindTagsAsync(curated, _tags, vector, token);
        var hits = rawg is null ? await curatedHits : (await Task.WhenAll(
            curatedHits, FindTagsAsync(rawg, _rawgTags, vector, token))).SelectMany(matches => matches).ToArray();
        var ranked = hits.OrderByDescending(hit => hit.Score).DistinctBy(hit => TagId(hit.Tag)).ToArray();
        var best = ranked.FirstOrDefault();
        if (best is null)
            return [];
        if (best.Score >= MinExplicitTagScore
            && (ranked.Length == 1 || best.Score - ranked[1].Score >= MinExplicitTagLead))
            return [new ExplicitTagMatch(best.Tag, true)];

        var cutoff = Math.Max(MinNamedRawgTagScore, best.Score - MaxTagScoreGap);
        return ranked.Where(hit => hit.Score >= cutoff).Select(hit => new ExplicitTagMatch(hit.Tag, false)).ToArray();
    }

    private static string TagId(RecommendationTag tag) => $"{(tag.IsGenre ? "genre" : "tag")}:{tag.Slug}";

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

        var collection = $"gamehub_recommendation_tags_{modelVersion}_{_tagVersion}";
        var rawgCollection = $"gamehub_recommendation_rawg_tags_{modelVersion}_{_rawgTagVersion}";
        await EnsureIndexAsync(collection, queryVector.Length, cancellationToken);

        var hits = await FindTagsAsync(collection, _tags, queryVector, cancellationToken);
        var bestScore = hits.FirstOrDefault()?.Score ?? 0;
        TagMatch? rawgMatch = null;
        if (await GetPointCountAsync(rawgCollection, cancellationToken) == _rawgTags.Length)
        {
            rawgMatch = await FindRawgMatchAsync(rawgCollection, description, queryVector, bestScore, cancellationToken);
        }
        else
        {
            _ = BuildRawgIndexAsync(rawgCollection, queryVector.Length);
        }

        if (bestScore < MinBestTagScore && rawgMatch is null)
            return new RecommendationResult([], []);

        var cutoff = Math.Max(MinTagScore, bestScore - MaxTagScoreGap);
        var matches = bestScore < MinBestTagScore ? [] :
            hits.Where(hit => hit.Score >= cutoff).Take(TagLimit - (rawgMatch is null ? 0 : 1)).ToArray();
        var relatedCutoff = Math.Max(MinTagScore, bestScore - MaxRelatedTagScoreGap);
        var related = bestScore < MinBestTagScore ? [] :
            hits.Skip(matches.Length).Where(hit => hit.Score >= relatedCutoff).ToArray();
        if (rawgMatch is not null)
            matches = [rawgMatch, .. matches];
        var pages = await Task.WhenAll(matches.Select(match => FindGamesAsync(match.Tag, cancellationToken)));
        var ranked = pages.SelectMany(page => page)
            .DistinctBy(game => game.GetProperty("id").GetInt32())
            .Select(game => new
            {
                Game = game,
                Tags = matches.Where(match => MatchesTag(game, match.Tag)).ToArray()
            })
            .Where(candidate => candidate.Tags.Length > 0)
            .OrderByDescending(candidate => rawgMatch is not null && candidate.Tags.Contains(rawgMatch))
            .ThenByDescending(candidate => candidate.Tags.Sum(match => match.Score - MinTagScore))
            .ThenByDescending(candidate => related.Where(match => MatchesTag(candidate.Game, match.Tag))
                .Sum(match => match.Score - relatedCutoff))
            .ThenByDescending(candidate => candidate.Game.GetProperty("added").GetInt32())
            .Take(GameLimit)
            .ToArray();

        return new RecommendationResult(
            matches.Where(match => ranked.Any(candidate => candidate.Tags.Contains(match)))
                .Select(match => match.Tag.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            ranked.Select(candidate => candidate.Game).ToArray());
    }

    private async Task<TagMatch[]> FindTagsAsync(
        string collection, RecommendationTag[] tags, float[] queryVector, CancellationToken cancellationToken,
        int[]? ids = null)
    {
        using var response = await _httpClient.PostAsJsonAsync(
            CollectionUri(collection, "/points/query"),
            new
            {
                query = queryVector,
                limit = TagSearchLimit,
                with_payload = false,
                filter = ids is null ? null : new { must = new[] { new { has_id = ids } } }
            },
            cancellationToken);
        response.EnsureSuccessStatusCode();
        var search = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return search.GetProperty("result").GetProperty("points").EnumerateArray()
            .Select(hit => new TagMatch(tags[hit.GetProperty("id").GetInt32()], hit.GetProperty("score").GetDouble()))
            .ToArray();
    }

    private async Task<TagMatch?> FindRawgMatchAsync(
        string collection, string description, float[] vector, double curatedScore, CancellationToken cancellationToken)
    {
        var query = NormalizeWords(description);
        var namedIds = _rawgSource.Select((tag, id) => new { Tag = tag, Id = id })
            .Where(entry => NamesTag(query, entry.Tag))
            .Select(entry => entry.Id)
            .ToArray();
        if (namedIds.Length > 0)
        {
            var named = await FindTagsAsync(collection, _rawgTags, vector, cancellationToken, namedIds);
            var match = named.FirstOrDefault(hit => hit.Score >= MinNamedRawgTagScore);
            if (match is not null)
                return match;
        }

        if (curatedScore >= MinBestTagScore)
            return null;

        var hits = await FindTagsAsync(collection, _rawgTags, vector, cancellationToken);
        return hits.FirstOrDefault(hit => hit.Score >= MinRawgTagScore);
    }

    private static bool NamesTag(string query, RawgTag tag)
    {
        var name = NormalizeWords(tag.Name);
        var russian = NormalizeWords(tag.RussianName ?? "");
        return query == name || query == russian
            || name.Contains(' ') && ContainsPhrase(query, name)
            || russian.Contains(' ') && ContainsPhrase(query, russian)
            || tag.Aliases?.Any(alias => ContainsPhrase(query, NormalizeWords(alias))) == true;
    }

    private static string NormalizeWords(string text) =>
        WordSeparator.Replace(text.ToLowerInvariant().Replace('ё', 'е'), " ").Trim();

    private static bool ContainsPhrase(string text, string phrase) =>
        phrase.Length > 0 && $" {text} ".Contains($" {phrase} ", StringComparison.Ordinal);

    private async Task EnsureIndexAsync(string collection, int dimensions, CancellationToken cancellationToken)
    {
        if (await GetPointCountAsync(collection, cancellationToken) == _tags.Length)
            return;

        await _indexLock.WaitAsync(cancellationToken);
        try
        {
            await PopulateIndexAsync(collection, _tags, dimensions, cancellationToken);
        }
        finally
        {
            _indexLock.Release();
        }
    }

    private async Task BuildRawgIndexAsync(string collection, int dimensions)
    {
        if (!_rawgIndexLock.Wait(0))
            return;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await PopulateIndexAsync(collection, _rawgTags, dimensions, timeout.Token);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Не удалось построить расширенный индекс тегов RAWG. {error.Message}");
        }
        finally
        {
            _rawgIndexLock.Release();
        }
    }

    private async Task PopulateIndexAsync(
        string collection, RecommendationTag[] tags, int dimensions, CancellationToken cancellationToken)
    {
        var count = await GetPointCountAsync(collection, cancellationToken);
        if (count == tags.Length)
            return;

        if (count is null)
        {
            using var create = await _httpClient.PutAsJsonAsync(
                CollectionUri(collection),
                new { vectors = new { size = dimensions, distance = "Cosine" } },
                cancellationToken);
            if (!create.IsSuccessStatusCode && await GetPointCountAsync(collection, cancellationToken) is null)
                create.EnsureSuccessStatusCode();
        }

        var firstId = 0;
        foreach (var batch in tags.Chunk(PointBatchSize))
        {
            var vectors = new List<float[]>(batch.Length);
            foreach (var inputs in batch.Chunk(EmbeddingClient.BatchSize))
            {
                vectors.AddRange(await _embeddings.EmbedAsync(
                    inputs.Select(tag => $"passage: {tag.Name}. {tag.Description}").ToArray(), cancellationToken));
            }

            using var upsert = await _httpClient.PutAsJsonAsync(
                CollectionUri(collection, "/points?wait=true"),
                new
                {
                    points = batch.Select((tag, offset) => new
                    {
                        id = firstId + offset,
                        vector = vectors[offset],
                        payload = new { tag.Slug, tag.Name, tag.IsGenre }
                    }).ToArray()
                },
                cancellationToken);
            upsert.EnsureSuccessStatusCode();
            firstId += batch.Length;
        }
    }

    private async Task<int?> GetPointCountAsync(string collection, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(CollectionUri(collection), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        var data = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return data.GetProperty("result").GetProperty("points_count").GetInt32();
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

    private Uri CollectionUri(string collection, string path = "") =>
        new(_qdrantUrl, $"/collections/{collection}{path}");

    private sealed record RecommendationTag(string Slug, string Name, string Description, bool IsGenre);
    private sealed record RawgTag(string Slug, string Name, string? RussianName, string[]? Aliases);
    private sealed record TagMatch(RecommendationTag Tag, double Score);
    private sealed record ExplicitTagMatch(RecommendationTag Tag, bool Confident);

    public sealed record TagOption(string Id, string Name, bool IsGenre);
    public sealed record UnresolvedTag(string Input, TagOption[] Suggestions);
    public sealed record RecommendationResult(string[] Tags, JsonElement[] Results,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UnresolvedTag[]? UnresolvedTags = null);
}

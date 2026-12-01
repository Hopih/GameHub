using System.Text;
using System.Text.Json;
using GameHub.Orm.Catalog;

namespace GameHub.Orm.Tests;

public sealed class GameCatalogTests : IAsyncLifetime
{
    private readonly PgDb _db = new("Host=127.0.0.1;Database=gamehub;Username=unit_tests;Pooling=false;Timeout=1");
    private readonly GameCatalog _catalog;

    public GameCatalogTests() => _catalog = new GameCatalog(_db);

    [Theory]
    [InlineData("null")]
    [InlineData("""{"tags": []}""")]
    [InlineData("""{"games": []}""")]
    public async Task ImportRequiresTagsAndGamesArrays(string json)
    {
        await AssertInvalidCatalogAsync(json, "must contain the tags and games arrays");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"id": " ", "name": "Cozy", "description": "Relaxing"}""")]
    [InlineData("""{"id": "cozy", "name": "", "description": "Relaxing"}""")]
    [InlineData("""{"id": "cozy", "name": "Cozy"}""")]
    public async Task ImportRequiresEachTagToHaveAnIdNameAndDescription(string tag)
    {
        var json = $$"""{"tags": [{{tag}}], "games": []}""";

        await AssertInvalidCatalogAsync(json, "A tag must have an ID, a name, and a description");
    }

    [Fact]
    public async Task ImportRejectsDuplicateTagIds()
    {
        const string json = """
            {
                "tags": [
                    {"id": "cozy", "name": "Cozy", "description": "Relaxing"},
                    {"id": "cozy", "name": "Cozy games", "description": "Calm games"}
                ],
                "games": []
            }
            """;

        await AssertInvalidCatalogAsync(json, "Duplicate tag ID 'cozy'");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"title": " ", "description": "Farming simulator", "tags": []}""")]
    [InlineData("""{"title": "Stardew Valley", "tags": []}""")]
    [InlineData("""{"title": "Stardew Valley", "description": "Farming simulator"}""")]
    public async Task ImportRequiresEachGameToHaveATitleDescriptionAndTagsArray(string game)
    {
        var json = $$"""{"tags": [], "games": [{{game}}]}""";

        await AssertInvalidCatalogAsync(json, "A game must have a title, a description, and a tags array");
    }

    [Fact]
    public async Task ImportRejectsUnknownGameTagsUsingCaseSensitiveIds()
    {
        const string json = """
            {
                "tags": [{"id": "cozy", "name": "Cozy", "description": "Relaxing"}],
                "games": [{"title": "Stardew Valley", "description": "Farming simulator", "tags": ["COZY"]}]
            }
            """;

        await AssertInvalidCatalogAsync(json, "Unknown tag 'COZY' for game 'Stardew Valley'");
    }

    [Fact]
    public async Task ImportDetectsDuplicateLegacyGameIdsAfterNormalizingTitles()
    {
        const string json = """
            {
                "tags": [],
                "games": [
                    {"title": "  Stardew\tValley  ", "description": "Farming simulator", "tags": []},
                    {"title": "stardew valley", "description": "Farming RPG", "tags": []}
                ]
            }
            """;

        await AssertInvalidCatalogAsync(json, "Empty or duplicate ID for game 'stardew valley'");
    }

    [Fact]
    public async Task ImportRejectsAnEmptyExplicitGameId()
    {
        const string json = """
            {
                "tags": [],
                "games": [{"id": "00000000-0000-0000-0000-000000000000", "title": "Portal", "description": "Puzzle game", "tags": []}]
            }
            """;

        await AssertInvalidCatalogAsync(json, "Empty or duplicate ID for game 'Portal'");
    }

    [Fact]
    public async Task ImportRejectsMalformedJson()
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("{"));

        await Assert.ThrowsAnyAsync<JsonException>(() => _catalog.ImportAsync(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t")]
    public async Task FindByTagRequiresANonBlankId(string? tagId)
    {
        var error = await Assert.ThrowsAnyAsync<ArgumentException>(() => _catalog.FindByTagAsync(tagId!));

        Assert.Equal("tagId", error.ParamName);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _db.DisposeAsync().AsTask();

    private async Task AssertInvalidCatalogAsync(string json, string expectedMessage)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(json));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => _catalog.ImportAsync(input));

        Assert.Contains(expectedMessage, error.Message);
    }
}

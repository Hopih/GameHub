using System.Text.Json;
using GameHub.Server.Infrastructure;

namespace GameHub.Server.Tests;

public sealed class GameRankingTextTests
{
    [Theory]
    [InlineData("""{"description_raw": "<p>  Build &amp; explore </p>", "description": "Fallback"}""", "Build & explore")]
    [InlineData("""{"description_raw": "  ", "description": "<p>Explore</p><p>the world</p>"}""", "Explore the world")]
    [InlineData("""{}""", "")]
    public void ReadDescriptionPrefersRawTextAndNormalizesHtml(string json, string expected)
    {
        using var game = JsonDocument.Parse(json);

        Assert.Equal(expected, GameRankingText.ReadDescription(game.RootElement));
    }

    [Fact]
    public void CreateGroupsGameMetadataAndSkipsSteamTags()
    {
        using var game = JsonDocument.Parse("""
            {
                "genres": [{"slug":"test-puzzle","name":"Puzzle"}],
                "tags": [
                    {"slug":"co-op","name":"Co-op"},
                    {"slug":"test-spatial-puzzles","name":"Spatial puzzles"},
                    {"slug":"steam-achievements","name":"Steam Achievements"}
                ],
                "platforms": [{"platform":{"name":"PC"}},{"platform":{"name":"pc"}}]
            }
            """);

        var text = GameRankingText.Create(game.RootElement, "Portal", "");

        Assert.Collection(text.Split('\n'),
            section => Assert.Equal("Title: Portal", section),
            section => Assert.StartsWith("Game modes: Co-op", section),
            section => Assert.Equal("Genres: Puzzle", section),
            section => Assert.Equal("Features: Spatial puzzles", section),
            section => Assert.Equal("Platforms: PC", section));
    }

    [Fact]
    public void CreateLimitsTheDescriptionTo1500Characters()
    {
        using var game = JsonDocument.Parse("{}");
        var description = new string('x', 1600);

        var text = GameRankingText.Create(game.RootElement, "Portal", description);

        Assert.Equal("Title: Portal\nDescription: " + description[..1500], text);
    }
}

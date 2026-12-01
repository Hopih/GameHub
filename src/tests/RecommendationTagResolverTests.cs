using GameHub.Server.Infrastructure;

namespace GameHub.Server.Tests;

public sealed class RecommendationTagResolverTests
{
    [Theory]
    [InlineData("Автоматизация", "automation")]
    [InlineData("TAG:automation", "automation")]
    [InlineData("исследовать музей", "museum")]
    public async Task RecognizesCatalogTermsWithoutNetwork(string input, string slug)
    {
        using var http = new HttpClient(new OfflineHandler());
        var resolver = CreateResolver(http);
        var result = await resolver.ResolveAsync([input], CancellationToken.None);

        Assert.Equal(slug, Assert.Single(result.Selected).Slug);
        Assert.Empty(result.Unresolved);
    }

    [Fact]
    public async Task AmbiguousAliasOffersDistinctIdsAndAcceptsTheSelectedId()
    {
        using var http = new HttpClient(new OfflineHandler());
        var resolver = CreateResolver(http);
        var result = await resolver.ResolveAsync(["automation", "кроликом"], CancellationToken.None);

        Assert.Equal("automation", Assert.Single(result.Selected).Slug);
        var ambiguous = Assert.Single(result.Unresolved);
        Assert.Equal("кроликом", ambiguous.Input);
        Assert.Equal(new[] { "tag:bunny", "tag:rabbit" }, ambiguous.Suggestions.Select(tag => tag.Id).Order());

        var confirmed = await resolver.ResolveAsync(["tag:rabbit", "tag:rabbit"], CancellationToken.None);
        Assert.Empty(confirmed.Unresolved);
        Assert.Equal("rabbit", Assert.Single(confirmed.Selected).Slug);
    }

    private static RecommendationTagResolver CreateResolver(HttpClient http)
    {
        var url = new Uri("http://example.invalid/");
        return new RecommendationTagResolver(http, new EmbeddingClient(http, url), url);
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            throw new InvalidOperationException("Exact names, aliases and IDs must resolve locally.");
    }
}

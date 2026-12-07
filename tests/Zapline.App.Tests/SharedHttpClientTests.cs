namespace Zapline.App.Tests;

public sealed class SharedHttpClientTests
{
    [Fact]
    public void SharedHttpClient_SendsAZaplineUserAgent_ByDefault()
    {
        using var http = App.CreateHttpClient();

        var agent = http.DefaultRequestHeaders.UserAgent.ToString();

        Assert.StartsWith("Zapline/", agent, StringComparison.Ordinal);
        Assert.True(agent.Length > "Zapline/".Length);
    }

    [Fact]
    public void CatalogHttpClient_IsItsOwnPool_WithRoomForTheSyncsParallelRequests()
    {
        using var logos = App.CreateHttpClient();
        using var catalog = App.CreateCatalogHttpClient();

        Assert.NotSame(logos, catalog); // separate handlers: the sync cannot take the logo cache's connections
        Assert.Equal(logos.DefaultRequestHeaders.UserAgent.ToString(), catalog.DefaultRequestHeaders.UserAgent.ToString());
        Assert.Equal(new Zapline.Core.Sources.Xtream.XtreamSyncOptions().Concurrency + 2, App.CatalogMaxConnections);
        Assert.Equal(Timeout.InfiniteTimeSpan, catalog.Timeout);

        using var handler = App.CreateHandler(App.CatalogMaxConnections);
        Assert.Equal(10, handler.MaxConnectionsPerServer);
        Assert.Equal(System.Net.DecompressionMethods.All, handler.AutomaticDecompression); // the JSON sniffing does not un-gzip
        Assert.Equal(TimeSpan.FromSeconds(15), handler.ConnectTimeout);
        using var shared = App.CreateHandler(8);
        Assert.Equal(8, shared.MaxConnectionsPerServer);
    }
}

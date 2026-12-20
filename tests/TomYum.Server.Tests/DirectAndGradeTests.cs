using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TomYum.Server.Bancho;
using TomYum.Server.Beatmaps;
using Xunit;

namespace TomYum.Server.Tests;

/// <summary>osu!direct's status filter and tabs.</summary>
public sealed class DirectAndGradeTests
{
    [Theory]
    [InlineData(0, 1)]     // "Ranked" (Classée): was sent as pending
    [InlineData(2, 0)]     // Pending
    [InlineData(3, 3)]     // Qualified
    [InlineData(4, null)]  // All
    [InlineData(5, -2)]    // Graveyard
    [InlineData(7, 1)]     // Ranked (played)
    [InlineData(8, 4)]     // Loved
    public void TheClientsStatusFilter_IsTheMirrorsStatus(int client, int? mirror) =>
        Assert.Equal(mirror, DirectEndpoints.ToMirrorStatus(client));

    [Theory]
    [InlineData("Newest", true)]
    [InlineData("Top Rated", true)]   // '+' arrives as a space
    [InlineData("Top+Rated", true)]
    [InlineData("Most Played", true)]
    [InlineData("operation ground and pound", false)]
    public void Tabs_AreNotSearchText(string query, bool tab) => Assert.Equal(tab, DirectEndpoints.IsTab(query));

    [Fact]
    public async Task LegacyPlainHttpDownload_SendsNoFallbackHeaderToBeatmapCache()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers["X-Forwarded-Proto"] = "http";
        context.Request.Path = "/d/190222";
        var capture = new CaptureDownloadHandler();
        var store = new CustomBeatmapStore(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [CustomBeatmapStore.PathKey] = Path.Combine(Path.GetTempPath(), "tomyum-direct-test-" + Guid.NewGuid().ToString("N")) })
            .Build());
        using var pace = new OsuApiBudget(TimeProvider.System, 60);
        using var pool = new BeatmapMirrorPool(new MirrorOptions(), pace, TimeProvider.System, NullLogger<BeatmapMirrorPool>.Instance);

        var result = await DirectEndpoints.HandleDownloadForClientAsync(
            "190222",
            context,
            Options.Create(new DirectOptions { MirrorBaseUrl = "https://mirror.example.com", DownloadPath = "/d/{0}" }),
            store,
            new PlayerRegistry(),
            capture,
            pool,
            CancellationToken.None);

        Assert.IsType<FileStreamHttpResult>(result);
        Assert.Equal("1", capture.NoFallbackHeader);
    }

    private sealed class CaptureDownloadHandler : HttpMessageHandler, IHttpClientFactory
    {
        public string? NoFallbackHeader { get; private set; }

        public HttpClient CreateClient(string name) => new(this);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.TryGetValues("X-No-Fallback", out var values))
                NoFallbackHeader = values.SingleOrDefault();
            byte[] zip = [(byte)'P', (byte)'K', 3, 4, 20, 0, 0, 0];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) });
        }
    }
}

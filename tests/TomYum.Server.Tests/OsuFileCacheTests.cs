using System.IO;
using System.Net.Http;

using Microsoft.Extensions.Logging.Abstractions;

using TomYum.Performance;

using Xunit;

namespace TomYum.Server.Tests;

/// <summary>
/// The on-disk <c>.osu</c> cache serves an already-cached file without touching the network — the
/// L2-hit path that lets custom (locally-hosted) maps and warm caches skip osu.ppy.sh entirely.
/// </summary>
public class OsuFileCacheTests
{
    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("network must not be hit on a disk-cache hit");
    }

    [Fact]
    public async Task GetAsync_serves_cached_file_without_downloading()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tomyum-osucache-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new OsuFileCache(dir, new HttpClient(new ThrowingHandler()), NullLogger<OsuFileCache>.Instance);
            var expected = "osu file format v14\n\n[HitObjects]\n"u8.ToArray();
            await File.WriteAllBytesAsync(Path.Combine(dir, "1801936.osu"), expected);

            var bytes = await cache.GetAsync(1801936);

            // Served from disk; the throwing handler proves no download was attempted.
            Assert.Equal(expected, bytes);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class NotFoundHandler : HttpMessageHandler
    {
        public int Asked { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    [Fact]
    public async Task A_map_osu_doesnt_have_is_asked_for_once_until_it_is_stored()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tomyum-osucache-" + Guid.NewGuid().ToString("N"));
        try
        {
            var handler = new NotFoundHandler();
            var cache = new OsuFileCache(dir, new HttpClient(handler), NullLogger<OsuFileCache>.Instance);

            await Assert.ThrowsAsync<HttpRequestException>(() => cache.GetAsync(999_999_999));
            await Assert.ThrowsAsync<OsuFileMissingException>(() => cache.GetAsync(999_999_999));
            Assert.Equal(1, handler.Asked);
            Assert.Empty(Directory.GetFiles(dir));

            // A custom map stored under that id afterwards is served.
            await cache.StoreAsync(999_999_999, "osu file format v14\n"u8.ToArray());
            Assert.Equal("osu file format v14\n"u8.ToArray(), await cache.GetAsync(999_999_999));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("server", null, true)]
    [InlineData("localhost", null, true)]
    [InlineData("127.0.0.1", null, true)]
    [InlineData("172.18.0.5", null, true)]
    [InlineData("[::1]", null, true)]
    [InlineData("osu.example.com", null, false)]
    [InlineData("b.example.com", null, false)]
    [InlineData("8.8.8.8", null, false)]
    [InlineData("server", "203.0.113.9", false)]
    [InlineData("", null, false)]
    public void OsuFiles_AreOnlyForTheServersOwnNetwork(string host, string? cloudflareIp, bool allowed)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Host = new Microsoft.AspNetCore.Http.HostString(host);
        if (cloudflareIp is not null)
            context.Request.Headers["CF-Connecting-IP"] = cloudflareIp;

        Assert.Equal(allowed, TomYum.Server.Beatmaps.DirectEndpoints.IsInternalCaller(context.Request));
    }

    [Fact]
    public void Prune_removes_the_least_recently_used_downloads_down_to_90_percent_and_never_a_custom_map()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tomyum-osucache-" + Guid.NewGuid().ToString("N"));
        try
        {
            // a 1000-byte cap; five 300-byte downloaded maps (1500) and one custom map
            var cache = new OsuFileCache(dir, new HttpClient(new ThrowingHandler()), NullLogger<OsuFileCache>.Instance, maxBytes: 1000);
            var start = DateTime.UtcNow.AddDays(-10);
            for (int i = 0; i < 5; i++)
            {
                string path = Path.Combine(dir, (100 + i) + ".osu");
                File.WriteAllBytes(path, new byte[300]);
                File.SetLastWriteTimeUtc(path, start);
                File.SetLastAccessTimeUtc(path, start.AddDays(i)); // 100 used longest ago, 104 most recently
            }
            string custom = Path.Combine(dir, "10000001.osu");
            File.WriteAllBytes(custom, new byte[300]);
            File.SetLastWriteTimeUtc(custom, start.AddDays(-100));
            File.SetLastAccessTimeUtc(custom, start.AddDays(-100)); // the oldest of all, but custom

            cache.Prune();

            // 1800 total, target 900: the three least recently used downloads go (1800 -> 900)
            Assert.False(File.Exists(Path.Combine(dir, "100.osu")));
            Assert.False(File.Exists(Path.Combine(dir, "101.osu")));
            Assert.False(File.Exists(Path.Combine(dir, "102.osu")));
            Assert.True(File.Exists(Path.Combine(dir, "103.osu")));
            Assert.True(File.Exists(Path.Combine(dir, "104.osu")));
            Assert.True(File.Exists(custom));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Prune_does_nothing_without_a_cap()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tomyum-osucache-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new OsuFileCache(dir, new HttpClient(new ThrowingHandler()), NullLogger<OsuFileCache>.Instance);
            File.WriteAllBytes(Path.Combine(dir, "100.osu"), new byte[5000]);

            cache.Prune();

            Assert.True(File.Exists(Path.Combine(dir, "100.osu")));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class EmptyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent([]) });
    }

    [Fact]
    public async Task An_empty_download_is_a_missing_map_not_a_fault()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tomyum-osucache-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new OsuFileCache(dir, new HttpClient(new EmptyHandler()), NullLogger<OsuFileCache>.Instance);

            var first = await Assert.ThrowsAsync<OsuFileMissingException>(() => cache.GetAsync(4_242_424));
            Assert.Equal(4_242_424, first.BeatmapId);
            // Remembered: asked again soon, the same kind of answer without a download.
            await Assert.ThrowsAsync<OsuFileMissingException>(() => cache.GetAsync(4_242_424));
            Assert.Empty(Directory.GetFiles(dir));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}

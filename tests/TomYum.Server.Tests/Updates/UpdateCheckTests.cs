using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using TomYum.Plugins.Abstractions;
using TomYum.Server.Plugins;
using TomYum.Server.Updates;
using Xunit;

namespace TomYum.Server.Tests.Updates;

public sealed class UpdateCheckTests
{
    [Theory]
    [InlineData("1.0.3", "1.0.2", 1)]
    [InlineData("1.0.2", "1.0.3", -1)]
    [InlineData("1.10.0", "1.9.9", 1)]
    [InlineData("2.0.0", "1.99.99", 1)]
    [InlineData("1.0.0", "1.0.0-dev", 1)]
    [InlineData("1.0.0-rc.2", "1.0.0-rc.1", 1)]
    [InlineData("1.0.0-rc.10", "1.0.0-rc.9", 1)]
    [InlineData("1.0.0-beta", "1.0.0-alpha", 1)]
    [InlineData("1.0.0+abc123", "1.0.0", 0)]
    [InlineData("1.0", "1.0.0", 0)]
    public void VersionsCompareAsSemVer(string a, string b, int expected)
    {
        Assert.True(SemVersion.TryParse(a, out var left));
        Assert.True(SemVersion.TryParse(b, out var right));
        Assert.Equal(expected, Math.Sign(left!.CompareTo(right)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("1.x.0")]
    [InlineData("1.0.0.0")]
    public void NotAVersion(string text) => Assert.False(SemVersion.TryParse(text, out _));

    [Theory]
    [InlineData("v1.0.3", "1.0.3")]
    [InlineData("1.0.3", "1.0.3")]
    [InlineData("version", "version")]
    public void TagsLoseTheirV(string tag, string version) => Assert.Equal(version, UpdateChecker.VersionOf(tag));

    [Theory]
    [InlineData("TomYum 1.0.3 [security]", null, true)]
    [InlineData("TomYum 1.0.3", "### Security\n- a fix", true)]
    [InlineData("TomYum 1.0.3", "## Security", true)]
    [InlineData("TomYum 1.0.3", "### Added\n- security headers on the website", false)]
    [InlineData("TomYum 1.0.3", "### Fixed\n- Security is better now", false)]
    [InlineData(null, null, false)]
    public void SecurityReleasesAreSpotted(string? name, string? body, bool expected) =>
        Assert.Equal(expected, UpdateChecker.IsSecurityRelease(name, body));

    [Fact]
    public async Task ANewerReleaseIsAnnouncedOnce()
    {
        var github = new FakeGitHub();
        github.Latest = Release("v9.9.9", "TomYum 9.9.9 [security]");
        var (checker, events) = Create(github);

        var found = await checker.CheckOnceAsync();

        Assert.NotNull(found);
        Assert.Equal("9.9.9", found!.Version);
        Assert.True(found.IsSecurity);
        Assert.Equal("https://github.com/somtum-fun/TomYum-OSS/releases/tag/v9.9.9", found.Url);
        var announced = Assert.Single(events);
        Assert.Equal("9.9.9", announced.LatestVersion);
        Assert.True(announced.IsSecurity);

        // Asked again (the next day): still newer, not announced again.
        Assert.NotNull(await checker.CheckOnceAsync());
        Assert.Single(events);
    }

    [Fact]
    public async Task UpToDateIsQuiet()
    {
        var github = new FakeGitHub { Latest = Release("v0.0.1", "TomYum 0.0.1") };
        var (checker, events) = Create(github);

        Assert.Null(await checker.CheckOnceAsync());
        Assert.Empty(events);
    }

    [Fact]
    public async Task WithoutReleasesTheHighestTagCounts()
    {
        var github = new FakeGitHub
        {
            Latest = null,
            Tags = """[{"name":"v1.0.0"},{"name":"v9.9.8"},{"name":"v9.9.9-rc.1"},{"name":"nightly"}]""",
        };
        var (checker, events) = Create(github);

        var found = await checker.CheckOnceAsync();

        Assert.Equal("9.9.8", found?.Version);
        Assert.Contains("CHANGELOG.md", found!.Url);
        Assert.Single(events);
    }

    [Fact]
    public async Task AFailureIsQuiet()
    {
        var github = new FakeGitHub { Fail = true };
        var (checker, events) = Create(github);

        Assert.Null(await checker.CheckOnceAsync());
        Assert.Empty(events);
    }

    [Fact]
    public async Task ARateLimitIsRespected()
    {
        var github = new FakeGitHub { RateLimited = true };
        var (checker, _) = Create(github);

        Assert.Null(await checker.CheckOnceAsync());
        Assert.Null(await checker.CheckOnceAsync());
        Assert.Equal(1, github.Requests);
    }

    [Fact]
    public async Task TheETagIsSentBack()
    {
        var github = new FakeGitHub { Latest = Release("v9.9.9", "TomYum 9.9.9") };
        var (checker, _) = Create(github);

        await checker.CheckOnceAsync();
        github.NotModifiedFor = "\"abc\"";
        var again = await checker.CheckOnceAsync();

        Assert.Equal("\"abc\"", github.LastIfNoneMatch);
        Assert.Equal("9.9.9", again?.Version);
    }

    [Fact]
    public async Task NothingAboutTheServerIsSent()
    {
        var github = new FakeGitHub { Latest = Release("v9.9.9", "TomYum 9.9.9") };
        var (checker, _) = Create(github);

        await checker.CheckOnceAsync();

        Assert.StartsWith("TomYum/", github.LastUserAgent);
        Assert.DoesNotContain(" ", github.LastUserAgent!.Trim());
        Assert.Equal("api.github.com", github.LastHost);
    }

    private static string Release(string tag, string name) =>
        $$"""{"tag_name":"{{tag}}","name":"{{name}}","body":"","html_url":"https://github.com/somtum-fun/TomYum-OSS/releases/tag/{{tag}}","published_at":"2026-12-02T00:00:00Z"}""";

    private static (UpdateChecker Checker, List<UpdateAvailableEvent> Events) Create(FakeGitHub github)
    {
        var bus = new EventBus(NullLogger<EventBus>.Instance);
        var events = new List<UpdateAvailableEvent>();
        bus.Subscribe<UpdateAvailableEvent>((e, _) =>
        {
            events.Add(e);
            return Task.CompletedTask;
        });

        var checker = new UpdateChecker(new UpdateCheckOptions(), new Factory(github), "1.0.2", TimeProvider.System,
            NullLogger<UpdateChecker>.Instance, bus);
        return (checker, events);
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FakeGitHub : HttpMessageHandler
    {
        public string? Latest { get; set; }

        public string Tags { get; set; } = "[]";

        public bool Fail { get; set; }

        public bool RateLimited { get; set; }

        public string? NotModifiedFor { get; set; }

        public int Requests { get; private set; }

        public string? LastIfNoneMatch { get; private set; }

        public string? LastUserAgent { get; private set; }

        public string? LastHost { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            LastHost = request.RequestUri!.Host;
            LastUserAgent = request.Headers.UserAgent.ToString();
            LastIfNoneMatch = request.Headers.TryGetValues("If-None-Match", out var etags) ? etags.Single() : null;

            if (Fail)
                throw new HttpRequestException("offline");

            if (RateLimited)
            {
                var limited = new HttpResponseMessage(HttpStatusCode.Forbidden);
                limited.Headers.Add("X-RateLimit-Remaining", "0");
                limited.Headers.Add("X-RateLimit-Reset", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
                return Task.FromResult(limited);
            }

            if (NotModifiedFor is not null && LastIfNoneMatch == NotModifiedFor)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));

            if (request.RequestUri.AbsolutePath.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                if (Latest is null)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

                var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Latest, Encoding.UTF8, "application/json") };
                ok.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"abc\"");
                return Task.FromResult(ok);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Tags, Encoding.UTF8, "application/json") });
        }
    }
}

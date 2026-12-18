using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using TomYum.Bancho;
using TomYum.Domain.Entities;
using TomYum.Domain.Enums;
using TomYum.Domain.Repositories;
using TomYum.Domain.Services;
using TomYum.Plugins.Abstractions;
using TomYum.Server.Bancho;
using TomYum.Server.Beatmaps;
using TomYum.Server.Plugins;
using Xunit;

namespace TomYum.Server.Tests;

public sealed class SecurityHardeningTests
{
    [Fact]
    public void ReadInt32List_RejectsOversizedAndTruncatedCountsBeforeAllocating()
    {
        // Declares 65535 elements with 0 bytes following: must throw without allocating 262 KB.
        byte[] huge = [0xFF, 0xFF];
        Assert.Throws<InvalidDataException>(() =>
        {
            var reader = new BanchoPacketReader(huge);
            _ = reader.ReadInt32List();
        });

        // Declares 10 elements with only 4 bytes following.
        byte[] truncated = [0x0A, 0x00, 1, 0, 0, 0];
        Assert.Throws<InvalidDataException>(() =>
        {
            var reader = new BanchoPacketReader(truncated);
            _ = reader.ReadInt32List();
        });
    }

    [Fact]
    public void IsInternalCaller_RejectsForwardedAndPublicRemotePeers()
    {
        var withXff = new DefaultHttpContext();
        withXff.Request.Host = new HostString("server");
        withXff.Request.Headers["X-Forwarded-For"] = "203.0.113.5";
        Assert.False(DirectEndpoints.IsInternalCaller(withXff.Request));

        var withRealIp = new DefaultHttpContext();
        withRealIp.Request.Host = new HostString("server");
        withRealIp.Request.Headers["X-Real-IP"] = "203.0.113.5";
        Assert.False(DirectEndpoints.IsInternalCaller(withRealIp.Request));

        var publicPeer = new DefaultHttpContext();
        publicPeer.Request.Host = new HostString("server");
        publicPeer.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.7");
        Assert.False(DirectEndpoints.IsInternalCaller(publicPeer.Request));

        var privatePeer = new DefaultHttpContext();
        privatePeer.Request.Host = new HostString("server");
        privatePeer.Connection.RemoteIpAddress = IPAddress.Parse("172.18.0.4");
        Assert.True(DirectEndpoints.IsInternalCaller(privatePeer.Request));
    }

    [Fact]
    public void CommentSanitizer_StripsTabsAndNewlines()
    {
        var sanitized = StableClientEndpoints.SanitizeCommentText("hello\tbat\n1234\tsong\tbat\tfake\r\n");
        Assert.DoesNotContain('\n', sanitized);
        Assert.DoesNotContain('\r', sanitized);
        Assert.DoesNotContain('\t', sanitized);
        Assert.Equal("hellobat1234songbatfake", sanitized);
    }

    [Fact]
    public async Task GetReplay_HidesFailedScoresFromThirdParties()
    {
        var scores = new InMemoryScoreRepository();
        var users = new InMemoryUserRepository();
        var hasher = new BcryptPasswordHasher();
        var owner = await users.AddAsync(new User { Username = "Owner", SafeName = "owner", Email = "o@x.dev", PasswordBcrypt = hasher.HashPassword(hasher.ComputeMd5Hex("pw")) });
        var failed = await scores.AddAsync(new Score { UserId = owner.Id, BeatmapId = 1, BeatmapMd5 = "a", Mode = 0, Passed = false, SubmittedAt = DateTimeOffset.UtcNow });

        var dir = Path.Combine(Path.GetTempPath(), "tomyum-sec-replays-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(dir, $"{failed.Id}.osr"), [1, 2, 3]);
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Replays:Path"] = dir }).Build();

            // Anonymous request must not receive failed replays.
            var ctxFailed = new DefaultHttpContext();
            ctxFailed.Request.QueryString = QueryString.Create("c", failed.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Assert.IsType<NotFound>(await WebEndpoints.HandleGetReplayAsync(ctxFailed, cfg, scores, users, hasher, new RestrictedUsers(), CancellationToken.None));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PluginHttpRoutes_RejectsSlashBypassAndCoreRoutesForUntrusted()
    {
        var routes = new PluginRouteTable();
        var untrusted = new ScopedHttpRouteRegistry(routes, "thirdparty", isTrusted: false);

        static Task<PluginHttpResponse> Ok(PluginHttpRequest _, CancellationToken __) =>
            Task.FromResult(new PluginHttpResponse(200, "text/plain", ReadOnlyMemory<byte>.Empty));

        _ = untrusted.Map("GET", "//_admin/bypass", Ok);
        _ = untrusted.Map("GET", "/web/osu-submit-modular-selector.php", Ok);
        _ = untrusted.Map("GET", "/", Ok);
        _ = untrusted.Map("GET", "/{any}/foo", Ok);
        Assert.Empty(routes.Routes);
        Assert.Throws<ArgumentException>(() => untrusted.Map("GET", "/custom/{bad-param}", Ok));

        // A normal third-party namespace still works.
        untrusted.Map("GET", "/my-plugin/{id}", Ok);
        var matched = routes.Match("GET", "/my-plugin/42", hostLabel: null);
        Assert.NotNull(matched);
        Assert.Equal("42", matched.RouteValues["id"]);
    }

    [Fact]
    public void HostServiceRegistry_BlocksUntrustedOverwriteOfHostServices()
    {
        var registry = new HostServiceRegistry();
        registry.RegisterHost<IHostPlayerControl>(new DummyPlayerControl());
        Assert.True(registry.IsHostOwned<IHostPlayerControl>());

        var routes = new PluginRouteTable();
        var context = new PluginContext(
            new EmptyPluginConfig(),
            new NoopPluginLogger(),
            new NoopEvents(),
            new ScopedCommandRegistry(new PluginCommandRegistry(), "untrusted-test"),
            new ScopedHttpRouteRegistry(routes, "untrusted-test", isTrusted: false),
            data: null,
            registry);

        Assert.Null(context.GetHostService<IHostPlayerControl>());
        Assert.Throws<ArgumentException>(() => context.PublishHostService<IHostPlayerControl>(new DummyPlayerControl()));
    }

    private sealed class EmptyPluginConfig : IPluginConfig
    {
        public string? Get(string key) => null;
        public T? Get<T>(string key, T? defaultValue = default) => defaultValue;
        public TOptions Bind<TOptions>() where TOptions : new() => new();
    }

    private sealed class NoopPluginLogger : IPluginLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? exception = null) { }
    }

    private sealed class DummyPlayerControl : IHostPlayerControl
    {
        public Task<bool> EndSessionAsync(long userId, string reason, bool refuseSameBuild = true, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    private sealed class NoopEvents : IEventBus
    {
        public IDisposable Subscribe<TEvent>(Func<TEvent, CancellationToken, Task> handler) where TEvent : IPluginEvent => new NoopDisp();
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : IPluginEvent => Task.CompletedTask;
        private sealed class NoopDisp : IDisposable { public void Dispose() { } }
    }
}

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using TomYum.Persistence;
using TomYum.Plugins.Abstractions;
using TomYum.Server.Anticheat;
using TomYum.Server.Bancho;
using TomYum.Server.Plugins;
using Xunit;

namespace TomYum.Server.Tests;

/// <summary>
/// End-to-end tests for live per-plugin hot-reload, unload, load, and host-tracked registration cleanup.
/// </summary>
public class PluginHotReloadTests
{
    private sealed class FakeEnv(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "TomYum.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static string PluginCode(string version, string reply) => $$"""
using System.Threading;
using System.Threading.Tasks;
using TomYum.Plugins.Abstractions;

public sealed class HotPlugin : IPlugin
{
    public PluginManifest Manifest { get; } = new("test.hot", "Hot", "{{version}}", "tester", "hot-reload test");

    // Deliberately does NOT dispose any registration in ShutdownAsync to verify host-tracked cleanup!
    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken = default)
    {
        context.Commands.Register("hotping", "ping", (_, _) => Task.FromResult<string?>("{{reply}}"));
        context.Http.Map("GET", "/hot/ping", (_, _) => Task.FromResult(new PluginHttpResponse(200, "text/plain", System.Text.Encoding.UTF8.GetBytes("{{reply}}"))));
        context.Events.Subscribe<PlayerLoginEvent>((_, _) => Task.CompletedTask);
        return Task.CompletedTask;
    }

    public Task ShutdownAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
""";

    [Fact]
    public async Task ReloadAsync_SwapsCodeAndDisposesLeakedRegistrationsCleanly()
    {
        var root = Path.Combine(Path.GetTempPath(), "tomyum-hot-" + Guid.NewGuid().ToString("N"));
        var pluginDir = Path.Combine(root, "hot");
        Directory.CreateDirectory(pluginDir);
        File.WriteAllText(Path.Combine(pluginDir, "plugin.json"),
            @"{ ""id"": ""test.hot"", ""name"": ""Hot"", ""version"": ""1.0.0"", ""entryPoint"": ""HotPlugin"" }");
        File.WriteAllText(Path.Combine(pluginDir, "HotPlugin.cs"), PluginCode("1.0.0", "v1"));

        var events = new EventBus(NullLogger<EventBus>.Instance);
        var commands = new PluginCommandRegistry();
        var routes = new PluginRouteTable();
        var loaded = new LoadedPluginRegistry();
        var players = new PlayerRegistry();
        var hostServices = new HostServiceRegistry();
        var sp = new ServiceCollection().BuildServiceProvider();

        var host = new PluginHostService(
            new PluginHostOptions { Directory = root, AllowLooseSource = true },
            new ConfigurationBuilder().Build(),
            new FakeEnv(root),
            NullLoggerFactory.Instance,
            events,
            commands,
            routes,
            hostServices,
            loaded,
            new DatabaseOptions { Enabled = false },
            new HostPlayerView(players),
            new HostOnlineCountsView(players, new MatchRegistry()),
            new HostMessenger(players),
            new HostSpectating(players),
            sp,
            null!);

        try
        {
            await host.StartAsync(CancellationToken.None);

            Assert.Single(host.List());
            Assert.True(commands.TryGet("hotping", out var cmd1));
            Assert.Equal("v1", await cmd1!.Handler(new CommandInvocation("hotping", [], "!hotping", 1, "#osu"), CancellationToken.None));
            Assert.NotNull(routes.Match("GET", "/hot/ping", null));
            Assert.True(events.HasSubscribers<PlayerLoginEvent>());

            // Update source on disk to v2 and hot-reload without restarting host!
            File.WriteAllText(Path.Combine(pluginDir, "HotPlugin.cs"), PluginCode("2.0.0", "v2"));
            var reloadResult = await host.ReloadAsync("test.hot");

            Assert.True(reloadResult.Ok, reloadResult.Error);
            Assert.Equal("2.0.0", reloadResult.Version);
            Assert.Single(host.List());
            Assert.True(commands.TryGet("hotping", out var cmd2));
            Assert.Equal("v2", await cmd2!.Handler(new CommandInvocation("hotping", [], "!hotping", 1, "#osu"), CancellationToken.None));
            var route2 = routes.Match("GET", "/hot/ping", null);
            Assert.NotNull(route2);
            var resp2 = await route2!.Route.Handler(new PluginHttpRequest("GET", "/hot/ping", new Dictionary<string, string>(), new Dictionary<string, string>(), new Dictionary<string, string>(), null, null), CancellationToken.None);
            Assert.Equal("v2", System.Text.Encoding.UTF8.GetString(resp2.Body.Span));

            // Unload must dispose ALL commands, routes, and event subscriptions!
            var unloadResult = await host.UnloadAsync("test.hot");
            Assert.True(unloadResult.Ok);
            Assert.Empty(host.List());
            Assert.False(commands.TryGet("hotping", out _));
            Assert.Null(routes.Match("GET", "/hot/ping", null));
            Assert.False(events.HasSubscribers<PlayerLoginEvent>());

            // Path traversal on LoadAsync must be rejected
            var badLoad = await host.LoadAsync("../hot");
            Assert.False(badLoad.Ok);

            // Re-load from plugins directory by folder name
            var loadResult = await host.LoadAsync("hot");
            Assert.True(loadResult.Ok, loadResult.Error);
            Assert.Equal("2.0.0", loadResult.Version);
            Assert.True(commands.TryGet("hotping", out _));
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
            host.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }
}

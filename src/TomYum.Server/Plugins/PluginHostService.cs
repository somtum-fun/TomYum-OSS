using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using TomYum.Persistence;
using TomYum.Plugins.Abstractions;
using TomYum.Plugins.Loader;

namespace TomYum.Server.Plugins;

/// <summary>
/// Drives the plugin lifecycle: on startup it loads every plugin from the configured directory,
/// builds each a scoped <see cref="IPluginContext"/>, and calls <see cref="IPlugin.InitializeAsync"/>;
/// on shutdown it calls <see cref="IPlugin.ShutdownAsync"/> and unloads each assembly context. A
/// plugin that throws during init is logged and skipped — it never blocks the others or the server.
/// </summary>
internal sealed class PluginHostService : IHostedService
{
    private readonly PluginHostOptions _options;
    private readonly IConfiguration _configuration;
    private readonly IHostEnvironment _environment;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<PluginHostService> _log;
    private readonly EventBus _events;
    private readonly PluginCommandRegistry _commands;
    private readonly PluginRouteTable _routes;
    private readonly HostServiceRegistry _hostServices;
    private readonly LoadedPluginRegistry _loaded;
    private readonly DatabaseOptions _database;
    private readonly IHostPlayerView _playerView;
    private readonly IHostOnlineCounts _onlineCounts;
    private readonly IHostMessenger _messenger;
    private readonly IHostSpectating _spectating;
    private readonly IServiceProvider _services;
    private readonly IChallengeService _challengeService;

    private readonly List<IPlugin> _plugins = [];
    private readonly Dictionary<string, PluginScheduler> _schedulers = new(StringComparer.OrdinalIgnoreCase);
    private PluginLoader? _loader;

    public PluginHostService(
        PluginHostOptions options,
        IConfiguration configuration,
        IHostEnvironment environment,
        ILoggerFactory loggerFactory,
        EventBus events,
        PluginCommandRegistry commands,
        PluginRouteTable routes,
        HostServiceRegistry hostServices,
        LoadedPluginRegistry loaded,
        DatabaseOptions database,
        IHostPlayerView playerView,
        IHostOnlineCounts onlineCounts,
        IHostMessenger messenger,
        IHostSpectating spectating,
        IServiceProvider services,
        IChallengeService challengeService)
    {
        _services = services;
        _options = options;
        _configuration = configuration;
        _environment = environment;
        _loggerFactory = loggerFactory;
        _log = loggerFactory.CreateLogger<PluginHostService>();
        _events = events;
        _commands = commands;
        _routes = routes;
        _hostServices = hostServices;
        _loaded = loaded;
        _database = database;
        _playerView = playerView;
        _onlineCounts = onlineCounts;
        _messenger = messenger;
        _spectating = spectating;
        _challengeService = challengeService;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Publish the host services plugins can resolve via GetHostService<T>().
        _hostServices.Register(_playerView);
        _hostServices.Register(_onlineCounts);
        _hostServices.Register(_messenger);
        _hostServices.Register(_spectating);
        if (_services.GetService<IHostPlayerControl>() is { } playerControl)
            _hostServices.Register(playerControl);
        // Everything else, for trusted plugins only (PluginContext hands it out only with Data).
        _hostServices.Register(_services);
        _hostServices.Register(_challengeService);
        PublishHostServices();

        var directory = ResolvePluginsDirectory(_options.Directory);
        _loader = new PluginLoader(
            _options.AllowLooseSource,
            (message, exception) => _log.LogWarning(exception, "{Message}", message));

        var discovered = await _loader.LoadAllAsync(directory, cancellationToken).ConfigureAwait(false);
        var shared = SharedIds(discovered.Select(p => p.Manifest));
        foreach (var plugin in discovered)
        {
            // Trust and settings go by the id a plugin declares, and the folders come in no set order:
            // when two plugins claim one id, neither is loaded (one could take the other's trust).
            if (shared.Contains(plugin.Manifest.Id))
            {
                _log.LogError("plugin {Id}: more than one plugin claims this id; none of them is loaded", plugin.Manifest.Id);
                await _loader.UnloadAsync(plugin, cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                var context = BuildContext(plugin.Manifest);
                await plugin.InitializeAsync(context, cancellationToken).ConfigureAwait(false);
                _plugins.Add(plugin);
                _log.LogInformation(
                    "plugin loaded: {Id} v{Version} by {Authors}",
                    plugin.Manifest.Id, plugin.Manifest.Version, plugin.Manifest.Authors);
            }
#pragma warning disable CA1031 // one bad plugin must not stop the host
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _log.LogError(ex, "plugin {Id} failed to initialize; skipping", plugin.Manifest.Id);
                StopScheduler(plugin.Manifest.Id);
                await _loader.UnloadAsync(plugin, cancellationToken).ConfigureAwait(false);
            }
        }

        _loaded.SetLoaded(_plugins.Select(p => p.Manifest));
        _log.LogInformation("plugin host: {Count} plugin(s) active from {Directory}", _plugins.Count, directory);
    }

    /// <summary>The ids (any case) that more than one of <paramref name="manifests"/> declares.</summary>
    internal static HashSet<string> SharedIds(IEnumerable<PluginManifest> manifests) =>
        manifests.GroupBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var plugin in _plugins)
        {
            try
            {
                await plugin.ShutdownAsync(cancellationToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // shutdown of one plugin must not stop the others
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _log.LogWarning(ex, "plugin {Id} shutdown threw", plugin.Manifest.Id);
            }

            StopScheduler(plugin.Manifest.Id);
            if (_loader is not null)
                await _loader.UnloadAsync(plugin, cancellationToken).ConfigureAwait(false);
        }

        _plugins.Clear();
        _loaded.SetLoaded([]);
    }

    private PluginContext BuildContext(PluginManifest manifest)
    {
        var section = _configuration.GetSection($"{PluginHostOptions.SectionName}:{manifest.Id}");
        var config = new PluginConfig(section);
        var logger = new PluginLogger(_loggerFactory.CreateLogger($"plugin:{manifest.Id}"));
        var commands = new ScopedCommandRegistry(_commands, manifest.Id);
        var http = new ScopedHttpRouteRegistry(_routes, manifest.Id, _log);

        IPluginDataAccess? data = null;
        if (_database.Enabled && _options.Trusted.Contains(manifest.Id, StringComparer.OrdinalIgnoreCase))
            data = new PluginDataAccess(_database.BuildConnectionString());

        var scheduler = new PluginScheduler(manifest.Id, _loggerFactory.CreateLogger($"plugin:{manifest.Id}"));
        StopScheduler(manifest.Id);
        _schedulers[manifest.Id] = scheduler;
        var state = new PluginStateStore(manifest.Id, _services.GetService(typeof(StackExchange.Redis.IConnectionMultiplexer)) as StackExchange.Redis.IConnectionMultiplexer);

        return new PluginContext(config, logger, _events, commands, http, data, _hostServices, state, scheduler);
    }

    /// <summary>
    /// The plugin API's host services (docs/plugins.md), each published when what it needs is there (a bare host in
    /// tests has no chat, beatmaps or pp calculator).
    /// </summary>
    private void PublishHostServices()
    {
        T? Get<T>() where T : class => _services.GetService(typeof(T)) as T;

        var scopes = Get<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
        if (scopes is null)
            return;
        if (Get<Bancho.BanchoBot>() is not null)
            _hostServices.Register<IHostCommands>(new HostCommands(_services));
        _hostServices.Register<IHostAccounts>(new HostAccounts(scopes));
        if (Get<Bancho.ChannelRegistry>() is { } channels && Get<Bancho.ChatLog>() is { } chatLog)
            _hostServices.Register<IHostChat>(new HostChat(scopes, channels, chatLog, Get<OsuWeb.OsuWebChatBridge>()));
        _hostServices.Register<IHostReplays>(new HostReplays(scopes, _configuration));
        _hostServices.Register<IHostBeatmaps>(new HostBeatmaps(scopes, Get<TomYum.Performance.OsuFileCache>()));
        _hostServices.Register<IRulesetRegistry>(new HostRulesetRegistry(scopes));
        if (Get<TomYum.Performance.IPerformanceCalculator>() is { } calculator)
            _hostServices.Register<IHostPerformance>(new HostPerformance(calculator));
    }

    private void StopScheduler(string pluginId)
    {
        if (_schedulers.Remove(pluginId, out var scheduler))
            scheduler.Dispose();
    }

    private string ResolvePluginsDirectory(string configured)
    {
        if (Path.IsPathRooted(configured))
            return configured;

        // Mirror config resolution: walk up from the content root until the plugins dir is found,
        // so `dotnet run` (CWD = project dir) and a deployed layout both resolve it.
        for (var dir = new DirectoryInfo(_environment.ContentRootPath); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, configured);
            if (Directory.Exists(candidate))
                return candidate;
        }

        return Path.Combine(_environment.ContentRootPath, configured);
    }
}

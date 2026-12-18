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
/// on shutdown it calls <see cref="IPlugin.ShutdownAsync"/>, disposes all host-tracked registrations,
/// and unloads each assembly context. Also implements <see cref="IPluginManager"/> for live per-plugin
/// hot-reload, unload, and load without restarting the server.
/// </summary>
internal sealed class PluginHostService : IHostedService, IPluginManager, IDisposable
{
    private sealed record ActivePlugin(
        IPlugin Instance,
        string? SourcePath,
        PluginRegistrationScope Scope,
        DateTimeOffset LoadedAt);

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

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<ActivePlugin> _plugins = [];
    private readonly Dictionary<string, PluginScheduler> _schedulers = new(StringComparer.OrdinalIgnoreCase);
    private PluginLoader? _loader;
    private string _pluginsDirectory = string.Empty;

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
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Publish the host services plugins can resolve via GetHostService<T>().
            _hostServices.RegisterHost(_playerView);
            _hostServices.RegisterHost(_onlineCounts);
            _hostServices.RegisterHost(_messenger);
            _hostServices.RegisterHost(_spectating);
            if (_services?.GetService<IHostPlayerControl>() is { } playerControl)
                _hostServices.RegisterHost(playerControl);
            // Everything else, for trusted plugins only (PluginContext hands it out only with Data).
            if (_services is not null) _hostServices.RegisterHost(_services);
            if (_challengeService is not null) _hostServices.RegisterHost(_challengeService);
            PublishHostServices();

            _pluginsDirectory = ResolvePluginsDirectory(_options.Directory);
            _loader = new PluginLoader(
                _options.AllowLooseSource,
                (message, exception) => _log.LogWarning(exception, "{Message}", message));

            await LoadDirectoryLockedAsync(cancellationToken).ConfigureAwait(false);
            _log.LogInformation("plugin host: {Count} plugin(s) active from {Directory}", _plugins.Count, _pluginsDirectory);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await UnloadAllLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<PluginInfo> List()
    {
        _gate.Wait();
        try
        {
            return _plugins.Select(ToInfo).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<PluginOperationResult> UnloadAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return new PluginOperationResult(false, null, null, null, "Plugin id is required.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entry = FindById(pluginId);
            if (entry is null)
                return new PluginOperationResult(false, pluginId, null, null, $"Plugin '{pluginId}' is not loaded.");

            var version = entry.Instance.Manifest.Version;
            var source = RelativeSource(entry.SourcePath);
            await UnloadEntryLockedAsync(entry, cancellationToken).ConfigureAwait(false);
            SyncLoadedRegistry();
            _log.LogInformation("plugin unloaded (hot): {Id} v{Version}", entry.Instance.Manifest.Id, version);
            return new PluginOperationResult(true, entry.Instance.Manifest.Id, version, source);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<PluginOperationResult> LoadAsync(string sourceName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceName))
            return new PluginOperationResult(false, null, null, null, "Plugin source name is required.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_loader is null)
                return new PluginOperationResult(false, null, null, sourceName, "Plugin host has not started.");

            var resolved = ResolveChildSource(sourceName);
            if (resolved is null)
                return new PluginOperationResult(false, null, null, sourceName, "Invalid or missing plugin source inside plugins directory.");

            IReadOnlyList<IPlugin> discovered;
            try
            {
                discovered = await _loader.LoadFromSourceAsync(resolved, cancellationToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _log.LogError(ex, "plugin hot-load failed for {Source}", sourceName);
                return new PluginOperationResult(false, null, null, sourceName, ex.Message);
            }

            if (discovered.Count == 0)
                return new PluginOperationResult(false, null, null, sourceName, $"No loadable plugin found in '{sourceName}'.");

            var duplicate = discovered.FirstOrDefault(p => FindById(p.Manifest.Id) is not null);
            if (duplicate is not null)
            {
                foreach (var p in discovered)
                    await _loader.UnloadAsync(p, cancellationToken).ConfigureAwait(false);
                return new PluginOperationResult(false, duplicate.Manifest.Id, duplicate.Manifest.Version, sourceName,
                    $"Plugin '{duplicate.Manifest.Id}' is already loaded; use reload instead.");
            }

            PluginOperationResult? last = null;
            foreach (var plugin in discovered)
            {
                var (ok, err) = await InitializeLoadedLockedAsync(plugin, resolved, cancellationToken).ConfigureAwait(false);
                if (!ok)
                {
                    last = new PluginOperationResult(false, plugin.Manifest.Id, plugin.Manifest.Version, RelativeSource(resolved), err);
                    continue;
                }
                last = new PluginOperationResult(true, plugin.Manifest.Id, plugin.Manifest.Version, RelativeSource(resolved));
            }

            SyncLoadedRegistry();
            return last ?? new PluginOperationResult(false, null, null, sourceName, "Plugin failed to initialize.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<PluginOperationResult> ReloadAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return new PluginOperationResult(false, null, null, null, "Plugin id is required.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_loader is null)
                return new PluginOperationResult(false, pluginId, null, null, "Plugin host has not started.");

            var entry = FindById(pluginId);
            if (entry is null)
                return new PluginOperationResult(false, pluginId, null, null, $"Plugin '{pluginId}' is not loaded.");

            var sourcePath = entry.SourcePath;
            if (string.IsNullOrEmpty(sourcePath))
                return new PluginOperationResult(false, pluginId, null, null, $"Source path for '{pluginId}' is unknown.");

            // Unload every active plugin that came from this same source file/folder so the old ALC releases cleanly.
            var siblings = _plugins
                .Where(p => string.Equals(p.SourcePath, sourcePath, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var sib in siblings)
                await UnloadEntryLockedAsync(sib, cancellationToken).ConfigureAwait(false);
            SyncLoadedRegistry();

            IReadOnlyList<IPlugin> reloaded;
            try
            {
                reloaded = await _loader.LoadFromSourceAsync(sourcePath, cancellationToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _log.LogError(ex, "plugin hot-reload failed loading {Id} from {Source}", pluginId, sourcePath);
                return new PluginOperationResult(false, pluginId, null, RelativeSource(sourcePath), ex.Message);
            }

            if (reloaded.Count == 0)
                return new PluginOperationResult(false, pluginId, null, RelativeSource(sourcePath), "Source produced no plugin on reload.");

            // Prevent a reloaded plugin from changing its manifest ID to hijack another loaded plugin's ID/trust.
            var collision = reloaded.FirstOrDefault(p => FindById(p.Manifest.Id) is not null);
            if (collision is not null)
            {
                foreach (var p in reloaded)
                    await _loader.UnloadAsync(p, cancellationToken).ConfigureAwait(false);
                return new PluginOperationResult(false, collision.Manifest.Id, collision.Manifest.Version, RelativeSource(sourcePath),
                    $"Reloaded plugin claims id '{collision.Manifest.Id}', which is already owned by another loaded plugin.");
            }

            PluginOperationResult? targetResult = null;
            foreach (var plugin in reloaded)
            {
                var (ok, err) = await InitializeLoadedLockedAsync(plugin, sourcePath, cancellationToken).ConfigureAwait(false);
                if (string.Equals(plugin.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase) || targetResult is null)
                {
                    targetResult = new PluginOperationResult(ok, plugin.Manifest.Id, plugin.Manifest.Version, RelativeSource(sourcePath), err);
                }
            }

            SyncLoadedRegistry();
            if (targetResult is { Ok: true })
                _log.LogInformation("plugin reloaded (hot): {Id} v{Version}", targetResult.PluginId, targetResult.Version);
            return targetResult ?? new PluginOperationResult(false, pluginId, null, RelativeSource(sourcePath), "Plugin failed to initialize.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<PluginReloadAllResult> ReloadAllAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_loader is null)
                return new PluginReloadAllResult(0, 0, [], ["Plugin host has not started."]);

            var unloaded = _plugins.Count;
            await UnloadAllLockedAsync(cancellationToken).ConfigureAwait(false);
            var errors = await LoadDirectoryLockedAsync(cancellationToken).ConfigureAwait(false);
            _log.LogInformation("plugin host hot-reloaded all: unloaded={Unloaded}, loaded={Loaded}", unloaded, _plugins.Count);
            return new PluginReloadAllResult(unloaded, _plugins.Count, _plugins.Select(ToInfo).ToList(), errors);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The ids (any case) that more than one of <paramref name="manifests"/> declares.</summary>
    internal static HashSet<string> SharedIds(IEnumerable<PluginManifest> manifests) =>
        manifests.GroupBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private async Task<List<string>> LoadDirectoryLockedAsync(CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        if (_loader is null)
            return errors;

        var discovered = await _loader.LoadAllAsync(_pluginsDirectory, cancellationToken).ConfigureAwait(false);
        var shared = SharedIds(discovered.Select(p => p.Manifest));
        foreach (var plugin in discovered)
        {
            // Trust and settings go by the id a plugin declares, and the folders come in no set order:
            // when two plugins claim one id, neither is loaded (one could take the other's trust).
            if (shared.Contains(plugin.Manifest.Id))
            {
                var msg = $"plugin {plugin.Manifest.Id}: more than one plugin claims this id; none of them is loaded";
                _log.LogError("{Message}", msg);
                errors.Add(msg);
                await _loader.UnloadAsync(plugin, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var sourcePath = _loader.GetSourcePath(plugin);
            var (ok, err) = await InitializeLoadedLockedAsync(plugin, sourcePath, cancellationToken).ConfigureAwait(false);
            if (!ok && err is not null)
                errors.Add($"{plugin.Manifest.Id}: {err}");
        }

        SyncLoadedRegistry();
        return errors;
    }

    private async Task<(bool Ok, string? Error)> InitializeLoadedLockedAsync(
        IPlugin plugin,
        string? sourcePath,
        CancellationToken cancellationToken)
    {
        var scope = new PluginRegistrationScope();
        try
        {
            var context = BuildContext(plugin.Manifest, scope);
            await plugin.InitializeAsync(context, cancellationToken).ConfigureAwait(false);
            _plugins.Add(new ActivePlugin(plugin, sourcePath, scope, DateTimeOffset.UtcNow));
            _log.LogInformation(
                "plugin loaded: {Id} v{Version} by {Authors}",
                plugin.Manifest.Id, plugin.Manifest.Version, plugin.Manifest.Authors);
            return (true, null);
        }
#pragma warning disable CA1031 // one bad plugin must not stop the host
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.LogError(ex, "plugin {Id} failed to initialize; skipping", plugin.Manifest.Id);
            scope.Dispose();
            StopScheduler(plugin.Manifest.Id);
            if (_loader is not null)
                await _loader.UnloadAsync(plugin, cancellationToken).ConfigureAwait(false);
            return (false, ex.Message);
        }
    }

    private async Task UnloadAllLockedAsync(CancellationToken cancellationToken)
    {
        foreach (var entry in _plugins.ToList())
            await UnloadEntryLockedAsync(entry, cancellationToken).ConfigureAwait(false);

        _plugins.Clear();
        SyncLoadedRegistry();
    }

    private async Task UnloadEntryLockedAsync(ActivePlugin entry, CancellationToken cancellationToken)
    {
        try
        {
            await entry.Instance.ShutdownAsync(cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // shutdown of one plugin must not stop the others
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.LogWarning(ex, "plugin {Id} shutdown threw", entry.Instance.Manifest.Id);
        }

        entry.Scope.Dispose();
        StopScheduler(entry.Instance.Manifest.Id);
        _plugins.Remove(entry);
        if (_loader is not null)
            await _loader.UnloadAsync(entry.Instance, cancellationToken).ConfigureAwait(false);
    }

    private ActivePlugin? FindById(string pluginId) =>
        _plugins.FirstOrDefault(p => string.Equals(p.Instance.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));

    private void SyncLoadedRegistry() =>
        _loaded.SetLoaded(_plugins.Select(p => p.Instance.Manifest));

    private PluginInfo ToInfo(ActivePlugin entry)
    {
        var m = entry.Instance.Manifest;
        var trusted = _options.Trusted.Contains(m.Id, StringComparer.OrdinalIgnoreCase);
        return new PluginInfo(m.Id, m.Name, m.Version, m.Authors, m.Description, trusted, RelativeSource(entry.SourcePath), entry.LoadedAt);
    }

    private string? RelativeSource(string? sourcePath)
    {
        if (string.IsNullOrEmpty(sourcePath) || string.IsNullOrEmpty(_pluginsDirectory))
            return sourcePath;
        try
        {
            return Path.GetRelativePath(_pluginsDirectory, sourcePath);
        }
#pragma warning disable CA1031
        catch
#pragma warning restore CA1031
        {
            return Path.GetFileName(sourcePath);
        }
    }

    /// <summary>
    /// Resolves a direct child folder or <c>.dll</c> under <see cref="_pluginsDirectory"/>.
    /// Rejects path separators, <c>..</c>, and symlinks/paths escaping the plugins root.
    /// </summary>
    private string? ResolveChildSource(string sourceName)
    {
        if (string.IsNullOrEmpty(_pluginsDirectory))
            return null;
        if (sourceName is "." or ".." || sourceName.Contains('/') || sourceName.Contains('\\') || sourceName.Contains("..", StringComparison.Ordinal))
            return null;

        var root = Path.GetFullPath(_pluginsDirectory);
        var rootPrefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(root, sourceName));
        if (!candidate.StartsWith(rootPrefix, StringComparison.Ordinal))
            return null;

        if (File.Exists(candidate) || Directory.Exists(candidate))
            return ValidateSymlinkInsideRoot(candidate, rootPrefix);

        var dllCandidate = candidate + ".dll";
        if (File.Exists(dllCandidate))
            return ValidateSymlinkInsideRoot(dllCandidate, rootPrefix);

        return null;
    }

    private static string? ValidateSymlinkInsideRoot(string path, string rootPrefix)
    {
        try
        {
            FileSystemInfo? target = Directory.Exists(path)
                ? Directory.ResolveLinkTarget(path, returnFinalTarget: true)
                : File.ResolveLinkTarget(path, returnFinalTarget: true);
            if (target is not null)
            {
                var fullTarget = Path.GetFullPath(target.FullName);
                if (!fullTarget.StartsWith(rootPrefix, StringComparison.Ordinal))
                    return null;
            }
        }
#pragma warning disable CA1031
        catch
#pragma warning restore CA1031
        {
            return null;
        }
        return path;
    }

    private PluginContext BuildContext(PluginManifest manifest, PluginRegistrationScope scope)
    {
        var section = _configuration.GetSection($"{PluginHostOptions.SectionName}:{manifest.Id}");
        var config = new PluginConfig(section);
        var logger = new PluginLogger(_loggerFactory.CreateLogger($"plugin:{manifest.Id}"));
        var isTrusted = _options.Trusted.Contains(manifest.Id, StringComparer.OrdinalIgnoreCase);
        var events = new TrackedEventBus(_events, scope);
        var commands = new TrackedCommandRegistry(new ScopedCommandRegistry(_commands, manifest.Id), scope);
        var http = new TrackedHttpRouteRegistry(new ScopedHttpRouteRegistry(_routes, manifest.Id, _log, isTrusted), scope);

        IPluginDataAccess? data = null;
        if (_database.Enabled && isTrusted)
            data = new PluginDataAccess(_database.BuildConnectionString());

        var scheduler = new PluginScheduler(manifest.Id, _loggerFactory.CreateLogger($"plugin:{manifest.Id}"));
        StopScheduler(manifest.Id);
        _schedulers[manifest.Id] = scheduler;
        var state = new PluginStateStore(manifest.Id, _services.GetService(typeof(StackExchange.Redis.IConnectionMultiplexer)) as StackExchange.Redis.IConnectionMultiplexer);

        return new PluginContext(config, logger, events, commands, http, data, _hostServices, state, scheduler);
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
            _hostServices.RegisterHost<IHostCommands>(new HostCommands(_services));
        _hostServices.RegisterHost<IHostAccounts>(new HostAccounts(scopes));
        if (Get<Bancho.ChannelRegistry>() is { } channels && Get<Bancho.ChatLog>() is { } chatLog)
            _hostServices.RegisterHost<IHostChat>(new HostChat(scopes, channels, chatLog, Get<OsuWeb.OsuWebChatBridge>()));
        _hostServices.RegisterHost<IHostReplays>(new HostReplays(scopes, _configuration));
        _hostServices.RegisterHost<IHostBeatmaps>(new HostBeatmaps(scopes, Get<TomYum.Performance.OsuFileCache>()));
        _hostServices.RegisterHost<IRulesetRegistry>(new HostRulesetRegistry(scopes));
        if (Get<TomYum.Performance.IPerformanceCalculator>() is { } calculator)
            _hostServices.RegisterHost<IHostPerformance>(new HostPerformance(calculator));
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

    public void Dispose() => _gate.Dispose();
}

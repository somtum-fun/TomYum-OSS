using TomYum.Plugins.Abstractions;

namespace TomYum.Server.Plugins;

/// <summary>
/// The per-plugin <see cref="IPluginContext"/> the host hands to <see cref="IPlugin.InitializeAsync"/>.
/// Composes the plugin's scoped config/logger/command+route facades, the shared event bus, an
/// optional trusted data handle, and the host-service lookup.
/// </summary>
internal sealed class PluginContext : IPluginContext
{
    private readonly HostServiceRegistry _hostServices;

    public PluginContext(
        IPluginConfig config,
        IPluginLogger logger,
        IEventBus events,
        ICommandRegistry commands,
        IHttpRouteRegistry http,
        IPluginDataAccess? data,
        HostServiceRegistry hostServices,
        IPluginStateStore? state = null,
        IPluginScheduler? scheduler = null)
    {
        Config = config;
        Logger = logger;
        Events = events;
        Commands = commands;
        Http = http;
        Data = data;
        _hostServices = hostServices;
        _state = state;
        _scheduler = scheduler;
    }

    private readonly IPluginStateStore? _state;
    private readonly IPluginScheduler? _scheduler;

    /// <summary>
    /// Host services only trusted plugins (the ones with <see cref="Data"/>) get: every host service, and the ones
    /// that act as a player or read their private details.
    /// </summary>
    /// <summary>The host's own views, which a plugin can read but never replace.</summary>
    internal static readonly IReadOnlySet<Type> HostViews = new HashSet<Type>
    {
        typeof(IHostPlayerView),
        typeof(IHostOnlineCounts),
        typeof(IHostMessenger),
        typeof(IHostSpectating),
        typeof(IHostBeatmaps),
        typeof(IRulesetRegistry),
        typeof(IHostPerformance),
    };

    /// <summary>
    /// Host services only trusted plugins (those with <see cref="Data"/>) may read, and no plugin may replace.
    /// Includes player controls, private account/chat/replay access, and security/verification services.
    /// </summary>
    internal static readonly IReadOnlySet<Type> TrustedOnly = new HashSet<Type>
    {
        typeof(IServiceProvider),
        typeof(IHostCommands),
        typeof(IHostAccounts),
        typeof(IHostChat),
        typeof(IHostReplays),
        typeof(IHostPlayerControl),
        typeof(IChallengeService),
    };

    public IPluginStateStore State => _state ?? throw new NotSupportedException("This host has no plugin state store.");

    public IPluginScheduler Scheduler => _scheduler ?? throw new NotSupportedException("This host has no plugin scheduler.");

    public IPluginConfig Config { get; }

    public IPluginLogger Logger { get; }

    public IEventBus Events { get; }

    public ICommandRegistry Commands { get; }

    public IHttpRouteRegistry Http { get; }

    public IPluginDataAccess? Data { get; }

    /// <remarks>
    /// <see cref="IServiceProvider"/> (every host service, internals included) and the rest of <see cref="TrustedOnly"/>
    /// are handed out only to trusted plugins, the ones with <see cref="Data"/>: e.g. a compiled Discord bot built
    /// against the host.
    /// </remarks>
    public TService? GetHostService<TService>()
        where TService : class
        => TrustedOnly.Contains(typeof(TService)) && Data is null ? null : _hostServices.Get<TService>();

    public void PublishHostService<TService>(TService service)
        where TService : class
    {
        // The host's own services can never be replaced by a plugin; untrusted plugins also cannot
        // overwrite an already-registered plugin service.
        if (TrustedOnly.Contains(typeof(TService)) || HostViews.Contains(typeof(TService))
            || _hostServices.IsHostOwned<TService>()
            || typeof(TService).Assembly != typeof(IPluginContext).Assembly)
            throw new ArgumentException("A plugin can only publish a non-host service from TomYum.Plugins.Abstractions.", nameof(service));
        if (Data is null && _hostServices.IsRegistered<TService>())
            throw new InvalidOperationException($"Untrusted plugin cannot overwrite existing service '{typeof(TService).Name}'.");
        _hostServices.Register(service);
    }
}

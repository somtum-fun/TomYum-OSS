using TomYum.Plugins.Abstractions;

namespace TomYum.Server.Plugins;

/// <summary>Snapshot of one loaded plugin for <c>GET /_admin/plugins</c>.</summary>
public sealed record PluginInfo(
    string Id,
    string Name,
    string Version,
    string Authors,
    string Description,
    bool Trusted,
    string? Source,
    DateTimeOffset LoadedAt);

/// <summary>Result of loading, unloading, or hot-reloading a single plugin.</summary>
public sealed record PluginOperationResult(
    bool Ok,
    string? PluginId,
    string? Version,
    string? Source,
    string? Error = null);

/// <summary>Result of reloading every plugin in the plugins directory.</summary>
public sealed record PluginReloadAllResult(
    int Unloaded,
    int Loaded,
    IReadOnlyList<PluginInfo> Plugins,
    IReadOnlyList<string> Errors);

/// <summary>
/// Runtime hot-reload controller for TomYum plugins (backed by <see cref="PluginHostService"/>).
/// All operations are serialized so concurrent admin calls never race on the plugin table.
/// </summary>
public interface IPluginManager
{
    IReadOnlyList<PluginInfo> List();

    Task<PluginOperationResult> ReloadAsync(string pluginId, CancellationToken cancellationToken = default);

    Task<PluginOperationResult> UnloadAsync(string pluginId, CancellationToken cancellationToken = default);

    Task<PluginOperationResult> LoadAsync(string sourceName, CancellationToken cancellationToken = default);

    Task<PluginReloadAllResult> ReloadAllAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Tracks every <see cref="IDisposable"/> registration a plugin makes (event subscriptions,
/// chat commands, HTTP routes) so the host can guarantee complete teardown on hot-unload/reload
/// even if a plugin forgets to dispose one in <see cref="IPlugin.ShutdownAsync"/>.
/// </summary>
internal sealed class PluginRegistrationScope : IDisposable
{
    private readonly List<IDisposable> _handles = [];
    private readonly object _lock = new();
    private bool _disposed;

    public IDisposable Track(IDisposable handle)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                handle.Dispose();
                return handle;
            }
            _handles.Add(handle);
        }
        return handle;
    }

    public void Dispose()
    {
        IDisposable[] toDispose;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            toDispose = [.. _handles];
            _handles.Clear();
        }
        foreach (var h in toDispose)
        {
            try { h.Dispose(); }
#pragma warning disable CA1031
            catch { /* best-effort teardown */ }
#pragma warning restore CA1031
        }
    }
}

internal sealed class TrackedEventBus : IEventBus
{
    private readonly IEventBus _inner;
    private readonly PluginRegistrationScope _scope;

    public TrackedEventBus(IEventBus inner, PluginRegistrationScope scope)
    {
        _inner = inner;
        _scope = scope;
    }

    public IDisposable Subscribe<TEvent>(Func<TEvent, CancellationToken, Task> handler)
        where TEvent : IPluginEvent =>
        _scope.Track(_inner.Subscribe(handler));

    public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
        where TEvent : IPluginEvent =>
        _inner.PublishAsync(@event, cancellationToken);
}

internal sealed class TrackedCommandRegistry : ICommandRegistry
{
    private readonly ICommandRegistry _inner;
    private readonly PluginRegistrationScope _scope;

    public TrackedCommandRegistry(ICommandRegistry inner, PluginRegistrationScope scope)
    {
        _inner = inner;
        _scope = scope;
    }

    public IDisposable Register(
        string name,
        string description,
        Func<CommandInvocation, CancellationToken, Task<string?>> handler) =>
        _scope.Track(_inner.Register(name, description, handler));

    public IDisposable Register(
        string name,
        string description,
        Func<CommandInvocation, CancellationToken, Task<string?>> handler,
        CommandOptions options) =>
        _scope.Track(_inner.Register(name, description, handler, options));
}

internal sealed class TrackedHttpRouteRegistry : IHttpRouteRegistry
{
    private readonly IHttpRouteRegistry _inner;
    private readonly PluginRegistrationScope _scope;

    public TrackedHttpRouteRegistry(IHttpRouteRegistry inner, PluginRegistrationScope scope)
    {
        _inner = inner;
        _scope = scope;
    }

    public IDisposable Map(
        string method,
        string pattern,
        Func<PluginHttpRequest, CancellationToken, Task<PluginHttpResponse>> handler,
        bool requireAuth = false,
        string? subdomain = null) =>
        _scope.Track(_inner.Map(method, pattern, handler, requireAuth, subdomain));
}

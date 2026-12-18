using System.Collections.Concurrent;

namespace TomYum.Server.Plugins;

/// <summary>
/// Backs <see cref="TomYum.Plugins.Abstractions.IPluginContext.GetHostService{TService}"/>: a
/// type-keyed map of host services the server chooses to expose to plugins (e.g.
/// <see cref="TomYum.Plugins.Abstractions.IHostPlayerView"/>). The service type must live in
/// <c>TomYum.Plugins.Abstractions</c> so plugins can reference it.
/// </summary>
public sealed class HostServiceRegistry
{
    private readonly ConcurrentDictionary<Type, object> _services = new();
    private readonly ConcurrentDictionary<Type, byte> _hostOwned = new();

    /// <summary>Publishes <paramref name="instance"/> under <typeparamref name="TService"/>.</summary>
    public void Register<TService>(TService instance)
        where TService : class
    {
        ArgumentNullException.ThrowIfNull(instance);
        _services[typeof(TService)] = instance;
    }

    /// <summary>Publishes a host-owned service that no plugin may overwrite.</summary>
    public void RegisterHost<TService>(TService instance)
        where TService : class
    {
        _hostOwned[typeof(TService)] = 1;
        Register(instance);
    }

    /// <summary>Whether <typeparamref name="TService"/> is owned by the host.</summary>
    public bool IsHostOwned<TService>() => _hostOwned.ContainsKey(typeof(TService));

    /// <summary>Whether any service is already registered under <typeparamref name="TService"/>.</summary>
    public bool IsRegistered<TService>() => _services.ContainsKey(typeof(TService));

    /// <summary>Resolves a published host service, or <c>null</c> when none is registered.</summary>
    public TService? Get<TService>()
        where TService : class
        => _services.TryGetValue(typeof(TService), out var service) ? (TService)service : null;
}

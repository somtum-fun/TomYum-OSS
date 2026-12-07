using TomYum.Server.Bancho;

namespace TomYum.Server.Cluster;

/// <summary>
/// Joins this node's bancho to the cluster's other nodes (docs/scaling.md, slice 2): clears what this node had
/// listed before a restart, takes the other nodes' broadcasts and messages (<see cref="PlayerRegistry.ListenToCluster"/>),
/// answers a login elsewhere that would replace one of this node's sessions (<see cref="BanchoLoginHandler.MayReplace"/>),
/// and keeps this node's players listed. Does nothing with the cluster off.
/// </summary>
public sealed class BanchoClusterLink : BackgroundService
{
    private readonly PlayerRegistry _registry;
    private readonly ClusterBus _bus;
    private readonly OnlineDirectory _directory;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _time;
    private readonly ILogger<BanchoClusterLink> _logger;

    /// <summary>The link for this node.</summary>
    public BanchoClusterLink(PlayerRegistry registry, ClusterBus bus, OnlineDirectory directory, IServiceProvider services,
        TimeProvider time, ILogger<BanchoClusterLink> logger)
    {
        _registry = registry;
        _bus = bus;
        _directory = directory;
        _services = services;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc />
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_bus.Enabled)
        {
            await _directory.ClearOwnAsync(cancellationToken).ConfigureAwait(false);
            // Sessions made before this ran (they were listed, then cleared with the old ones).
            foreach (var player in _registry.AllSessions)
                _registry.Publish(player);
            _registry.ListenToCluster();
            _services.GetService<ChannelRegistry>()?.ListenToCluster();
            if (_services.GetService<ChannelRegistry>() is { } lockChannels)
                ChannelLocks.Listen(lockChannels, _registry, _logger);
            TomYum.Server.Bancho.Packets.Spectate.SpectatorCluster.Listen(_registry);
            _services.GetService<TomYum.Server.Admin.Maintenance>()?.ListenToCluster();
            _services.GetService<TomYum.Server.Beatmaps.BeatmapService>()?.ListenToCluster(_bus);
            _bus.Handle(TomYum.Server.Achievements.CustomMedals.RefreshKind, _ => _services.GetService<TomYum.Server.Achievements.CustomMedals>()?.Invalidate());
            if (_services.GetService<MatchCluster>() is { Enabled: true } rooms)
            {
                await rooms.ClearOwnAsync().ConfigureAwait(false);
                rooms.Listen(_registry, _services.GetRequiredService<ChannelRegistry>(), _services.GetRequiredService<MatchRegistry>(), _services);
            }
            _bus.Answer(BanchoLoginHandler.ReplaceKind, ReplaceAsync);
            // PMs for this node's players from players elsewhere.
            _bus.Handle(TomYum.Server.Bancho.Packets.SendPrivateMessageHandler.ClusterKind, m =>
            {
                if (m.Text is { } json && System.Text.Json.JsonSerializer.Deserialize<TomYum.Server.Bancho.Packets.SendPrivateMessageHandler.ClusterPm>(json) is { } pm)
                    TomYum.Server.Bancho.Packets.SendPrivateMessageHandler.DeliverFromCluster(_registry, _services.GetService<ChatLog>(), m.UserId, pm);
            });
            // Changes another node made, for this node's sessions and caches.
            _bus.Handle(TomYum.Server.Admin.UserModerationSync.RefreshKind, m => InScope(m, (sp, ct) =>
                sp.GetService<TomYum.Server.Admin.UserModerationSync>() is { } sync ? sync.ApplyFromClusterAsync(m.UserId, ct) : Task.CompletedTask));
            _bus.Handle(TomYum.Server.OsuWeb.OsuWebPerformanceSync.StatsKind, m => InScope(m, (sp, ct) =>
                _registry.GetByUserId(m.UserId) is not null
                && int.TryParse(m.Text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var mode)
                && sp.GetService<TomYum.Server.OsuWeb.OsuWebPerformanceSync>() is { } performance
                    ? performance.RefreshPresenceAsync(m.UserId, mode, ct)
                    : Task.CompletedTask));
        }
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    // Runs a message's work in its own scope, off the bus's queue (it may wait on the database).
    private void InScope(ClusterMessage message, Func<IServiceProvider, CancellationToken, Task> work) =>
        _ = Task.Run(async () =>
        {
            try
            {
                await using var scope = _services.CreateAsyncScope();
                await work(scope.ServiceProvider, CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // one failed message mustn't take the node down
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _logger.LogWarning(ex, "Cluster: a {Kind} message from {Node} failed here.", message.Kind, message.FromNode);
            }
        });

    /// <summary>A login on another node for one of this node's players: log them out here if the rule allows (Flag: yes).</summary>
    /// <param name="question">The asking node's question: the player, and the login's machine.</param>
    public async Task<ClusterMessage> ReplaceAsync(ClusterMessage question)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (_registry.GetByUserId(question.UserId) is not { } online)
            return question with { Flag = true }; // already gone
        if (string.Equals(question.Text, "irc", StringComparison.Ordinal) && !online.IsIrc)
            return question with { Flag = false };
        if (!BanchoLoginHandler.MayReplace(online, question.Text ?? string.Empty, _time.GetUtcNow()))
            return question with { Flag = false };
        _logger.LogInformation("Cluster: user {UserId} logged in on {Node}; their session here is logged out.", question.UserId, question.FromNode);
        await SessionEnd.LogOutAsync(online, _services, _logger, "relog").ConfigureAwait(false);
        return question with { Flag = true };
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_bus.Enabled)
            return;
        while (!stoppingToken.IsCancellationRequested)
        {
            _directory.Refresh();
            try
            {
                await Task.Delay(ClusterNodes.ReportEvery, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}

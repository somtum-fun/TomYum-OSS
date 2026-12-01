using StackExchange.Redis;

namespace TomYum.Server.Cluster;

/// <summary>
/// Which node runs the jobs that must run once in the whole cluster (<see cref="LeaderOnlyHostedService"/>):
/// rank history, backfills, pp reworks and the like, which write shared tables. The leader holds a Redis lock
/// (<see cref="LockKey"/>) and renews it every <see cref="RenewEvery"/>; a node that can't renew steps down
/// before its lease runs out, so two nodes never both think they lead. Another node takes over within
/// <see cref="Lease"/> of the leader dying. With the cluster off, this node always leads.
/// </summary>
public sealed class ClusterLeadership : BackgroundService
{
    /// <summary>The Redis key of the leader lock; its value is the leader's node id.</summary>
    public const string LockKey = "tomyum:cluster:leader";

    /// <summary>How long a lease lasts without being renewed.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    /// <summary>How often the leader renews (and others try to take) the lock.</summary>
    public static readonly TimeSpan RenewEvery = TimeSpan.FromSeconds(10);

    // A leader stops leading this long before its lease ends, in case its clock or Redis is slow.
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(5);

    private readonly ClusterOptions _options;
    private readonly IConnectionMultiplexer? _redis;
    private readonly TimeProvider _time;
    private readonly ILogger<ClusterLeadership> _logger;
    private readonly Lock _gate = new();
    private DateTimeOffset _leaseUntil = DateTimeOffset.MinValue;
    private bool _held;

    /// <summary>Leadership for this node.</summary>
    public ClusterLeadership(ClusterOptions options, TimeProvider time, ILogger<ClusterLeadership> logger, IConnectionMultiplexer? redis = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _time = time;
        _logger = logger;
        _redis = redis;
    }

    /// <summary>This node's id.</summary>
    public string NodeId => _options.ResolvedNodeId;

    /// <summary>Whether the cluster is on (else this node is alone and always leads).</summary>
    public bool Clustered => _options.Enabled && _redis is not null;

    /// <summary>Whether this node leads now.</summary>
    public bool IsLeader
    {
        get
        {
            if (!Clustered)
                return true;
            lock (_gate)
                return _held && _time.GetUtcNow() < _leaseUntil - Margin;
        }
    }

    /// <summary>Waits until this node leads.</summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    public async Task WaitUntilLeaderAsync(CancellationToken cancellationToken)
    {
        while (!IsLeader)
            await Task.Delay(TimeSpan.FromSeconds(1), _time, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Waits until this node no longer leads (never returns with the cluster off, until cancelled).</summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    public async Task WaitUntilNotLeaderAsync(CancellationToken cancellationToken)
    {
        while (IsLeader)
            await Task.Delay(TimeSpan.FromSeconds(1), _time, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One try to take or renew the lock (the loop calls it every <see cref="RenewEvery"/>).</summary>
    /// <param name="cancellationToken">Unused by Redis; for symmetry.</param>
    public async Task<bool> TickAsync(CancellationToken cancellationToken = default)
    {
        if (!Clustered)
            return true;
        cancellationToken.ThrowIfCancellationRequested();
        var db = _redis!.GetDatabase();
        bool held;
        lock (_gate)
            held = _held;
        var now = _time.GetUtcNow();
        bool ok;
        try
        {
            ok = held
                ? await db.LockExtendAsync(LockKey, NodeId, Lease).ConfigureAwait(false)
                : await db.LockTakeAsync(LockKey, NodeId, Lease).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            // Unknown: keep the current lease, which runs out on its own if Redis stays away.
            _logger.LogWarning(ex, "Cluster: couldn't reach Redis for the leader lock.");
            return IsLeader;
        }
        lock (_gate)
        {
            if (ok)
                _leaseUntil = now + Lease;
            if (ok != _held)
                _logger.LogInformation("Cluster: {Node} {Change}.", NodeId, ok ? "now leads" : "no longer leads");
            _held = ok;
        }
        return IsLeader;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Clustered)
            return;
        _logger.LogInformation("Cluster: node {Node} started.", NodeId);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // Whatever it was, the lease is renewed next tick (or runs out on its own and another node leads).
                _logger.LogWarning(ex, "Cluster: the leader lock tick failed.");
            }
            try
            {
                await Task.Delay(RenewEvery, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (!Clustered)
            return;
        bool held;
        lock (_gate)
        {
            held = _held;
            _held = false;
        }
        if (!held)
            return;
        try
        {
            // Hand over now rather than after the lease runs out.
            await _redis!.GetDatabase().LockReleaseAsync(LockKey, NodeId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            _logger.LogWarning(ex, "Cluster: couldn't release the leader lock; it runs out on its own.");
        }
    }
}

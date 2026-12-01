using StackExchange.Redis;

using TomYum.Domain.Enums;
using TomYum.Persistence.OsuWeb;
using TomYum.Server.Cluster;

namespace TomYum.Server.OsuWeb;

/// <summary>
/// The website's global ranks (<c>rank_score_index</c>), recomputed at most every <see cref="Every"/> per mode instead of
/// after every score: re-ranking a mode touches every player's row, so doing it per submission serialised score
/// submission on row locks and deadlocked with ppy's score processor. Code that changed someone's pp calls
/// <see cref="MarkDirty"/>; with the cluster on, the other nodes flag the mode in Redis and the leader re-ranks.
/// </summary>
public sealed class GlobalRankRefresh : BackgroundService
{
    /// <summary>How often a mode with changes is re-ranked.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(10);

    private const string DirtyKey = "tomyum:global-ranks:dirty";

    private readonly IServiceScopeFactory _scopes;
    private readonly ClusterLeadership? _leadership;
    private readonly IConnectionMultiplexer? _redis;
    private readonly TimeProvider _time;
    private readonly ILogger<GlobalRankRefresh> _logger;
    private readonly bool[] _dirty = new bool[GameMode.RelaxOffset];
    private readonly object _gate = new();

    public GlobalRankRefresh(IServiceScopeFactory scopes, TimeProvider time, ILogger<GlobalRankRefresh> logger,
        ClusterLeadership? leadership = null, IConnectionMultiplexer? redis = null)
    {
        _scopes = scopes;
        _time = time;
        _logger = logger;
        _leadership = leadership;
        _redis = redis;
    }

    /// <summary>Someone's pp or standing changed in <paramref name="mode"/> (a vanilla mode); its ranks are redone shortly.</summary>
    public void MarkDirty(int mode)
    {
        if (mode is < 0 || mode >= GameMode.RelaxOffset)
            return;
        lock (_gate)
            _dirty[mode] = true;
        if (_leadership is { Clustered: true, IsLeader: false } && _redis is not null)
        {
            try
            {
                _redis.GetDatabase().SetAdd(DirtyKey, mode, CommandFlags.FireAndForget);
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                _logger.LogDebug(ex, "Couldn't flag mode {Mode}'s ranks for the leader.", mode);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Every, _time);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Recomputing the website's global ranks failed; trying again in {Seconds} s.", Every.TotalSeconds);
            }
        }
    }

    /// <summary>One pass: re-ranks the modes flagged since the last (here, or by another node when this is the leader).</summary>
    public async Task<IReadOnlyList<int>> RunOnceAsync(CancellationToken cancellationToken)
    {
        var modes = new List<int>();
        lock (_gate)
        {
            for (var mode = 0; mode < _dirty.Length; mode++)
            {
                if (_dirty[mode])
                    modes.Add(mode);
                _dirty[mode] = false;
            }
        }

        if (_leadership is { Clustered: true } leadership)
        {
            // Only the leader re-ranks; the others' flags reach it through Redis.
            if (!leadership.IsLeader)
                return [];
            if (_redis is not null)
            {
                var flagged = await _redis.GetDatabase().SetPopAsync(DirtyKey, GameMode.RelaxOffset * 2).ConfigureAwait(false);
                foreach (var value in flagged)
                {
                    if (value.TryParse(out int mode) && mode >= 0 && mode < GameMode.RelaxOffset && !modes.Contains(mode))
                        modes.Add(mode);
                }
            }
        }
        if (modes.Count == 0)
            return modes;

        await using var scope = _scopes.CreateAsyncScope();
        var mirror = scope.ServiceProvider.GetRequiredService<OsuWebScoreMirror>();
        foreach (var mode in modes.Order())
        {
            try
            {
                await mirror.RecomputeGlobalRanksAsync(mode, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Try again next pass.
                lock (_gate)
                    _dirty[mode] = true;
                _logger.LogWarning(ex, "Recomputing mode {Mode}'s global ranks failed; trying again next pass.", mode);
            }
        }
        return modes;
    }
}

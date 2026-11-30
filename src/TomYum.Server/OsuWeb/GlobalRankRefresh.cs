using TomYum.Domain.Enums;
using TomYum.Persistence.OsuWeb;

namespace TomYum.Server.OsuWeb;

/// <summary>
/// The website's global ranks (<c>rank_score_index</c>), recomputed at most every <see cref="Every"/> per mode instead of
/// after every score: re-ranking a mode touches every player's row, so doing it per submission serialised score
/// submission on row locks and deadlocked with ppy's score processor. Code that changed someone's pp calls
/// <see cref="MarkDirty"/>.
/// </summary>
public sealed class GlobalRankRefresh : BackgroundService
{
    /// <summary>How often a mode with changes is re-ranked.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(10);

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger<GlobalRankRefresh> _logger;
    private readonly bool[] _dirty = new bool[GameMode.RelaxOffset];
    private readonly object _gate = new();

    public GlobalRankRefresh(IServiceScopeFactory scopes, TimeProvider time, ILogger<GlobalRankRefresh> logger)
    {
        _scopes = scopes;
        _time = time;
        _logger = logger;
    }

    /// <summary>Someone's pp or standing changed in <paramref name="mode"/> (a vanilla mode); its ranks are redone shortly.</summary>
    public void MarkDirty(int mode)
    {
        if (mode is < 0 || mode >= GameMode.RelaxOffset)
            return;
        lock (_gate)
            _dirty[mode] = true;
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

    /// <summary>One pass: re-ranks the modes flagged since the last.</summary>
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

using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TomYum.Domain.Entities;
using TomYum.Domain.Enums;
using TomYum.Persistence;

namespace TomYum.Server.Beatmaps;

/// <summary>
/// The pp line a play may reach before staff look at it (<c>Scores:Sanity</c>). A play over it isn't refused: the
/// held-scores queue keeps it hidden until staff approve it. Impossible plays are refused elsewhere
/// (<see cref="ScoreChecks"/>, osu-web's checks); this is for the possible-looking but extreme.
/// </summary>
public sealed class ScoreSanityOptions
{
    public const string Section = "Scores:Sanity";

    /// <summary>Off by default: no play is judged by its pp. Impossible values are refused either way (ScoreChecks).</summary>
    public bool Enabled { get; set; }

    /// <summary>A vanilla play above this many pp is held (0: no absolute line).</summary>
    public double MaxPp { get; set; } = 2_000;

    /// <summary>A Relax or Autopilot play above this many pp is held (0: no absolute line).</summary>
    public double MaxRelaxPp { get; set; } = 4_000;

    /// <summary>
    /// Lines for single modes, by gamemode token (<c>vn!std</c>, <c>rx!taiko</c>, <c>8</c>, <c>mania</c> …): the
    /// first that matches wins over <see cref="MaxPp"/> / <see cref="MaxRelaxPp"/>.
    /// </summary>
    public Dictionary<string, double> MaxPpByMode { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A play above this many times the mode's best visible play is held too (0: off). Only from
    /// <see cref="MinPp"/> up, so a new mode's first plays aren't all held.
    /// </summary>
    public double TopPlayFactor { get; set; } = 1.5;

    /// <summary>Under this many pp nothing is held by <see cref="TopPlayFactor"/>.</summary>
    public double MinPp { get; set; } = 500;
}

/// <summary>Why a play is held: a short code (<c>sanity.pp</c>) and a line for staff.</summary>
/// <param name="Code">The reason's code.</param>
/// <param name="Text">What staff read.</param>
public sealed record SanityReason(string Code, string Text);

/// <summary>The pp sanity line (<see cref="ScoreSanityOptions"/>): whether a play's pp is too far out to show before staff look.</summary>
public static class ScoreSanity
{
    /// <summary>The held reason's code for pp over the line.</summary>
    public const string PpCode = "sanity.pp";

    /// <summary>
    /// Why the play should be held for its pp, or null. Unusable pp (NaN, infinite, negative) is never held here:
    /// it's recorded as 0 before this (RoutingPerformanceCalculator).
    /// </summary>
    /// <param name="options">The lines.</param>
    /// <param name="gameMode">The play's gamemode (0-11, Relax/Autopilot folded in).</param>
    /// <param name="pp">The play's pp.</param>
    /// <param name="topPp">The mode's best visible play's pp, if known.</param>
    public static SanityReason? Extreme(ScoreSanityOptions options, int gameMode, double pp, double? topPp)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Enabled || !double.IsFinite(pp) || pp <= 0)
            return null;

        var mode = GameMode.ToShortName(gameMode);
        var cap = CapFor(options, gameMode);
        if (cap > 0 && pp > cap)
            return new SanityReason(PpCode, string.Create(CultureInfo.InvariantCulture, $"{pp:0.##} pp is over the {mode} line of {cap:0.##} pp."));

        if (options.TopPlayFactor > 0 && pp >= options.MinPp && topPp is { } top && double.IsFinite(top) && top > 0
            && pp > top * options.TopPlayFactor)
            return new SanityReason(PpCode, string.Create(CultureInfo.InvariantCulture,
                $"{pp:0.##} pp is over {options.TopPlayFactor:0.##}x the best {mode} play ({top:0.##} pp)."));
        return null;
    }

    /// <summary>The absolute line for <paramref name="gameMode"/> (0: none).</summary>
    public static double CapFor(ScoreSanityOptions options, int gameMode)
    {
        ArgumentNullException.ThrowIfNull(options);
        foreach (var (token, value) in options.MaxPpByMode)
        {
            if (GameMode.MatchesToken(token, gameMode))
                return value;
        }
        return gameMode >= 4 ? options.MaxRelaxPp : options.MaxPp;
    }
}

/// <summary>
/// The best visible play's pp in each gamemode, for <see cref="ScoreSanity.Extreme"/>: TomYum's own best scores that
/// count (not held, not off the board). Kept for five minutes; a failed lookup answers null (the factor rule then
/// doesn't apply, the absolute line still does).
/// </summary>
public sealed class ServerTopPp
{
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(5);
    private readonly IServiceScopeFactory _scopes;
    private readonly IMemoryCache _cache;
    private readonly ILogger<ServerTopPp> _log;

    public ServerTopPp(IServiceScopeFactory scopes, IMemoryCache cache, ILogger<ServerTopPp> log)
    {
        _scopes = scopes;
        _cache = cache;
        _log = log;
    }

    /// <summary>The best counted play's pp in <paramref name="gameMode"/>, or null (none, or the lookup failed).</summary>
    public async Task<double?> TopAsync(int gameMode, CancellationToken cancellationToken = default)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"sanity:top-pp:{gameMode}");
        if (_cache.TryGetValue(key, out double? cached))
            return cached;
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TomYumDbContext>();
            var top = await db.Scores.AsNoTracking()
                .Where(s => s.Mode == gameMode && s.Status == ScoreStatus.Best && !s.PpHeld && !s.OffBoard && s.Pp > 0)
                .MaxAsync(s => (double?)s.Pp, cancellationToken)
                .ConfigureAwait(false);
            _cache.Set(key, top, Keep);
            return top;
        }
#pragma warning disable CA1031 // the factor rule is best-effort; the absolute line doesn't need the lookup
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            _log.LogWarning(ex, "Couldn't look up the best {Mode} play for the pp sanity line", gameMode);
            return null;
        }
    }
}

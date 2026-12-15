using Microsoft.Extensions.Logging;

using TomYum.Domain.Enums;

namespace TomYum.Performance;

/// <summary>
/// The public <see cref="IPerformanceCalculator"/> seam. Derives the combined gamemode from the
/// request (ruleset + Relax/Autopilot mods) and dispatches to the backend the operator configured
/// for that mode, so e.g. vanilla can use the in-process official calculator while relax/autopilot
/// use an akatsuki-pp-rs sidecar. See ADR-0010.
/// </summary>
public sealed class RoutingPerformanceCalculator : IPerformanceCalculator, IAccuracyPerformance, IBeatmapDifficulty, IPartialPerformance
{
    private readonly PerformanceOptions _options;
    private readonly IPerformanceBackendRegistry _registry;
    private readonly ILogger<RoutingPerformanceCalculator> _log;

    public RoutingPerformanceCalculator(
        PerformanceOptions options,
        IPerformanceBackendRegistry registry,
        ILogger<RoutingPerformanceCalculator> log)
    {
        _options = options;
        _registry = registry;
        _log = log;
    }

    public async Task<double> CalculateAsync(PerformanceRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (LazerScoreJson.HasUnrankedRelaxSettings(request.LazerScore))
            return 0;
        var gameMode = GameMode.FromLegacyMods(request.RulesetId, request.Mods);
        var backend = ResolveBackendName(gameMode);

        _log.LogDebug("pp route: {ShortName} (gamemode {GameMode}) -> backend '{Backend}'",
            GameMode.ToShortName(gameMode), gameMode, backend);

        return Safe(await _registry.Resolve(backend).CalculateAsync(ForPp(request), cancellationToken).ConfigureAwait(false), request, backend);
    }

    /// <summary>
    /// A backend's pp as stored: NaN, infinite or negative (a calculator fault, or a play no formula expected) is
    /// recorded as 0, never written to a score or summed into a total.
    /// </summary>
    internal double Safe(double pp, PerformanceRequest request, string backend)
    {
        if (IsUsable(pp))
            return pp;
        _log.LogWarning("pp backend '{Backend}' gave {Pp} for beatmap {BeatmapId} ruleset {Ruleset} mods {Mods}; recording 0 pp",
            backend, pp, request.BeatmapId, request.RulesetId, request.Mods);
        return 0;
    }

    /// <summary>Whether a pp value can be stored and summed: finite and not negative.</summary>
    public static bool IsUsable(double pp) => double.IsFinite(pp) && pp >= 0;

    public Task<IReadOnlyList<double>?> ForAccuraciesAsync(int beatmapId, int rulesetId, int mods, IReadOnlyList<double> accuracies, CancellationToken cancellationToken = default) =>
        _registry.Resolve(ResolveBackendName(GameMode.FromLegacyMods(rulesetId, mods))) is IAccuracyPerformance backend
            ? backend.ForAccuraciesAsync(beatmapId, rulesetId, PpMods(rulesetId, mods), accuracies, cancellationToken)
            : Task.FromResult<IReadOnlyList<double>?>(null);

    public Task<double?> StarRatingAsync(int beatmapId, int rulesetId, int mods, CancellationToken cancellationToken = default) =>
        _registry.Resolve(ResolveBackendName(GameMode.FromLegacyMods(rulesetId, mods))) is IAccuracyPerformance backend
            ? backend.StarRatingAsync(beatmapId, rulesetId, PpMods(rulesetId, mods), cancellationToken)
            : Task.FromResult<double?>(null);

    public Task<double?> PartialAsync(PerformanceRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (LazerScoreJson.HasUnrankedRelaxSettings(request.LazerScore))
            return Task.FromResult<double?>(null);
        return _registry.Resolve(ResolveBackendName(GameMode.FromLegacyMods(request.RulesetId, request.Mods))) is IPartialPerformance backend
            ? backend.PartialAsync(ForPp(request), cancellationToken)
            : Task.FromResult<double?>(null);
    }

    public Task<BeatmapDifficulty?> DifficultyAsync(int beatmapId, int rulesetId, CancellationToken cancellationToken = default) =>
        _registry.Resolve(ResolveBackendName(GameMode.FromLegacyMods(rulesetId, 0))) is IBeatmapDifficulty backend
            ? backend.DifficultyAsync(beatmapId, rulesetId, cancellationToken)
            : Task.FromResult<BeatmapDifficulty?>(null);

    /// <summary>
    /// The mods the pp is worked out with: without Relax/Autopilot for the variants scored as
    /// vanilla (<see cref="PerformanceOptions.VanillaPp"/>), so their scores are worth what vanilla's are.
    /// </summary>
    /// <summary>
    /// <paramref name="request"/> as its pp is worked out: without Relax/Autopilot for the variants scored as
    /// vanilla, in the legacy bits and in a lazer play's own mods alike.
    /// </summary>
    private PerformanceRequest ForPp(PerformanceRequest request)
    {
        var mods = PpMods(request.RulesetId, request.Mods);
        return mods == request.Mods
            ? request
            : request with { Mods = mods, LazerScore = LazerScoreJson.WithoutMods(request.LazerScore, "RX", "AP") };
    }

    internal int PpMods(int rulesetId, int mods)
    {
        var gameMode = GameMode.FromLegacyMods(rulesetId, mods);
        if (!GameMode.UsesPpLeaderboard(gameMode))
            return mods;
        var asVanilla = (_options.VanillaPp ?? string.Empty)
            .Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(token => GameMode.MatchesToken(token, gameMode));
        return asVanilla ? mods & ~(RelaxBit | AutopilotBit) : mods;
    }

    private const int RelaxBit = 1 << 7;
    private const int AutopilotBit = 1 << 13;

    private string ResolveBackendName(int gameMode)
    {
        foreach (var route in _options.Routes)
        {
            if (string.IsNullOrWhiteSpace(route.Backend))
                continue;
            if (route.Modes.Exists(m => GameMode.MatchesToken(m, gameMode)))
                return route.Backend;
        }

        return _options.Default;
    }
}

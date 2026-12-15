using System.Text.Json;
using TomYum.Bancho;
using TomYum.Domain.Entities;
using TomYum.Domain.Enums;
using TomYum.Domain.Repositories;
using TomYum.Domain.Services;
using TomYum.Performance;
using TomYum.Persistence.OsuWeb;
using TomYum.Server.Bancho;
using TomYum.Server.Beatmaps;

namespace TomYum.Server.OsuWeb;

/// <summary>
/// Relax and Autopilot on lazer: ppy's score processor doesn't rank them, so lazer's RX plays
/// (osu!, taiko, catch) and AP plays (osu!) get nothing on the website. This takes them into
/// TomYum's relax/autopilot system, the same as a stable play: Akatsuki pp, the relax/autopilot
/// leaderboard (a new best when it's worth more pp), and the player's stats (plays, scores,
/// weighted pp and accuracy), with their in-game panel refreshed. It follows the website's scores and remembers how far it got (<see cref="OsuWebLazerRelax.MarkName"/>),
/// so nothing is taken twice; the first start begins at the newest score.
/// </summary>
public sealed class LazerRelaxImport : BackgroundService
{
    // Every second: ppy's score processor holds a Relax/Autopilot play until it's taken in here
    // (deploy/score-processor/TomYumRelaxWait.cs), so the game shows the play counted.
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly PlayerRegistry _players;
    private readonly ILogger<LazerRelaxImport> _logger;

    public LazerRelaxImport(IServiceScopeFactory scopes, PlayerRegistry players, ILogger<LazerRelaxImport> logger)
    {
        _scopes = scopes;
        _players = players;
        _logger = logger;
    }

    /// <summary>One pass; returns the plays taken in.</summary>
    public async Task<int> TickAsync(CancellationToken cancellationToken = default)
    {
        using var scope = _scopes.CreateScope();
        var services = scope.ServiceProvider;
        var website = services.GetRequiredService<OsuWebLazerRelax>();
        if (await website.MarkAsync(cancellationToken).ConfigureAwait(false) is not { } mark)
        {
            await website.SetMarkAsync(await website.NewestScoreIdAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            return 0;
        }

        var taken = 0;
        foreach (var play in await website.AfterAsync(mark, 100, cancellationToken).ConfigureAwait(false))
        {
            if (await TakeAsync(services, play, cancellationToken).ConfigureAwait(false))
                taken++;
            await website.SetMarkAsync(play.ScoreId, cancellationToken).ConfigureAwait(false);
        }
        return taken;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // a failed pass (database hiccup) is tried again; the plays wait
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _logger.LogWarning(ex, "Lazer relax: a pass failed; trying again shortly.");
            }
            await Task.Delay(Interval, stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>The stable counts for a lazer play's statistics (as osu!'s own conversion counts them).</summary>
    public static (int N300, int N100, int N50, int NMiss, int NGeki, int NKatu) Counts(int ruleset, string data)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(data) ? "{}" : data);
        int Stat(string name) => document.RootElement.TryGetProperty("statistics", out var stats)
                                 && stats.TryGetProperty(name, out var value) && value.TryGetInt32(out var count) ? count : 0;
        return ruleset switch
        {
            // catch: fruits, drops, droplets; missed droplets are katu, missed drops are misses.
            2 => (Stat("great"), Stat("large_tick_hit"), Stat("small_tick_hit"), Stat("miss") + Stat("large_tick_miss"), 0, Stat("small_tick_miss")),
            _ => (Stat("great"), Stat("ok"), Stat("meh"), Stat("miss"), 0, 0),
        };
    }

    /// <summary>
    /// An osu! lazer play's slider ticks/repeats hit and slider ends hit, which its pp counts; null for
    /// other rulesets and for plays with Classic (scored as stable plays, as osu! does).
    /// </summary>
    public static (int LargeTickHits, int SliderEndHits)? SliderHits(int ruleset, string data)
    {
        if (ruleset != 0)
            return null;
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(data) ? "{}" : data);
        var root = document.RootElement;
        if (root.TryGetProperty("mods", out var mods) && mods.ValueKind == JsonValueKind.Array
            && mods.EnumerateArray().Any(m => m.TryGetProperty("acronym", out var acronym) && acronym.GetString() == "CL"))
            return null;
        int Stat(string name) => root.TryGetProperty("statistics", out var stats)
                                 && stats.TryGetProperty(name, out var value) && value.TryGetInt32(out var count) ? count : 0;
        return (Stat("large_tick_hit"), Stat("slider_tail_hit"));
    }

    /// <summary>
    /// The speed a rate mod (DT, NC, HT, DC) was set to, when the player set one (DT at 1.6x, say); null at
    /// the mod's usual speed. The stable bitmask only says "DT", which is 1.5x.
    /// </summary>
    public static double? SpeedChange(string data)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(data) ? "{}" : data);
        if (!document.RootElement.TryGetProperty("mods", out var list) || list.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var mod in list.EnumerateArray())
        {
            if (mod.TryGetProperty("acronym", out var acronym) && acronym.GetString() is "DT" or "NC" or "HT" or "DC"
                && mod.TryGetProperty("settings", out var settings) && settings.ValueKind == JsonValueKind.Object
                && settings.TryGetProperty("speed_change", out var speed) && speed.TryGetDouble(out var value))
                return value;
        }
        return null;
    }

    /// <summary>A play's score as it counts in a player's ranked and total score: a lazer play's as classic, a stable play's as it is.</summary>
    public static long ClassicScore(Score score)
    {
        ArgumentNullException.ThrowIfNull(score);
        return score.FromLazer
            ? TomYum.Performance.LazerScoreJson.Classic(score.LazerScore, GameMode.AsVanilla(score.Mode), score.ScoreValue)
            : score.ScoreValue;
    }

    /// <summary>The play's mods as the stable bitmask (the ones stable has; Classic and lazer-only ones are left out).</summary>
    public static Mods LegacyMods(string data)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(data) ? "{}" : data);
        var mods = Mods.None;
        if (document.RootElement.TryGetProperty("mods", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var mod in list.EnumerateArray())
            {
                if (mod.TryGetProperty("acronym", out var acronym) && NowPlaying.ParseAcronyms(acronym.GetString()) is { } known)
                    mods |= known;
            }
        }
        return mods;
    }

    /// <summary>Whether the play enabled a non-default unranked Relax setting (e.g. lazer master's <c>perfect_timing</c>).</summary>
    public static bool HasUnrankedRelaxSettings(string? data) =>
        LazerScoreJson.HasUnrankedRelaxSettings(data);

    private async Task<bool> TakeAsync(IServiceProvider services, LazerRelaxPlay play, CancellationToken cancellationToken)
    {
        var mods = LegacyMods(play.Data);
        if (!mods.HasFlag(Mods.Relax) && !(mods.HasFlag(Mods.Autopilot) && play.Ruleset == 0))
            return false;
        if (HasUnrankedRelaxSettings(play.Data))
        {
            await services.GetRequiredService<OsuWebLazerRelax>()
                .SetPpAsync(play.ScoreId, null, cancellationToken).ConfigureAwait(false);
            return false;
        }
        var gameMode = mods.ToGameMode(play.Ruleset);

        var beatmaps = services.GetRequiredService<IBeatmapRepository>();
        var beatmap = await beatmaps.GetByIdAsync((int)play.BeatmapId, cancellationToken).ConfigureAwait(false);
        if (beatmap is null)
        {
            _logger.LogInformation("Lazer relax: beatmap {BeatmapId} isn't known here; score {ScoreId} skipped.", play.BeatmapId, play.ScoreId);
            return false;
        }

        var (n300, n100, n50, nmiss, ngeki, nkatu) = Counts(play.Ruleset, play.Data);
        var speed = SpeedChange(play.Data);
        // Its own mods (settings and all) and judgements: its pp is worked out from these, as ppy's is.
        var lazerScore = TomYum.Performance.LazerScoreJson.FromScoreData(play.Data);
        var sliders = SliderHits(play.Ruleset, play.Data);
        var scores = services.GetRequiredService<IScoreRepository>();
        var ppValue = 0.0;
        // On a loved or qualified map: worked out the same, but only shown on and ranked by on the map's board
        // (Score.BoardPp), never awarded (nor put on the website score, whose page shows it greyed as "if ranked").
        var boardPpOnly = !beatmap.Status.AwardsRankedPp() && TomYum.Server.Admin.ScoreRecalculation.ShowsBoardPp(beatmap.Status, gameMode);
        if (play.Passed && (beatmap.Status.AwardsRankedPp() || boardPpOnly))
        {
            try
            {
                ppValue = await services.GetRequiredService<IPerformanceCalculator>().CalculateAsync(
                    new PerformanceRequest(beatmap.Id, play.Ruleset, (int)mods, (int)play.MaxCombo, n300, n100, n50, nmiss, ngeki, nkatu, Passed: true,
                        Lazer: sliders is not null, LargeTickHits: sliders?.LargeTickHits, SliderEndHits: sliders?.SliderEndHits,
                        SpeedChange: speed, LazerScore: lazerScore),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Lazer relax: pp for score {ScoreId} couldn't be worked out; recorded as 0.", play.ScoreId);
            }
        }

        var previous = await scores.GetPersonalBestAsync((int)play.UserId, beatmap.Md5, gameMode, cancellationToken).ConfigureAwait(false);
        // A pp rework in this mode: the play's pp waits until it's done (TomYum.Persistence.RankingPause).
        var held = play.Passed && TomYum.Persistence.RankingPause.IsPaused(gameMode);

        var value = play.LegacyTotalScore > 0 ? play.LegacyTotalScore : play.TotalScore;
        // As a stable submission's (GameMode.BeatsBest): more pp, or as much and more score. By pp alone, a loved
        // or unranked map's plays (all 0pp) never beat the first pass, however much better they were.
        var status = play.Passed
            ? (!held && (previous is null || GameMode.BeatsBest(gameMode, ppValue, value, GameMode.BoardPp(previous.Pp, previous.BoardPp), previous.ScoreValue)) ? ScoreStatus.Best : ScoreStatus.Submitted)
            : ScoreStatus.Failed;
        if (status == ScoreStatus.Best && previous is not null)
            await scores.MarkPreviousBestAsync((int)play.UserId, beatmap.Md5, gameMode, cancellationToken).ConfigureAwait(false);

        await scores.AddAsync(new Score
        {
            UserId = (int)play.UserId,
            BeatmapId = beatmap.Id,
            BeatmapMd5 = beatmap.Md5,
            Mode = gameMode,
            ScoreValue = value,
            MaxCombo = (int)play.MaxCombo,
            Count300 = n300,
            Count100 = n100,
            Count50 = n50,
            CountMiss = nmiss,
            CountGeki = ngeki,
            CountKatu = nkatu,
            Grade = play.Passed ? play.Grade : "F",
            Mods = (int)mods,
            Perfect = nmiss == 0 && play.Passed,
            Passed = play.Passed,
            Pp = boardPpOnly ? 0 : ppValue,
            BoardPp = boardPpOnly ? ppValue : 0,
            Status = status,
            SubmittedAt = new DateTimeOffset(DateTime.SpecifyKind(play.EndedAt, DateTimeKind.Utc)),
            FromLazer = true,
            OsuWebScoreId = play.ScoreId,
            LargeTickHits = sliders?.LargeTickHits,
            SliderEndHits = sliders?.SliderEndHits,
            SpeedChange = speed,
            LazerScore = lazerScore,
            PpHeld = held,
        }, cancellationToken).ConfigureAwait(false);
        await services.GetRequiredService<OsuWebLazerRelax>()
            .SetPpAsync(play.ScoreId, ppValue > 0 && !held && !boardPpOnly ? ppValue : null, cancellationToken).ConfigureAwait(false);

        var userStats = services.GetRequiredService<IUserStatsRepository>();
        var stats = await userStats.GetOrCreateAsync((int)play.UserId, gameMode, cancellationToken).ConfigureAwait(false);
        stats.PlayCount++;
        // A player's ranked and total score are classic, as osu! adds lazer plays to them (the play keeps its
        // standardised score: leaderboards send that, and lazer shows it as the player picks).
        var classic = TomYum.Performance.LazerScoreJson.Classic(lazerScore, play.Ruleset, value);
        stats.TotalScore += classic;
        if (status == ScoreStatus.Best)
        {
            stats.RankedScore = Math.Max(0, stats.RankedScore + classic - (previous is null ? 0 : ClassicScore(previous)));
            if (PerformanceTotals.Compute(await scores.GetBestPerformancesAsync((int)play.UserId, gameMode, cancellationToken).ConfigureAwait(false)) is { } totals)
            {
                stats.Pp = totals.Pp;
                stats.Accuracy = totals.Accuracy;
            }
        }
        stats = await userStats.UpdateAsync(stats, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Lazer relax: took score {ScoreId} ({Pp:0.##}pp, {Status}) into {Mode}.", play.ScoreId, ppValue, status, GameMode.ToShortName(gameMode));

        // A stable player online in that relax mode sees it (on another of the cluster's nodes: that node does it).
        if (_players.GetByUserId((int)play.UserId) is null)
            _players.Bus?.Send(new TomYum.Server.Cluster.ClusterMessage(OsuWebPerformanceSync.StatsKind, UserId: (int)play.UserId,
                Text: gameMode.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        else if (_players.GetByUserId((int)play.UserId) is { } player && player.Presence.GameMode == gameMode)
        {
            await new PresenceStats(userStats).FillAsync(player.Presence, player.UserId, gameMode, stats, cancellationToken).ConfigureAwait(false);
            var writer = new BanchoPacketWriter(128);
            LoginResponseBuilder.WriteStats(writer, player.Presence);
            _players.EnqueueAbout(player, writer.ToArray());
        }
        return true;
    }
}

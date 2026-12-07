using System.Globalization;

using Microsoft.EntityFrameworkCore;

using TomYum.Domain.Entities;
using TomYum.Domain.Enums;
using TomYum.Persistence;
using TomYum.Persistence.OsuWeb;

namespace TomYum.Server.Admin;

/// <summary>One player's counters in one mode, before and after <see cref="StatsBackfill"/>.</summary>
public sealed record StatsBackfillRow(int UserId, int Mode, bool NewRow,
    int PlayCountBefore, int PlayCount, long TotalScoreBefore, long TotalScore, long RankedScoreBefore, long RankedScore);

/// <summary>
/// Fills in play count, total and ranked score (and, on the website, the level that follows) for players whose stats
/// have pp but no counters: a bancho.py import (2026-10-12) wrote their pp and nothing else, and counters only grow
/// with new plays. Rebuilt from TomYum's scores: every play counts, ranked score is the best scores'
/// (in Relax/Autopilot with lazer's, as there). The website's rows get the stable counters added (as score
/// submission adds them); pp is never changed. Safe to run again: a player already filled in isn't picked again,
/// and the website gets only what changed.
/// </summary>
public sealed class StatsBackfill(TomYumDbContext db, OsuWebDbContext osuWeb, OsuWebScoreMirror mirror, ILogger<StatsBackfill> logger)
{
    private sealed record Pair(int UserId, int Mode);

    private sealed record WebStats(double Pp, double Accuracy);

    /// <summary>Who needs it, and what they'd get; written only with <paramref name="apply"/>.</summary>
    public async Task<IReadOnlyList<StatsBackfillRow>> RunAsync(bool apply, CancellationToken cancellationToken)
    {
        var pairs = new HashSet<Pair>();
        // The website's rows: pp without plays (osu!, taiko, catch, mania).
        for (var mode = 0; mode <= 3; mode++)
        {
            var table = OsuWebScores.StatsTable(mode); // from a fixed list, never from input
            var users = await osuWeb.Database.SqlQueryRaw<int>(
                    "SELECT CAST(user_id AS SIGNED) AS Value FROM `" + table + "` WHERE playcount = 0 AND rank_score > 0")
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var user in users)
                pairs.Add(new Pair(user, mode));
        }
        // TomYum's own: plays but no stats row, or one without plays (Relax and Autopilot live only here).
        var own = await db.Database.SqlQueryRaw<Pair>(
                "SELECT s.UserId AS UserId, s.Mode AS Mode FROM scores s LEFT JOIN user_stats u ON u.UserId = s.UserId AND u.Mode = s.Mode "
                + "WHERE u.UserId IS NULL OR u.PlayCount = 0 GROUP BY s.UserId, s.Mode")
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var pair in own)
            pairs.Add(pair);

        var rows = new List<StatsBackfillRow>();
        foreach (var (userId, mode) in pairs.OrderBy(p => p.UserId).ThenBy(p => p.Mode))
        {
            var vanilla = mode < GameMode.RelaxOffset;
            // Lazer's plays reach the website's rows through ppy's processor; only Relax/Autopilot keep them here.
            var plays = db.Scores.AsNoTracking().Where(s => s.UserId == userId && s.Mode == mode && (!vanilla || !s.FromLazer));
            var playCount = await plays.CountAsync(cancellationToken).ConfigureAwait(false);
            if (playCount == 0)
                continue; // nothing to count from
            var totalScore = await plays.SumAsync(s => s.ScoreValue, cancellationToken).ConfigureAwait(false);

            var stats = await db.UserStats.FirstOrDefaultAsync(s => s.UserId == userId && s.Mode == mode, cancellationToken).ConfigureAwait(false);
            var isNew = stats is null;
            stats ??= new UserStats { UserId = userId, Mode = mode };
            var before = (stats.PlayCount, stats.TotalScore, stats.RankedScore);

            if (vanilla)
            {
                stats.RankedScore = await plays.Where(s => s.Status == ScoreStatus.Best).SumAsync(s => s.ScoreValue, cancellationToken).ConfigureAwait(false);
                // pp and accuracy stay the website's (the processor's): copied so nothing writes another value back.
                if (stats.Pp <= 0 && await WebStatsAsync(userId, mode, cancellationToken).ConfigureAwait(false) is { } web)
                {
                    stats.Pp = web.Pp;
                    stats.Accuracy = (float)(web.Accuracy / 100.0);
                }
            }
            else
            {
                var pp = stats.Pp;
                await BestScoreStats.ApplyAsync(db, stats, cancellationToken).ConfigureAwait(false);
                if (!isNew && pp > 0)
                    stats.Pp = pp; // only the counters change for a row that has pp
            }
            stats.PlayCount = playCount;
            stats.TotalScore = totalScore;

            rows.Add(new StatsBackfillRow(userId, mode, isNew, before.PlayCount, stats.PlayCount, before.TotalScore, stats.TotalScore,
                before.RankedScore, stats.RankedScore));
            if (!apply)
            {
                db.ChangeTracker.Clear();
                continue;
            }
            if (isNew)
                db.UserStats.Add(stats);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            if (vanilla)
                await mirror.WriteStatsAsync(userId, mode, cancellationToken).ConfigureAwait(false);
        }

        if (apply)
            logger.LogInformation("Stats backfill: {Count} player-mode row(s) filled in.", rows.Count);
        return rows;
    }

    private async Task<WebStats?> WebStatsAsync(int userId, int mode, CancellationToken cancellationToken)
    {
        var table = OsuWebScores.StatsTable(mode);
        var found = await osuWeb.Database.SqlQueryRaw<WebStats>(
                "SELECT CAST(rank_score AS DOUBLE) AS Pp, CAST(accuracy_new AS DOUBLE) AS Accuracy FROM `" + table + "` WHERE user_id = {0}", userId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return found.Count > 0 ? found[0] : null;
    }
}

/// <summary><c>POST /_admin/stats/backfill?apply=true</c>: <see cref="StatsBackfill"/> (a dry run without <c>apply</c>).</summary>
public static class AdminStatsBackfillEndpoints
{
    public static void MapStatsBackfill(this RouteGroupBuilder admin)
    {
        ArgumentNullException.ThrowIfNull(admin);
        admin.MapPost("/stats/backfill", RunAsync);
    }

    internal static async Task<IResult> RunAsync(HttpContext context, TomYum.Domain.Repositories.IStaffLogRepository log, CancellationToken cancellationToken)
    {
        // Only with the website (osu-web mode): the stats it fills in are the website's.
        if (context.RequestServices.GetService<StatsBackfill>() is not { } backfill)
            return Results.NotFound(new { error = "Only with the website's database (osu-web mode)." });
        var apply = string.Equals(context.Request.Query["apply"], "true", StringComparison.OrdinalIgnoreCase);
        var rows = await backfill.RunAsync(apply, cancellationToken).ConfigureAwait(false);
        if (apply && rows.Count > 0)
            await log.AddAsync(new StaffLogEntry
            {
                CreatedAt = DateTime.UtcNow,
                ActorId = AdminEndpoints.ActorId(context),
                Action = "stats.backfill",
                Summary = string.Create(CultureInfo.InvariantCulture,
                    $"Stats backfill: play count, total and ranked score filled in for {rows.Select(r => r.UserId).Distinct().Count()} player(s), {rows.Count} mode row(s)."),
            }, cancellationToken).ConfigureAwait(false);
        return Results.Ok(new { applied = apply, rows });
    }
}

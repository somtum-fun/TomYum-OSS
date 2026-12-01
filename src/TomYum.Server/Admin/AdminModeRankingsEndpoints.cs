using Microsoft.EntityFrameworkCore;
using TomYum.Domain.Entities;
using TomYum.Domain.Enums;
using TomYum.Domain.Repositories;
using TomYum.Domain.Services;
using TomYum.Persistence;

namespace TomYum.Server.Admin;

/// <summary>A row of a Relax/Autopilot ranking.</summary>
/// <param name="UserId">The player.</param>
/// <param name="Pp">Their pp in the mode.</param>
/// <param name="Accuracy">Their accuracy.</param>
/// <param name="PlayCount">Their play count.</param>
/// <param name="RankedScore">Their ranked score.</param>
/// <param name="Ss">Best plays with SS (incl. silver).</param>
/// <param name="S">Best plays with S (incl. silver).</param>
/// <param name="A">Best plays with A.</param>
/// <param name="RankChange">
/// The newest daily rank snapshot's rank minus the one 30 days before it (positive: the player dropped); null when either
/// is missing, or on a ranking that isn't the whole pp one (by score, a country's, a player's friends').
/// </param>
public sealed record ModeRankingRow(int UserId, double Pp, double Accuracy, int PlayCount, long RankedScore, int Ss, int S, int A,
    int? RankChange = null);

/// <summary>
/// The website's rankings in Relax/Autopilot (it has none: TomYum keeps those stats): by pp or ranked
/// score, optionally one country's players or a player's friends; restricted players left out.
/// </summary>
public static class AdminModeRankingsEndpoints
{
    public static void MapModeRankings(this RouteGroupBuilder admin)
    {
        ArgumentNullException.ThrowIfNull(admin);
        admin.MapGet("/rankings/{mode:int}", GetAsync);
    }

    internal static async Task<IResult> GetAsync(
        int mode, string? sort, string? country, int? friendsOf, int? offset, int? limit,
        TomYumDbContext db, IUserRepository users, IFriendRepository friends, RestrictedUsers restricted, CancellationToken cancellationToken)
    {
        if (mode is < GameMode.RelaxOffset or > GameMode.AutopilotOffset + 3)
            return Results.BadRequest(new { error = "Only Relax (4-6) and Autopilot (8) are kept here." });

        var byScore = sort == "score";
        var hidden = restricted.Ids.ToHashSet();
        var rows = await db.UserStats.AsNoTracking()
            .Where(s => s.Mode == mode && (byScore ? s.RankedScore > 0 : s.Pp > 0))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var ranked = rows.Where(s => !hidden.Contains(s.UserId));
        if (RankingInactivity.CutoffUtc(DateTimeOffset.UtcNow) is { } cutoff)
        {
            // Inactive players (no score in the mode since the cutoff) are off the ranking.
            var cutoffAt = new DateTimeOffset(cutoff, TimeSpan.Zero);
            var active = (await db.Scores.AsNoTracking()
                    .Where(x => x.Mode == mode && x.SubmittedAt >= cutoffAt)
                    .Select(x => x.UserId).Distinct()
                    .ToListAsync(cancellationToken).ConfigureAwait(false))
                .ToHashSet();
            ranked = ranked.Where(s => active.Contains(s.UserId));
        }

        // Every country in the ranking (its country filter's choices), whatever this page is filtered to.
        var countries = new SortedSet<string>(StringComparer.Ordinal);
        var countryOf = new Dictionary<int, string?>();
        foreach (var stats in ranked)
        {
            var code = (await users.GetByIdAsync(stats.UserId, cancellationToken).ConfigureAwait(false))?.Country?.ToUpperInvariant();
            countryOf[stats.UserId] = code;
            if (!string.IsNullOrEmpty(code))
                countries.Add(code);
        }

        if (friendsOf is { } viewer)
        {
            var circle = (await friends.GetFriendIdsAsync(viewer, cancellationToken).ConfigureAwait(false)).Append(viewer).ToHashSet();
            ranked = ranked.Where(s => circle.Contains(s.UserId));
        }
        if (!string.IsNullOrEmpty(country))
        {
            ranked = ranked.Where(s => string.Equals(countryOf.GetValueOrDefault(s.UserId), country, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        var ordered = (byScore ? ranked.OrderByDescending(s => s.RankedScore) : ranked.OrderByDescending(s => s.Pp)).ToList();
        var page = ordered.Skip(Math.Max(0, offset ?? 0)).Take(Math.Clamp(limit ?? 50, 1, 100)).ToList();
        var ids = page.Select(s => s.UserId).ToList();
        var grades = await db.Scores.AsNoTracking()
            .Where(s => s.Mode == mode && s.Status == ScoreStatus.Best && ids.Contains(s.UserId))
            .GroupBy(s => new { s.UserId, s.Grade }).Select(g => new { g.Key.UserId, g.Key.Grade, Count = g.Count() })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        int Grades(int userId, params string[] names) => grades.Where(g => g.UserId == userId && names.Contains(g.Grade)).Sum(g => g.Count);

        // Rank arrows (the whole pp ranking only, like osu!'s): snapshot against the snapshot 30 days before it.
        IReadOnlyDictionary<int, int> changes = new Dictionary<int, int>();
        if (!byScore && string.IsNullOrEmpty(country) && friendsOf is null && ids.Count > 0)
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var latest = await db.ModeRankHistory.AsNoTracking()
                .Where(h => h.Mode == mode && h.Day <= today)
                .MaxAsync(h => (DateOnly?)h.Day, cancellationToken).ConfigureAwait(false);
            if (latest is { } day)
            {
                var before = day.AddDays(-RankChangeDays);
                var snapshots = await db.ModeRankHistory.AsNoTracking()
                    .Where(h => h.Mode == mode && (h.Day == day || h.Day == before) && ids.Contains(h.UserId))
                    .Select(h => new { h.UserId, h.Day, h.Rank })
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
                changes = RankChanges(
                    snapshots.Where(h => h.Day == day).ToDictionary(h => h.UserId, h => h.Rank),
                    snapshots.Where(h => h.Day == before).ToDictionary(h => h.UserId, h => h.Rank));
            }
        }

        return Results.Ok(new
        {
            total = ordered.Count,
            countries,
            rows = page.Select(s => new ModeRankingRow(s.UserId, s.Pp, s.Accuracy, s.PlayCount, s.RankedScore,
                Grades(s.UserId, "X", "XH"), Grades(s.UserId, "S", "SH"), Grades(s.UserId, "A"),
                changes.TryGetValue(s.UserId, out var change) ? change : null)),
        });
    }

    /// <summary>How far back a rank arrow looks: osu!'s 30 days.</summary>
    internal const int RankChangeDays = 30;

    /// <summary>Each player's rank now minus their rank then, for players in both snapshots.</summary>
    internal static IReadOnlyDictionary<int, int> RankChanges(IReadOnlyDictionary<int, int> now, IReadOnlyDictionary<int, int> then) =>
        now.Where(n => then.ContainsKey(n.Key)).ToDictionary(n => n.Key, n => n.Value - then[n.Key]);
}

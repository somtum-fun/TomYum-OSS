using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace TomYum.Persistence.OsuWeb;

/// <summary>A player's stats in one ruleset, as their website profile shows them.</summary>
public sealed record PlayerCard(
    int UserId,
    string Username,
    string Country,
    int Ruleset,
    double Pp,
    int? GlobalRank,
    int? CountryRank,
    double Accuracy,
    long PlayCount,
    long PlaySeconds,
    long RankedScore,
    long TotalScore,
    double Level,
    int MaxCombo,
    int CountSsh,
    int CountSs,
    int CountSh,
    int CountS,
    int CountA,
    bool IsRestricted,
    DateTime JoinedAt);

/// <summary>Where a new best landed on its map: its position, and who was #1 before (null: nobody).</summary>
public sealed record ScorePlacement(int Position, int? PreviousLeaderId);

/// <summary>A website score (stable or lazer) with its map, for listings and announcements.</summary>
public sealed record ScoreCard(
    ulong ScoreId,
    int UserId,
    string Username,
    int Ruleset,
    int BeatmapId,
    int BeatmapsetId,
    string Artist,
    string Title,
    string Version,
    string Creator,
    double StarRating,
    int BeatmapStatus,
    IReadOnlyList<string> Mods,
    double Accuracy,
    int MaxCombo,
    int BeatmapMaxCombo,
    string Grade,
    bool Passed,
    double? Pp,
    long TotalScore,
    long LegacyTotalScore,
    bool IsStable,
    int Great,
    int Ok,
    int Meh,
    int Miss,
    DateTime EndedAt,
    // How fast the map played (lazer's DT/HT keep the speed picked: OsuWebCommunity.ReadRate); null: unknown, or it changed during the play.
    double? Rate = null,
    // The score's data as the website keeps it (lazer: its mods with settings and judgements); null when unknown.
    string? Data = null)
{
    /// <summary>"Artist - Title (Mapper) [Version]", as lazer shows a map.</summary>
    public string MapName => string.IsNullOrEmpty(Creator) ? $"{Artist} - {Title} [{Version}]" : $"{Artist} - {Title} ({Creator}) [{Version}]";
}

/// <summary>A player on the ranking.</summary>
public sealed record RankingEntry(int Position, int UserId, string Username, string Country, double Pp, double Accuracy, long PlayCount);

/// <summary>A medal a player unlocked.</summary>
public sealed record MedalUnlock(int UserId, string Username, int MedalId, string Name, string Description, DateTime UnlockedAt);

/// <summary>A new account.</summary>
public sealed record NewPlayer(int UserId, string Username, string Country, DateTime JoinedAt);

/// <summary>
/// A step of a set's way to ranked on the website, for the BNs' channel: a nomination, a
/// disqualification, a nomination reset (<see cref="Type"/> is the <c>beatmapset_events</c> type) or
/// a hype (<c>hype</c>), with the post that came with it (a disqualification's reason, a hype's
/// message), if any.
/// </summary>
public sealed record ModdingEvent(ulong Id, string Type, int BeatmapsetId, int? UserId, string? Username, string? Message, DateTime CreatedAt);

/// <summary>A beatmap set's headline details.</summary>
public sealed record BeatmapsetCard(int BeatmapsetId, string Artist, string Title, string Creator, int Status, IReadOnlyList<string> Versions);

/// <summary>
/// Read-only queries over osu-web's database for the Discord bot: profiles, scores, rankings and
/// map leaderboards the way the website shows them (stable and lazer together), and the feeds of
/// new scores, medals and players it announces. Restricted players are left out everywhere except
/// their own profile lookups, like on the website.
/// </summary>
public sealed partial class OsuWebCommunity
{
    /// <summary>Statuses with a leaderboard: ranked, approved, qualified, loved.</summary>
    public static readonly IReadOnlySet<int> LeaderboardStatuses = new HashSet<int> { 1, 2, 3, 4 };

    private const string Visible = "u.user_type <> 1 AND u.user_warnings = 0";

    /// <summary>
    /// Not a lazer Relax/Autopilot play: those are on their own (pp) boards, not the map's leaderboard, so
    /// they neither place there nor count against the plays that do.
    /// </summary>
    private const string NotRelaxOrAutopilot =
        "JSON_SEARCH(s.data, 'one', 'RX', NULL, '$.mods[*].acronym') IS NULL AND JSON_SEARCH(s.data, 'one', 'AP', NULL, '$.mods[*].acronym') IS NULL";

    /// <summary>
    /// "Only plays with all of these mods": a SQL condition (one JSON_SEARCH per acronym, as parameters from
    /// <paramref name="firstParameter"/> on) and the values to pass. Acronyms are two capital letters or digits, at most 6;
    /// anything else is refused. None: no condition.
    /// </summary>
    internal static (string Sql, object[] Values) WithModsCondition(IReadOnlyCollection<string>? mods, int firstParameter)
    {
        if (mods is null || mods.Count == 0)
            return (string.Empty, []);
        var distinct = mods.Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count > 6 || distinct.Any(m => m is null || !System.Text.RegularExpressions.Regex.IsMatch(m, "^[A-Z0-9]{2}$")))
            throw new ArgumentException("withMods: at most 6 acronyms of two capital letters or digits.", nameof(mods));
        var sql = string.Concat(distinct.Select((_, i) => string.Create(CultureInfo.InvariantCulture,
            $" AND JSON_SEARCH(s.data, 'one', {{{firstParameter + i}}}, NULL, '$.mods[*].acronym') IS NOT NULL")));
        return (sql, distinct.Cast<object>().ToArray());
    }

    /// <summary>Whether the play has Relax or Autopilot (see <see cref="NotRelaxOrAutopilot"/>).</summary>
    public static bool IsRelaxOrAutopilot(ScoreCard score)
    {
        ArgumentNullException.ThrowIfNull(score);
        return score.Mods.Contains("RX") || score.Mods.Contains("AP");
    }

    private readonly OsuWebDbContext _db;

    private readonly IStarRatings? _stars;

    /// <param name="db">The website's database.</param>
    /// <param name="stars">Star ratings with mods (else cards show the map's own rating).</param>
    public OsuWebCommunity(OsuWebDbContext db, IStarRatings? stars = null)
    {
        _db = db;
        _stars = stars;
    }

    /// <summary>Finds a player by name (case-insensitive; <c>_</c> may stand for a space).</summary>
    public async Task<(int UserId, string Username)?> FindUserAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        var clean = name.Trim().ToLowerInvariant();
        if (clean.Length == 0)
            return null;

        var spaced = clean.Replace('_', ' ');
        var match = await _db.Users.AsNoTracking()
            .Where(u => u.UsernameClean == clean || u.UsernameClean == spaced)
            .OrderBy(u => u.UsernameClean == clean ? 0 : 1)
            .Select(u => new { u.UserId, u.Username })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (match is null && int.TryParse(clean, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            match = await _db.Users.AsNoTracking().Where(u => u.UserId == (uint)id)
                .Select(u => new { u.UserId, u.Username })
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }
        return match is null ? null : ((int)match.UserId, match.Username);
    }

    /// <summary>The ruleset the player has the most plays in (0 when they haven't played).</summary>
    public async Task<int> MainRulesetAsync(int userId, CancellationToken cancellationToken = default)
    {
        var best = (0, -1L);
        for (var ruleset = 0; ruleset < 4; ruleset++)
        {
            var sql = $"SELECT CAST(playcount AS SIGNED) AS Value FROM `{OsuWebScores.StatsTable(ruleset)}` WHERE user_id = {{0}}";
            var plays = (await _db.Database.SqlQueryRaw<long>(sql, userId).ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(-1);
            if (plays > best.Item2)
                best = (ruleset, plays);
        }
        return best.Item1;
    }

    /// <summary>The player's profile stats in <paramref name="ruleset"/>, or null when there's no such player.</summary>
    public async Task<PlayerCard?> GetPlayerAsync(int userId, int ruleset, CancellationToken cancellationToken = default)
    {
        var table = OsuWebScores.StatsTable(ruleset);
        var sql = $$"""
            SELECT u.user_id AS UserId, u.username AS Username, u.country_acronym AS Country,
              (u.user_type = 1 OR u.user_warnings <> 0) AS Restricted, u.user_regdate AS RegisteredAt,
              COALESCE(s.rank_score, 0) AS Pp, COALESCE(s.accuracy_new, 0) AS Accuracy,
              CAST(COALESCE(s.playcount, 0) AS SIGNED) AS PlayCount, COALESCE(s.total_seconds_played, 0) AS PlaySeconds,
              COALESCE(s.ranked_score, 0) AS RankedScore, COALESCE(s.total_score, 0) AS TotalScore,
              COALESCE(s.level, 1) AS Level, CAST(COALESCE(s.max_combo, 0) AS SIGNED) AS MaxCombo,
              CAST(COALESCE(s.xh_rank_count, 0) AS SIGNED) AS CountSsh, CAST(COALESCE(s.x_rank_count, 0) AS SIGNED) AS CountSs,
              CAST(COALESCE(s.sh_rank_count, 0) AS SIGNED) AS CountSh, CAST(COALESCE(s.s_rank_count, 0) AS SIGNED) AS CountS,
              CAST(COALESCE(s.a_rank_count, 0) AS SIGNED) AS CountA
            FROM phpbb_users u LEFT JOIN `{{table}}` s ON s.user_id = u.user_id
            WHERE u.user_id = {0}
            """;
        var row = (await _db.Database.SqlQueryRaw<PlayerRow>(sql, userId).ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        if (row is null)
            return null;

        int? globalRank = null, countryRank = null;
        // The rankings' inactivity rule (RankingInactivity), as on the website: an inactive player has no
        // rank, and only active players count above anyone.
        var active = RankingInactivity.SqlCondition("s.last_played", DateTimeOffset.UtcNow);
        // Table name from a fixed whitelist and the cutoff from RankingInactivity: nothing here is user text.
        var ownActiveSql = "SELECT COUNT(*) AS Value FROM `" + table + "` s WHERE s.user_id = {0}" + active;
        var ranked = row.Pp > 0 && !row.Restricted
            && (active.Length == 0 || await _db.Database.SqlQueryRaw<long>(ownActiveSql, userId)
                .SingleAsync(cancellationToken).ConfigureAwait(false) > 0);
        if (ranked)
        {
            // Compared in SQL against the player's own row: the column is a float, and a rounded copy
            // passed back in could rank the player below themselves.
            var above = $$"""
                SELECT COUNT(*) AS Value FROM `{{table}}` s JOIN phpbb_users u ON u.user_id = s.user_id
                WHERE {{Visible}} AND s.user_id <> {0} AND s.rank_score > (SELECT own.rank_score FROM `{{table}}` own WHERE own.user_id = {0}){{active}}
                """;
            globalRank = (int)(await _db.Database.SqlQueryRaw<long>(above, userId).SingleAsync(cancellationToken).ConfigureAwait(false)) + 1;
            countryRank = (int)(await _db.Database.SqlQueryRaw<long>(above + " AND u.country_acronym = {1}", userId, row.Country)
                .SingleAsync(cancellationToken).ConfigureAwait(false)) + 1;
        }

        return new PlayerCard(
            (int)row.UserId, row.Username, row.Country, ruleset, row.Pp, globalRank, countryRank, row.Accuracy,
            row.PlayCount, row.PlaySeconds, row.RankedScore, row.TotalScore, row.Level, (int)row.MaxCombo,
            (int)row.CountSsh, (int)row.CountSs, (int)row.CountSh, (int)row.CountS, (int)row.CountA,
            row.Restricted, DateTimeOffset.FromUnixTimeSeconds(row.RegisteredAt).UtcDateTime);
    }

    /// <summary>The player's latest scores in <paramref name="ruleset"/>, newest first (fails included).</summary>
    public Task<IReadOnlyList<ScoreCard>> GetRecentAsync(int userId, int ruleset, int count, CancellationToken cancellationToken = default) =>
        QueryScoresAsync(
            "s.user_id = {0} AND s.ruleset_id = {1}",
            "s.id DESC",
            [userId, ruleset],
            Math.Clamp(count, 1, 50),
            cancellationToken);

    /// <summary>
    /// The player's best pp plays in <paramref name="ruleset"/> (one per map), best first; with <c>withMods</c>,
    /// only plays that have all of those mods (see <see cref="WithModsCondition"/>).
    /// </summary>
    public Task<IReadOnlyList<ScoreCard>> GetBestAsync(int userId, int ruleset, int count, CancellationToken cancellationToken) =>
        GetBestAsync(userId, ruleset, count, null, cancellationToken);

    /// <inheritdoc cref="GetBestAsync(int, int, int, CancellationToken)"/>
    public async Task<IReadOnlyList<ScoreCard>> GetBestAsync(int userId, int ruleset, int count, IReadOnlyCollection<string>? withMods = null, CancellationToken cancellationToken = default)
    {
        var (modsSql, modValues) = WithModsCondition(withMods, 2);
        var scores = await QueryScoresAsync(
            "s.user_id = {0} AND s.ruleset_id = {1} AND s.passed = 1 AND s.ranked = 1 AND s.preserve = 1 AND s.pp IS NOT NULL" + modsSql,
            "s.pp DESC",
            [userId, ruleset, .. modValues],
            500,
            cancellationToken).ConfigureAwait(false);
        return scores.GroupBy(s => s.BeatmapId).Select(g => g.First()).Take(Math.Clamp(count, 1, 100)).ToList();
    }

    /// <summary>
    /// The player's profile banner as a path under the website's uploads (<c>uploads/default/</c>): their own upload
    /// (<c>user-profile-covers/{user}/{file}</c>) or the preset they picked (<c>user-cover-presets/{id}/{file}</c>), as
    /// osu-web's User\Cover has it; null without one.
    /// </summary>
    public async Task<string?> GetCoverPathAsync(int userId, CancellationToken cancellationToken = default)
    {
        var rows = await _db.Database.SqlQuery<CoverRow>(
                $"SELECT u.cover_preset_id AS PresetId, u.custom_cover_filename AS CustomFile, p.filename AS PresetFile FROM phpbb_users u LEFT JOIN user_cover_presets p ON p.id = u.cover_preset_id WHERE u.user_id = {userId}")
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (rows is not [var row])
            return null;
        if (row.PresetId is null && !string.IsNullOrEmpty(row.CustomFile))
            return string.Create(CultureInfo.InvariantCulture, $"user-profile-covers/{userId}/{row.CustomFile}");
        return row.PresetId is { } preset && !string.IsNullOrEmpty(row.PresetFile)
            ? string.Create(CultureInfo.InvariantCulture, $"user-cover-presets/{preset}/{row.PresetFile}")
            : null;
    }

    private sealed class CoverRow
    {
        public uint? PresetId { get; set; }
        public string? CustomFile { get; set; }
        public string? PresetFile { get; set; }
    }

    /// <summary>Every visible ranked player's pp in <paramref name="ruleset"/> (for the weekly "most improved").</summary>
    public async Task<IReadOnlyDictionary<int, double>> GetAllPpAsync(int ruleset, CancellationToken cancellationToken = default)
    {
        var sql = $"SELECT s.user_id AS UserId, s.rank_score AS Pp FROM `{OsuWebScores.StatsTable(ruleset)}` s JOIN phpbb_users u ON u.user_id = s.user_id WHERE {Visible} AND s.rank_score > 0";
        var rows = await _db.Database.SqlQueryRaw<PpRow>(sql).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.ToDictionary(r => (int)r.UserId, r => r.Pp);
    }

    private sealed class PpRow
    {
        public uint UserId { get; set; }
        public double Pp { get; set; }
    }

    /// <summary>How many visible players <paramref name="ruleset"/>'s ranking has (pp above 0 and active).</summary>
    public async Task<int> GetRankedCountAsync(int ruleset, CancellationToken cancellationToken = default)
    {
        var active = RankingInactivity.SqlCondition("s.last_played", DateTimeOffset.UtcNow);
        var sql = $"SELECT COUNT(*) AS Value FROM `{OsuWebScores.StatsTable(ruleset)}` s JOIN phpbb_users u ON u.user_id = s.user_id WHERE {Visible} AND s.rank_score > 0{active}";
        return (int)await _db.Database.SqlQueryRaw<long>(sql).SingleAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The top active players by pp in <paramref name="ruleset"/>, optionally in one country.</summary>
    public async Task<IReadOnlyList<RankingEntry>> GetRankingAsync(int ruleset, int count, string? country = null, CancellationToken cancellationToken = default)
    {
        var active = RankingInactivity.SqlCondition("s.last_played", DateTimeOffset.UtcNow);
        var sql = $$"""
            SELECT u.user_id AS UserId, u.username AS Username, u.country_acronym AS Country, s.rank_score AS Pp,
              s.accuracy_new AS Accuracy, CAST(s.playcount AS SIGNED) AS PlayCount
            FROM `{{OsuWebScores.StatsTable(ruleset)}}` s JOIN phpbb_users u ON u.user_id = s.user_id
            WHERE {{Visible}} AND s.rank_score > 0{{active}} AND ({0} = '' OR u.country_acronym = {0})
            ORDER BY s.rank_score DESC, u.user_id
            LIMIT {{Math.Clamp(count, 1, 50).ToString(CultureInfo.InvariantCulture)}}
            """;
        var rows = await _db.Database.SqlQueryRaw<RankingRow>(sql, (country ?? string.Empty).ToUpperInvariant())
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select((r, i) => new RankingEntry(i + 1, (int)r.UserId, r.Username, r.Country, r.Pp, r.Accuracy, r.PlayCount)).ToList();
    }

    /// <summary>
    /// A map's leaderboard: each player's best score by total score, as on the website (lazer's Relax and
    /// Autopilot plays are on their own boards, not this one).
    /// </summary>
    public Task<IReadOnlyList<ScoreCard>> GetBeatmapLeaderboardAsync(int beatmapId, int ruleset, int count, CancellationToken cancellationToken) =>
        GetBeatmapLeaderboardAsync(beatmapId, ruleset, count, null, cancellationToken);

    /// <inheritdoc cref="GetBeatmapLeaderboardAsync(int, int, int, CancellationToken)"/>
    public async Task<IReadOnlyList<ScoreCard>> GetBeatmapLeaderboardAsync(int beatmapId, int ruleset, int count, IReadOnlyCollection<string>? withMods = null, CancellationToken cancellationToken = default)
    {
        var (modsSql, modValues) = WithModsCondition(withMods, 2);
        var scores = await QueryScoresAsync(
            $"s.beatmap_id = {{0}} AND s.ruleset_id = {{1}} AND s.passed = 1 AND s.preserve = 1 AND {Visible} AND {NotRelaxOrAutopilot}" + modsSql,
            "s.total_score DESC, s.id",
            [beatmapId, ruleset, .. modValues],
            500,
            cancellationToken).ConfigureAwait(false);
        return scores.GroupBy(s => s.UserId).Select(g => g.First()).Take(Math.Clamp(count, 1, 50)).ToList();
    }

    /// <summary>A map's ruleset (its own mode) and whether it's on the website.</summary>
    public async Task<int?> GetBeatmapRulesetAsync(int beatmapId, CancellationToken cancellationToken = default)
    {
        var mode = await _db.Beatmaps.AsNoTracking().Where(b => b.BeatmapId == (uint)beatmapId)
            .Select(b => (int?)b.Playmode).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return mode;
    }

    public async Task<BeatmapsetCard?> GetBeatmapsetAsync(int beatmapsetId, CancellationToken cancellationToken = default)
    {
        var set = await _db.Beatmapsets.AsNoTracking().FirstOrDefaultAsync(s => s.BeatmapsetId == (uint)beatmapsetId, cancellationToken).ConfigureAwait(false);
        if (set is null)
            return null;
        var versions = await _db.Beatmaps.AsNoTracking().Where(b => b.BeatmapsetId == (uint)beatmapsetId)
            .OrderBy(b => b.Difficultyrating).Select(b => b.Version).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new BeatmapsetCard(beatmapsetId, set.Artist, set.Title, set.Creator, set.Approved, versions);
    }

    /// <summary>The <c>beatmapset_events</c> types announced to the BNs.</summary>
    public static readonly IReadOnlyList<string> ModdingEventTypes = ["nominate", "disqualify", "nomination_reset"];

    /// <summary>The newest <c>beatmapset_events</c> id and the newest hype's discussion id (where the BN feed starts).</summary>
    public async Task<(ulong Event, ulong Hype)> GetLatestModdingIdsAsync(CancellationToken cancellationToken = default)
    {
        var events = (await _db.Database.SqlQueryRaw<ulong?>("SELECT MAX(id) AS Value FROM beatmapset_events")
            .ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault() ?? 0;
        var hypes = (await _db.Database.SqlQueryRaw<ulong?>("SELECT MAX(id) AS Value FROM beatmap_discussions WHERE message_type = 4")
            .ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault() ?? 0;
        return (events, hypes);
    }

    /// <summary>Nominations, disqualifications and nomination resets after event <paramref name="afterId"/>, oldest first.</summary>
    public async Task<IReadOnlyList<ModdingEvent>> GetModdingEventsAfterAsync(ulong afterId, CancellationToken cancellationToken = default)
    {
        var rows = await _db.Database.SqlQueryRaw<ModdingRow>(
            """
            SELECT e.id AS Id, CAST(e.type AS CHAR) AS Type, e.beatmapset_id AS BeatmapsetId, e.user_id AS UserId, u.username AS Username,
              (SELECT p.message FROM beatmap_discussion_posts p
               WHERE p.beatmap_discussion_id = CASE WHEN JSON_VALID(e.comment)
                 THEN CAST(JSON_UNQUOTE(JSON_EXTRACT(e.comment, '$.beatmap_discussion_id')) AS UNSIGNED) END
                 AND p.deleted_at IS NULL
               ORDER BY p.id LIMIT 1) AS Message,
              COALESCE(e.created_at, UTC_TIMESTAMP()) AS CreatedAt
            FROM beatmapset_events e
            LEFT JOIN phpbb_users u ON u.user_id = e.user_id
            WHERE e.id > {0} AND e.type IN ('nominate', 'disqualify', 'nomination_reset')
            ORDER BY e.id
            LIMIT 100
            """, afterId).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(r => r.ToEvent()).ToList();
    }

    /// <summary>Hypes (by visible players) after discussion <paramref name="afterId"/>, oldest first.</summary>
    public async Task<IReadOnlyList<ModdingEvent>> GetHypesAfterAsync(ulong afterId, CancellationToken cancellationToken = default)
    {
        var rows = await _db.Database.SqlQueryRaw<ModdingRow>(
            $$"""
            SELECT d.id AS Id, 'hype' AS Type, d.beatmapset_id AS BeatmapsetId, d.user_id AS UserId, u.username AS Username,
              (SELECT p.message FROM beatmap_discussion_posts p WHERE p.beatmap_discussion_id = d.id AND p.deleted_at IS NULL ORDER BY p.id LIMIT 1) AS Message,
              COALESCE(d.created_at, UTC_TIMESTAMP()) AS CreatedAt
            FROM beatmap_discussions d
            JOIN phpbb_users u ON u.user_id = d.user_id
            WHERE d.id > {0} AND d.message_type = 4 AND d.deleted_at IS NULL AND {{Visible}}
            ORDER BY d.id
            LIMIT 100
            """, afterId).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(r => r.ToEvent()).ToList();
    }

    private sealed class ModdingRow
    {
        public ulong Id { get; set; }
        public string Type { get; set; } = string.Empty;
        public uint BeatmapsetId { get; set; }
        public uint? UserId { get; set; }
        public string? Username { get; set; }
        public string? Message { get; set; }
        public DateTime CreatedAt { get; set; }

        public ModdingEvent ToEvent() => new(Id, Type, (int)BeatmapsetId, UserId is { } id ? (int)id : null, Username, Message, CreatedAt);
    }

    /// <summary>The newest website score id (where the announcement feed starts).</summary>
    public async Task<ulong> GetLatestScoreIdAsync(CancellationToken cancellationToken = default) =>
        await _db.Scores.AsNoTracking().MaxAsync(s => (ulong?)s.Id, cancellationToken).ConfigureAwait(false) ?? 0;

    /// <summary>One website score, whoever set it (restricted players' too: for staff tools), or null.</summary>
    public async Task<ScoreCard?> GetScoreCardAsync(ulong scoreId, CancellationToken cancellationToken = default) =>
        await QueryScoresAsync("s.id = {0}", "s.id", [scoreId], 1, cancellationToken).ConfigureAwait(false) is [var card, ..] ? card : null;

    /// <summary>Scores after <paramref name="afterId"/> by visible players, oldest first.</summary>
    public Task<IReadOnlyList<ScoreCard>> GetScoresAfterAsync(ulong afterId, int limit, CancellationToken cancellationToken = default) =>
        QueryScoresAsync($"s.id > {{0}} AND {Visible}", "s.id", [afterId], Math.Clamp(limit, 1, 500), cancellationToken);

    /// <summary>
    /// Whether <paramref name="score"/> took #1 on its map when it was set: it beats every earlier
    /// score by other visible players, and the #1 before it (if any) was someone else's.
    /// </summary>
    public async Task<bool> TookFirstPlaceAsync(ScoreCard score, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(score);
        // A Relax/Autopilot play has TomYum's leaderboards (by pp), not this one.
        if (!score.Passed || !LeaderboardStatuses.Contains(score.BeatmapStatus) || IsRelaxOrAutopilot(score))
            return false;

        var sql = $$"""
            SELECT s.user_id AS UserId, CAST(s.total_score AS SIGNED) AS TotalScore, s.id AS Id
            FROM scores s JOIN phpbb_users u ON u.user_id = s.user_id
            WHERE s.beatmap_id = {0} AND s.ruleset_id = {1} AND s.passed = 1 AND s.preserve = 1 AND s.ranked = 1 AND {{Visible}} AND s.id < {2} AND {{NotRelaxOrAutopilot}}
            ORDER BY s.total_score DESC, s.id
            """;
        var others = await _db.Database.SqlQueryRaw<LeaderRow>(sql, score.BeatmapId, score.Ruleset, score.ScoreId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (others.Any(o => o.UserId != (uint)score.UserId && o.TotalScore >= score.TotalScore))
            return false;
        // Sorted by score, then age: the first row is the #1 the new score replaces.
        return others.Count == 0 || others[0].UserId != (uint)score.UserId;
    }

    /// <summary>
    /// Where <paramref name="score"/> placed on its map's leaderboard when it was set: null when it
    /// isn't a leaderboard play or not the player's new best there; else its position among the
    /// players' bests (earlier equal scores go first) and who held #1 before it.
    /// </summary>
    public async Task<ScorePlacement?> GetPlacementAsync(ScoreCard score, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(score);
        if (!score.Passed || !LeaderboardStatuses.Contains(score.BeatmapStatus) || IsRelaxOrAutopilot(score))
            return null;

        var sql = $$"""
            SELECT s.user_id AS UserId, CAST(MAX(s.total_score) AS SIGNED) AS TotalScore, MIN(s.id) AS Id
            FROM scores s JOIN phpbb_users u ON u.user_id = s.user_id
            WHERE s.beatmap_id = {0} AND s.ruleset_id = {1} AND s.passed = 1 AND s.preserve = 1 AND {{Visible}} AND s.id < {2} AND {{NotRelaxOrAutopilot}}
            GROUP BY s.user_id
            """;
        var bests = await _db.Database.SqlQueryRaw<LeaderRow>(sql, score.BeatmapId, score.Ruleset, score.ScoreId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (bests.FirstOrDefault(b => b.UserId == (uint)score.UserId) is { } own && own.TotalScore >= score.TotalScore)
            return null;

        var others = bests.Where(b => b.UserId != (uint)score.UserId).ToList();
        var position = 1 + others.Count(b => b.TotalScore >= score.TotalScore);
        var leader = bests.OrderByDescending(b => b.TotalScore).ThenBy(b => b.Id).FirstOrDefault();
        return new ScorePlacement(position, leader is null ? null : (int)leader.UserId);
    }

    /// <summary>
    /// The maps where <paramref name="userId"/> is #1 in <paramref name="ruleset"/> (vanilla: the website's
    /// leaderboards, by score, earlier equal scores first): how many, and their plays there, the
    /// <paramref name="count"/> worth the most pp first.
    /// </summary>
    public async Task<(int Count, IReadOnlyList<ScoreCard> Top)> GetFirstPlacesAsync(int userId, int ruleset, int count, CancellationToken cancellationToken = default)
    {
        var statuses = string.Join(',', LeaderboardStatuses);
        var sql = $$"""
            SELECT ranked.Id AS Value FROM (
              SELECT best.user_id, best.Id, ROW_NUMBER() OVER (PARTITION BY best.beatmap_id ORDER BY best.total DESC, best.Id) AS place
              FROM (
                SELECT s.beatmap_id, s.user_id, MAX(s.total_score) AS total, MIN(s.id) AS Id
                FROM scores s JOIN phpbb_users u ON u.user_id = s.user_id JOIN osu_beatmaps b ON b.beatmap_id = s.beatmap_id
                WHERE s.ruleset_id = {0} AND s.passed = 1 AND s.preserve = 1 AND {{Visible}} AND {{NotRelaxOrAutopilot}} AND b.approved IN ({{statuses}})
                GROUP BY s.beatmap_id, s.user_id
              ) best
            ) ranked
            WHERE ranked.place = 1 AND ranked.user_id = {1}
            """;
        var firsts = await _db.Database.SqlQueryRaw<ulong>(sql, ruleset, userId).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (firsts.Count == 0)
            return (0, []);

        // Each map's best play of theirs (MIN(id) above is only the first of them).
        var maps = await QueryScoresAsync(
            "s.user_id = {0} AND s.ruleset_id = {1} AND s.passed = 1 AND s.preserve = 1 AND " + NotRelaxOrAutopilot
                + " AND s.beatmap_id IN (SELECT f.beatmap_id FROM scores f WHERE f.id IN (" + string.Join(',', firsts) + "))",
            "s.total_score DESC, s.id",
            [userId, ruleset],
            500,
            cancellationToken).ConfigureAwait(false);
        var top = maps.GroupBy(m => m.BeatmapId).Select(g => g.First())
            .OrderByDescending(m => m.Pp ?? 0).Take(Math.Clamp(count, 1, 50)).ToList();
        return (firsts.Count, top);
    }

    /// <summary>Whether <paramref name="userId"/> has an "achieved rank" activity entry on the map since <paramref name="since"/> (UTC).</summary>
    public async Task<bool> HasRankEventSinceAsync(int userId, int beatmapId, DateTime since, CancellationToken cancellationToken = default) =>
        await _db.Database.SqlQuery<long>(
                $"SELECT COUNT(*) AS Value FROM osu_events WHERE user_id = {userId} AND beatmap_id = {beatmapId} AND `date` >= {since} AND text LIKE '%achieved%rank #%'")
            .SingleAsync(cancellationToken).ConfigureAwait(false) > 0;

    /// <summary>When the oldest "achieved rank" activity entry was written (null: there's none).</summary>
    public async Task<DateTime?> FirstRankEventAtAsync(CancellationToken cancellationToken = default) =>
        (await _db.Database.SqlQueryRaw<DateTime?>("SELECT MIN(`date`) AS Value FROM osu_events WHERE text LIKE '%achieved%rank #%'")
            .ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault();

    /// <summary>Whether a one-off job named <paramref name="name"/> ran (marked in <c>osu_counts</c>).</summary>
    public async Task<bool> WasDoneAsync(string name, CancellationToken cancellationToken = default) =>
        await _db.Database.SqlQuery<long>($"SELECT COUNT(*) AS Value FROM osu_counts WHERE name = {name}").SingleAsync(cancellationToken).ConfigureAwait(false) > 0;

    public Task MarkDoneAsync(string name, CancellationToken cancellationToken = default) =>
        _db.Database.ExecuteSqlAsync($"INSERT INTO osu_counts (name, count) VALUES ({name}, 1) ON DUPLICATE KEY UPDATE count = 1", cancellationToken);

    /// <summary>
    /// Each player's avatar version: the upload time in the website's avatar file name (<c>4_1791962791.jpeg</c>),
    /// which changes with every new avatar; players without one aren't listed. Image caches that key on the link
    /// (Discord's) fetch an avatar again when its version is in the link.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, string>> GetAvatarVersionsAsync(CancellationToken cancellationToken = default)
    {
        var rows = await _db.Database.SqlQuery<AvatarRow>($"SELECT CAST(user_id AS SIGNED) AS UserId, user_avatar AS Avatar FROM phpbb_users WHERE user_avatar <> ''")
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var versions = new Dictionary<int, string>(rows.Count);
        foreach (var row in rows)
        {
            var name = Path.GetFileNameWithoutExtension(row.Avatar);
            var version = name[(name.IndexOf('_', StringComparison.Ordinal) + 1)..];
            if (version.Length > 0)
                versions[(int)row.UserId] = version;
        }
        return versions;
    }

    private sealed class AvatarRow
    {
        public long UserId { get; set; }

        public string Avatar { get; set; } = string.Empty;
    }

    /// <summary>
    /// Keeps a linked Discord account's name for the website (its "Connected profiles" and the profile's
    /// connections: the website's own Discord login writes it the same way). A Discord account another player
    /// had is left alone (false).
    /// </summary>
    public async Task<bool> SetDiscordNameAsync(int userId, ulong discordId, string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        var shown = name.Length > 100 ? name[..100] : name;
        var external = discordId.ToString(CultureInfo.InvariantCulture);
        try
        {
            await _db.Database.ExecuteSqlAsync(
                $"INSERT INTO tomyum_user_connections (user_id, kind, external_id, display_name, connected_at) VALUES ({userId}, 'discord', {external}, {shown}, UTC_TIMESTAMP()) ON DUPLICATE KEY UPDATE external_id = VALUES(external_id), display_name = VALUES(display_name)",
                cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbException)
        {
            return false;
        }
    }

    /// <summary>Whether ppy's score processor has handled the score (its pp and stats are final).</summary>
    public async Task<bool> IsProcessedAsync(ulong scoreId, CancellationToken cancellationToken = default) =>
        await _db.Database.SqlQuery<long>($"SELECT COUNT(*) AS Value FROM score_process_history WHERE score_id = {scoreId}")
            .SingleAsync(cancellationToken).ConfigureAwait(false) > 0;

    /// <summary>
    /// Fills in the player and the map of a score the website doesn't have (stable Relax and Autopilot
    /// stay in TomYum's own tables: <see cref="OsuWebScores.IsMirrored"/>), so it can be shown like the
    /// rest: the name and map fields come from the website, the star rating is worked out with the
    /// card's mods. Null when the player isn't visible (restricted, or a bot).
    /// </summary>
    /// <param name="card">The score, with its play filled in.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    public async Task<ScoreCard?> CompleteCardAsync(ScoreCard card, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(card);
        var rows = await _db.Database.SqlQueryRaw<CardContextRow>(
            $$"""
            SELECT u.username AS Username, COALESCE(b.beatmapset_id, 0) AS BeatmapsetId,
              COALESCE(bs.artist, '') AS Artist, COALESCE(bs.title, '') AS Title, COALESCE(b.version, '') AS Version,
              COALESCE(bs.creator, '') AS Creator, COALESCE(b.difficultyrating, 0) AS StarRating,
              CAST(COALESCE(b.playmode, 0) AS SIGNED) AS MapRuleset,
              COALESCE(b.approved, 0) AS BeatmapStatus, CAST(COALESCE(b.max_combo, 0) AS SIGNED) AS BeatmapMaxCombo
            FROM phpbb_users u
            LEFT JOIN osu_beatmaps b ON b.beatmap_id = {1}
            LEFT JOIN osu_beatmapsets bs ON bs.beatmapset_id = b.beatmapset_id
            WHERE u.user_id = {0} AND {{Visible}}
            """, card.UserId, card.BeatmapId).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (rows is not [var row, ..])
            return null;

        var completed = card with
        {
            Username = row.Username,
            BeatmapsetId = (int)row.BeatmapsetId,
            Artist = row.Artist,
            Title = row.Title,
            Version = row.Version,
            Creator = row.Creator,
            StarRating = row.StarRating,
            BeatmapStatus = row.BeatmapStatus,
            BeatmapMaxCombo = (int)row.BeatmapMaxCombo,
        };
        if (_stars is not null && completed.BeatmapId > 0 && (completed.Ruleset != row.MapRuleset || _stars.AffectsStarRating(completed.Mods))
            && await _stars.GetAsync(completed.BeatmapId, completed.Ruleset, completed.Mods, cancellationToken).ConfigureAwait(false) is { } stars)
        {
            completed = completed with { StarRating = stars };
        }
        return completed;
    }

    /// <summary>Which of <paramref name="userIds"/> are visible players (not restricted, not bots).</summary>
    /// <param name="userIds">The players to check.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public async Task<IReadOnlySet<int>> VisibleUsersAsync(IReadOnlyCollection<int> userIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        if (userIds.Count == 0)
            return new HashSet<int>();
        var ids = userIds.Select(id => (uint)id).ToList();
        var visible = await _db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.UserId) && u.UserType != 1 && !u.UserWarnings)
            .Select(u => u.UserId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return visible.Select(id => (int)id).ToHashSet();
    }

    /// <summary>Whether <paramref name="score"/> is the player's best pp on its map so far.</summary>
    public async Task<bool> IsPersonalBestPpAsync(ScoreCard score, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(score);
        if (score.Pp is not { } pp)
            return false;
        var higher = await _db.Scores.AsNoTracking().AnyAsync(s => s.UserId == (uint)score.UserId && s.BeatmapId == (uint)score.BeatmapId
            && s.RulesetId == (ushort)score.Ruleset && s.Id != score.ScoreId && s.Pp != null && s.Pp >= pp, cancellationToken).ConfigureAwait(false);
        return !higher;
    }

    /// <summary>Medals unlocked at or after <paramref name="since"/> by visible players, oldest first.</summary>
    public async Task<IReadOnlyList<MedalUnlock>> GetMedalsSinceAsync(DateTime since, CancellationToken cancellationToken = default)
    {
        var rows = await _db.Database.SqlQueryRaw<MedalRow>(
            $$"""
            SELECT ua.user_id AS UserId, u.username AS Username, ua.achievement_id AS MedalId, a.name AS Name,
              COALESCE(a.description, '') AS Description, ua.`date` AS UnlockedAt
            FROM osu_user_achievements ua
            JOIN osu_achievements a ON a.achievement_id = ua.achievement_id
            JOIN phpbb_users u ON u.user_id = ua.user_id
            WHERE ua.`date` >= {0} AND {{Visible}}
            ORDER BY ua.`date`, ua.user_id, ua.achievement_id
            LIMIT 200
            """, since).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(r => new MedalUnlock(r.UserId, r.Username, r.MedalId, r.Name, r.Description, DateTime.SpecifyKind(r.UnlockedAt, DateTimeKind.Utc))).ToList();
    }

    /// <summary>The newest medal unlock time (where the medal feed starts).</summary>
    public async Task<DateTime> GetLatestMedalTimeAsync(CancellationToken cancellationToken = default)
    {
        var latest = await _db.Database.SqlQueryRaw<DateTime?>("SELECT MAX(`date`) AS Value FROM osu_user_achievements")
            .SingleAsync(cancellationToken).ConfigureAwait(false);
        // Before any unlock: a date older than every possible one (and one MySQL accepts).
        return latest is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    }

    /// <summary>The newest account id (where the new-player feed starts).</summary>
    public async Task<int> GetLatestUserIdAsync(CancellationToken cancellationToken = default) =>
        (int)(await _db.Users.AsNoTracking().MaxAsync(u => (uint?)u.UserId, cancellationToken).ConfigureAwait(false) ?? 0);

    /// <summary>Accounts after <paramref name="afterId"/> (bots and banned accounts left out), oldest first.</summary>
    public async Task<IReadOnlyList<NewPlayer>> GetPlayersAfterAsync(int afterId, CancellationToken cancellationToken = default)
    {
        var rows = await _db.Users.AsNoTracking()
            .Where(u => u.UserId > (uint)afterId && u.UserType != 1 && !u.UserWarnings)
            .OrderBy(u => u.UserId)
            .Take(200)
            .Select(u => new { u.UserId, u.Username, u.CountryAcronym, u.UserRegdate, u.GroupId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var botGroup = await _db.Groups.AsNoTracking().Where(g => g.Identifier == "bot").Select(g => (uint?)g.GroupId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return rows.Where(r => r.GroupId != botGroup)
            .Select(r => new NewPlayer((int)r.UserId, r.Username, r.CountryAcronym, DateTimeOffset.FromUnixTimeSeconds(r.UserRegdate).UtcDateTime))
            .ToList();
    }

    /// <summary>How recently a player must have been seen to count as online (osu-web's <c>USER_ONLINE_WINDOW</c> default).</summary>
    public static readonly TimeSpan OnlineWindow = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Players the website shows as online (osu-web's <c>User::isOnline</c>: seen within
    /// <see cref="OnlineWindow"/>, presence not hidden). Lazer counts through its website API use.
    /// BanchoBot and restricted players are left out.
    /// </summary>
    public async Task<IReadOnlyList<(int UserId, string Username)>> GetOnlineAsync(CancellationToken cancellationToken = default) =>
        (await GetOnlineSinceAsync(cancellationToken).ConfigureAwait(false)).Select(o => (o.UserId, o.Username)).ToList();

    /// <summary>Names of these players, leaving out unknown, banned and restricted ones.</summary>
    public async Task<IReadOnlyDictionary<int, string>> GetVisibleNamesAsync(IReadOnlyCollection<int> userIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        if (userIds.Count == 0)
            return new Dictionary<int, string>();
        var ids = userIds.Select(id => (uint)id).ToList();
        return await _db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.UserId) && u.UserType != 1 && !u.UserWarnings)
            .ToDictionaryAsync(u => (int)u.UserId, u => u.Username, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Like <see cref="GetOnlineAsync"/>, with when each was last seen.</summary>
    public async Task<IReadOnlyList<(int UserId, string Username, DateTime LastSeen)>> GetOnlineSinceAsync(CancellationToken cancellationToken = default)
    {
        var since = DateTimeOffset.UtcNow.Add(-OnlineWindow).ToUnixTimeSeconds();
        var rows = await _db.Database.SqlQueryRaw<OnlineRow>(
            $$"""
            SELECT u.user_id AS UserId, u.username AS Username, CAST(u.user_lastvisit AS SIGNED) AS LastVisit FROM phpbb_users u
            WHERE u.user_lastvisit > {0} AND u.user_allow_viewonline = 1 AND u.user_id <> 1 AND {{Visible}}
            ORDER BY u.username
            LIMIT 500
            """, since).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(r => ((int)r.UserId, r.Username, DateTimeOffset.FromUnixTimeSeconds(r.LastVisit).UtcDateTime)).ToList();
    }

    private sealed class OnlineRow
    {
        public uint UserId { get; set; }
        public string Username { get; set; } = string.Empty;
        public long LastVisit { get; set; }
    }

    /// <summary>The player's osu-web group identifiers (<c>admin</c>, <c>gmt</c>, <c>nat</c>, <c>bng</c>, …).</summary>
    public async Task<IReadOnlySet<string>> GetGroupsAsync(int userId, CancellationToken cancellationToken = default)
    {
        var groups = await (from membership in _db.UserGroups.AsNoTracking()
                            join grp in _db.Groups.AsNoTracking() on membership.GroupId equals grp.GroupId
                            where membership.UserId == (uint)userId && grp.Identifier != null
                            select grp.Identifier!).ToListAsync(cancellationToken).ConfigureAwait(false);
        return groups.ToHashSet(StringComparer.Ordinal);
    }

    private async Task<IReadOnlyList<ScoreCard>> QueryScoresAsync(string where, string orderBy, object[] parameters, int limit, CancellationToken cancellationToken)
    {
        // Only fixed fragments from this class are spliced in; values go in as parameters.
        var sql = $$"""
            SELECT s.id AS ScoreId, s.user_id AS UserId, u.username AS Username, s.ruleset_id AS Ruleset,
              s.beatmap_id AS BeatmapId, COALESCE(b.beatmapset_id, 0) AS BeatmapsetId,
              COALESCE(bs.artist, '') AS Artist, COALESCE(bs.title, '') AS Title, COALESCE(b.version, '') AS Version,
              COALESCE(bs.creator, '') AS Creator, COALESCE(b.difficultyrating, 0) AS StarRating,
              CAST(COALESCE(b.playmode, 0) AS SIGNED) AS MapRuleset,
              COALESCE(b.approved, 0) AS BeatmapStatus, CAST(COALESCE(b.max_combo, 0) AS SIGNED) AS BeatmapMaxCombo,
              s.accuracy AS Accuracy, CAST(s.max_combo AS SIGNED) AS MaxCombo, s.`rank` AS Grade, s.passed AS Passed,
              s.pp AS Pp, CAST(s.total_score AS SIGNED) AS TotalScore, CAST(s.legacy_total_score AS SIGNED) AS LegacyTotalScore,
              (s.legacy_score_id IS NOT NULL) AS IsStable, CAST(s.data AS CHAR) AS Data, s.ended_at AS EndedAt
            FROM scores s
            JOIN phpbb_users u ON u.user_id = s.user_id
            LEFT JOIN osu_beatmaps b ON b.beatmap_id = s.beatmap_id
            LEFT JOIN osu_beatmapsets bs ON bs.beatmapset_id = b.beatmapset_id
            WHERE {{where}}
            ORDER BY {{orderBy}}
            LIMIT {{limit.ToString(CultureInfo.InvariantCulture)}}
            """;
        var rows = await _db.Database.SqlQueryRaw<ScoreRow>(sql, parameters).ToListAsync(cancellationToken).ConfigureAwait(false);
        var cards = new List<ScoreCard>(rows.Count);
        foreach (var row in rows)
        {
            var card = ToCard(row);
            // The stored rating is the map's own ruleset without mods: others need working out.
            if (_stars is not null && card.BeatmapId > 0 && (card.Ruleset != row.MapRuleset || _stars.AffectsStarRating(card.Mods))
                && await _stars.GetAsync(card.BeatmapId, card.Ruleset, card.Mods, cancellationToken).ConfigureAwait(false) is { } stars)
            {
                card = card with { StarRating = stars };
            }
            cards.Add(card);
        }
        return cards;
    }

    /// <summary>Mods that change a map's star rating.</summary>
    public static readonly IReadOnlySet<string> StarRatingMods = new HashSet<string>(StringComparer.Ordinal) { "EZ", "HR", "DT", "NC", "HT", "DC", "FL" };

    private static ScoreCard ToCard(ScoreRow row)
    {
        var (mods, great, ok, meh, miss) = ReadData(row.Data, row.IsStable, row.Ruleset);
        return new ScoreCard(
            row.ScoreId, (int)row.UserId, row.Username, row.Ruleset, (int)row.BeatmapId, (int)row.BeatmapsetId,
            row.Artist, row.Title, row.Version, row.Creator, row.StarRating, row.BeatmapStatus, mods,
            row.Accuracy, (int)row.MaxCombo, (int)row.BeatmapMaxCombo, row.Passed ? row.Grade : "F", row.Passed, row.Pp,
            row.TotalScore, row.LegacyTotalScore, row.IsStable, great, ok, meh, miss,
            DateTime.SpecifyKind(row.EndedAt, DateTimeKind.Utc), ReadRate(row.Data), row.Data);
    }

    /// <summary>
    /// How fast a score's map played, from its data: lazer's DT/NC and HT/DC keep the speed the
    /// player picked (<c>settings.speed_change</c>, 1.5× and 0.75× unless changed); 1 without them.
    /// Null when the speed changes during the play (Wind Up/Down, Adaptive Speed) or can't be read.
    /// </summary>
    public static double? ReadRate(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return 1.0;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("mods", out var modList) || modList.ValueKind != JsonValueKind.Array)
                return 1.0;

            var rate = 1.0;
            foreach (var mod in modList.EnumerateArray())
            {
                var acronym = mod.ValueKind == JsonValueKind.Object && mod.TryGetProperty("acronym", out var a) ? a.GetString()
                    : mod.ValueKind == JsonValueKind.String ? mod.GetString() : null;
                double? usual = acronym switch
                {
                    "DT" or "NC" => 1.5,
                    "HT" or "DC" => 0.75,
                    "WU" or "WD" or "AS" => double.NaN,
                    _ => null,
                };
                if (usual is not { } value)
                    continue;
                if (double.IsNaN(value))
                    return null;

                rate = mod.ValueKind == JsonValueKind.Object
                    && mod.TryGetProperty("settings", out var settings) && settings.ValueKind == JsonValueKind.Object
                    && settings.TryGetProperty("speed_change", out var speed) && speed.TryGetDouble(out var chosen)
                    ? chosen
                    : value;
            }
            return rate;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The mods and hit counts from a score's data. Classic is left out of a stable score's mods (it marks
    /// every one); a lazer play keeps it, as the player picked it. Slider ticks and ends only count as hits
    /// (and missed ticks as misses) in osu!catch, where they're droplets: elsewhere they aren't 100s or 50s.
    /// </summary>
    /// <param name="json">The score's data.</param>
    /// <param name="stable">Whether it's a stable score (null: unknown, as stable).</param>
    /// <param name="ruleset">The score's ruleset (null: unknown, ticks counted).</param>
    public static (IReadOnlyList<string> Mods, int Great, int Ok, int Meh, int Miss) ReadData(string? json, bool? stable = null, int? ruleset = null)
    {
        var mods = new List<string>();
        int great = 0, ok = 0, meh = 0, miss = 0;
        if (string.IsNullOrEmpty(json))
            return (mods, 0, 0, 0, 0);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.TryGetProperty("mods", out var modList) && modList.ValueKind == JsonValueKind.Array)
            {
                foreach (var mod in modList.EnumerateArray())
                {
                    var acronym = mod.ValueKind == JsonValueKind.Object && mod.TryGetProperty("acronym", out var a) ? a.GetString()
                        : mod.ValueKind == JsonValueKind.String ? mod.GetString() : null;
                    if (!string.IsNullOrEmpty(acronym) && (acronym != "CL" || stable == false))
                        mods.Add(acronym);
                }
            }
            if (root.TryGetProperty("statistics", out var statistics) && statistics.ValueKind == JsonValueKind.Object)
            {
                int Count(string name) => statistics.TryGetProperty(name, out var value) && value.TryGetInt32(out var n) ? n : 0;
                bool ticksAreHits = ruleset is null or 2;
                great = Count("great") + Count("perfect");
                ok = Count("ok") + Count("good") + (ticksAreHits ? Count("large_tick_hit") : 0);
                meh = Count("meh") + (ticksAreHits ? Count("small_tick_hit") : 0);
                miss = Count("miss") + (ticksAreHits ? Count("large_tick_miss") : 0);
            }
        }
        catch (JsonException)
        {
            // A score without readable data still shows, just without mods and hit counts.
        }
        return (mods, great, ok, meh, miss);
    }

    private sealed class PlayerRow
    {
        public uint UserId { get; set; }
        public string Username { get; set; } = string.Empty;
        public string Country { get; set; } = string.Empty;
        public bool Restricted { get; set; }
        public long RegisteredAt { get; set; }
        public double Pp { get; set; }
        public double Accuracy { get; set; }
        public long PlayCount { get; set; }
        public long PlaySeconds { get; set; }
        public long RankedScore { get; set; }
        public long TotalScore { get; set; }
        public double Level { get; set; }
        public long MaxCombo { get; set; }
        public long CountSsh { get; set; }
        public long CountSs { get; set; }
        public long CountSh { get; set; }
        public long CountS { get; set; }
        public long CountA { get; set; }
    }

    private sealed class RankingRow
    {
        public uint UserId { get; set; }
        public string Username { get; set; } = string.Empty;
        public string Country { get; set; } = string.Empty;
        public double Pp { get; set; }
        public double Accuracy { get; set; }
        public long PlayCount { get; set; }
    }

    private sealed class LeaderRow
    {
        public uint UserId { get; set; }
        public long TotalScore { get; set; }
        public ulong Id { get; set; }
    }

    private sealed class MedalRow
    {
        public int UserId { get; set; }
        public string Username { get; set; } = string.Empty;
        public int MedalId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public DateTime UnlockedAt { get; set; }
    }

    private sealed class CardContextRow
    {
        public string Username { get; set; } = string.Empty;
        public uint BeatmapsetId { get; set; }
        public string Artist { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string Creator { get; set; } = string.Empty;
        public double StarRating { get; set; }
        public long MapRuleset { get; set; }
        public int BeatmapStatus { get; set; }
        public long BeatmapMaxCombo { get; set; }
    }

    private sealed class ScoreRow
    {
        public ulong ScoreId { get; set; }
        public uint UserId { get; set; }
        public string Username { get; set; } = string.Empty;
        public int Ruleset { get; set; }
        public uint BeatmapId { get; set; }
        public uint BeatmapsetId { get; set; }
        public string Artist { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string Creator { get; set; } = string.Empty;
        public double StarRating { get; set; }

        public long MapRuleset { get; set; }
        public int BeatmapStatus { get; set; }
        public long BeatmapMaxCombo { get; set; }
        public double Accuracy { get; set; }
        public long MaxCombo { get; set; }
        public string Grade { get; set; } = string.Empty;
        public bool Passed { get; set; }
        public double? Pp { get; set; }
        public long TotalScore { get; set; }
        public long LegacyTotalScore { get; set; }
        public bool IsStable { get; set; }
        public string? Data { get; set; }
        public DateTime EndedAt { get; set; }
    }
}

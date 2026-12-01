using Microsoft.EntityFrameworkCore;
using MySqlConnector;

namespace TomYum.Persistence.OsuWeb;

/// <summary>An approved custom medal (osu-web's <c>tomyum_custom_medals</c>).</summary>
public sealed class CustomMedalRow
{
    /// <summary>Its id in <c>osu_achievements</c> (from <see cref="OsuWebCustomMedals.IdFloor"/> up).</summary>
    public int AchievementId { get; set; }

    /// <summary>The icon's file name (<c>custom-…</c>), without <c>.png</c>.</summary>
    public string Slug { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    /// <summary>The unlock rule (bancho.py's condition language, see TomYum's MedalRule).</summary>
    public string Rule { get; set; } = string.Empty;

    /// <summary>Map statuses it can be earned on, comma separated (bancho.py's numbers), or null for the default.</summary>
    public string? AllowedStatuses { get; set; }
}

/// <summary>A map's facts for custom medal rules, from the website's copy of the map.</summary>
public sealed class CustomMedalBeatmap
{
    public int BeatmapId { get; set; }

    public int SetId { get; set; }

    public string Artist { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public string Creator { get; set; } = string.Empty;

    /// <summary>osu-web's status (graveyard -2 … loved 4).</summary>
    public int Approved { get; set; }

    public int Mode { get; set; }

    public double Bpm { get; set; }

    public double Cs { get; set; }

    public double Od { get; set; }

    public double Ar { get; set; }

    public double Hp { get; set; }

    public double Stars { get; set; }

    public int TotalLength { get; set; }
}

/// <summary>A lazer play on the website, for custom medal rules.</summary>
public sealed class CustomMedalLazerScore
{
    public ulong ScoreId { get; set; }

    public uint UserId { get; set; }

    public uint BeatmapId { get; set; }

    public int Ruleset { get; set; }

    /// <summary>The score's JSON (mods, statistics).</summary>
    public string Data { get; set; } = string.Empty;

    public long MaxCombo { get; set; }

    public string Grade { get; set; } = string.Empty;

    public bool Passed { get; set; }

    /// <summary>0-1.</summary>
    public double Accuracy { get; set; }

    public double Pp { get; set; }

    public long TotalScore { get; set; }

    public long ElapsedSeconds { get; set; }
}

/// <summary>
/// Custom medals: players ask for them on the website, the medal team approves them, and TomYum
/// awards them (the website's <c>tomyum_custom_medals</c>; approved ones also have their
/// <c>osu_achievements</c> row, numbered from <see cref="IdFloor"/>).
/// </summary>
public sealed class OsuWebCustomMedals
{
    /// <summary>Custom medals are numbered from here in <c>osu_achievements</c>, clear of osu!'s own.</summary>
    public const int IdFloor = 100000;

    private readonly OsuWebDbContext _db;

    public OsuWebCustomMedals(OsuWebDbContext db)
    {
        _db = db;
    }

    /// <summary>The approved custom medals (none before the website has made the table).</summary>
    public async Task<IReadOnlyList<CustomMedalRow>> ApprovedAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await _db.Database.SqlQueryRaw<CustomMedalRow>(
                """
                SELECT achievement_id AS AchievementId, slug AS Slug, name AS Name, description AS Description,
                  `rule` AS `Rule`, allowed_statuses AS AllowedStatuses
                FROM tomyum_custom_medals
                WHERE status = 'approved' AND achievement_id IS NOT NULL
                ORDER BY achievement_id
                """).ToListAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.NoSuchTable)
        {
            return [];
        }
    }

    /// <summary>A map's facts (artist, BPM, CS …), or null when the website doesn't have it.</summary>
    public async Task<CustomMedalBeatmap?> BeatmapAsync(int beatmapId, CancellationToken cancellationToken = default) =>
        (await _db.Database.SqlQueryRaw<CustomMedalBeatmap>(
            """
            SELECT b.beatmap_id AS BeatmapId, b.beatmapset_id AS SetId, s.artist AS Artist, s.title AS Title, b.version AS Version,
              s.creator AS Creator, CAST(b.approved AS SIGNED) AS Approved, CAST(b.playmode AS SIGNED) AS Mode,
              CAST(b.bpm AS DOUBLE) AS Bpm, CAST(b.diff_size AS DOUBLE) AS Cs, CAST(b.diff_overall AS DOUBLE) AS Od,
              CAST(b.diff_approach AS DOUBLE) AS Ar, CAST(b.diff_drain AS DOUBLE) AS Hp, CAST(b.difficultyrating AS DOUBLE) AS Stars,
              CAST(b.total_length AS SIGNED) AS TotalLength
            FROM osu_beatmaps b JOIN osu_beatmapsets s ON s.beatmapset_id = b.beatmapset_id
            WHERE b.beatmap_id = {0}
            """, beatmapId).ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault();

    /// <summary>These website scores as lazer plays (stable copies left out: their medals are judged at submission).</summary>
    public async Task<IReadOnlyList<CustomMedalLazerScore>> LazerScoresAsync(IReadOnlyCollection<ulong> scoreIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scoreIds);
        if (scoreIds.Count == 0)
            return [];
        var ids = string.Join(',', scoreIds);
#pragma warning disable EF1002 // numbers only
        return await _db.Database.SqlQueryRaw<CustomMedalLazerScore>(
            $"""
            SELECT s.id AS ScoreId, s.user_id AS UserId, s.beatmap_id AS BeatmapId, CAST(s.ruleset_id AS SIGNED) AS Ruleset,
              CAST(s.data AS CHAR) AS Data, CAST(s.max_combo AS SIGNED) AS MaxCombo, s.`rank` AS Grade, s.passed AS Passed,
              CAST(s.accuracy AS DOUBLE) AS Accuracy, CAST(COALESCE(s.pp, 0) AS DOUBLE) AS Pp, CAST(s.total_score AS SIGNED) AS TotalScore,
              CAST(COALESCE(TIMESTAMPDIFF(SECOND, s.started_at, s.ended_at), 0) AS SIGNED) AS ElapsedSeconds
            FROM scores s
            WHERE s.id IN ({ids}) AND s.legacy_score_id IS NULL
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
#pragma warning restore EF1002
    }
}

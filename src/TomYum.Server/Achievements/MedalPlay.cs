namespace TomYum.Server.Achievements;

/// <summary>
/// One play as a custom medal's rule (<see cref="MedalRule"/>) sees it: bancho.py's <c>score</c> object
/// and <c>mode_vn</c>, with the same names and numbers (grade: N 0 … XH 9; mode: osu! 0-3, relax +4,
/// autopilot 8; map status: TomYum's, the same numbers as bancho.py's).
/// </summary>
public sealed class MedalPlay
{
    /// <summary>The play's id (0 when it has none, e.g. a failed lazer play).</summary>
    public long Id { get; init; }

    /// <summary>Mods, as osu!(stable)'s bits.</summary>
    public long Mods { get; init; }

    /// <summary>Star rating of the map in the ruleset played, with the mods (0 when unknown).</summary>
    public double StarRating { get; init; }

    /// <summary>Full combo.</summary>
    public bool Perfect { get; init; }

    public int MaxCombo { get; init; }

    public double Pp { get; init; }

    /// <summary>Accuracy in percent (0-100).</summary>
    public double Accuracy { get; init; }

    public long Score { get; init; }

    public int Count300 { get; init; }

    public int Count100 { get; init; }

    public int Count50 { get; init; }

    public int CountMiss { get; init; }

    public int CountGeki { get; init; }

    public int CountKatu { get; init; }

    /// <summary>The grade as bancho.py numbers it (N 0, F 1, D 2, C 3, B 4, A 5, S 6, SH 7, X 8, XH 9).</summary>
    public int Grade { get; init; }

    public bool Passed { get; init; }

    /// <summary>How long the play lasted, in milliseconds (0 when unknown).</summary>
    public long TimeElapsed { get; init; }

    /// <summary>The play's place on the map's leaderboard (0 when unknown).</summary>
    public int Rank { get; init; }

    /// <summary>The ruleset, vanilla 0-3.</summary>
    public int ModeVn { get; init; }

    /// <summary>bancho.py's mode: vanilla 0-3, relax 4-6, autopilot 8.</summary>
    public int Mode { get; init; }

    public MedalPlayBeatmap Beatmap { get; init; } = new();

    /// <summary>bancho.py's grade number for a grade letter (XH, X, SH, S, A, B, C, D; F for a fail).</summary>
    /// <param name="grade">The letter.</param>
    /// <returns>Its number (N, 0, for an unknown letter).</returns>
    public static int GradeNumber(string? grade) => grade?.ToUpperInvariant() switch
    {
        "XH" or "SSH" => 9,
        "X" or "SS" => 8,
        "SH" => 7,
        "S" => 6,
        "A" => 5,
        "B" => 4,
        "C" => 3,
        "D" => 2,
        "F" => 1,
        _ => 0,
    };

    /// <summary>bancho.py's mode number for a vanilla ruleset and mods.</summary>
    /// <param name="modeVn">The vanilla ruleset (0-3).</param>
    /// <param name="mods">Stable mod bits.</param>
    /// <returns>0-3, relax 4-7, autopilot 8-11.</returns>
    public static int ModeNumber(int modeVn, long mods) =>
        (mods & 128) != 0 ? modeVn + 4 : (mods & 8192) != 0 ? modeVn + 8 : modeVn;

    internal object? Get(string[] path)
    {
        if (path.Length == 1)
            return path[0] == "mode_vn" ? (long)ModeVn : this;

        return path[1] switch
        {
            "id" => Id,
            "mods" => Mods,
            "sr" => StarRating,
            "perfect" => Perfect,
            "max_combo" => (long)MaxCombo,
            "pp" => Pp,
            "acc" => Accuracy,
            "score" => Score,
            "n300" => (long)Count300,
            "n100" => (long)Count100,
            "n50" => (long)Count50,
            "nmiss" => (long)CountMiss,
            "ngeki" => (long)CountGeki,
            "nkatu" => (long)CountKatu,
            "grade" => (long)Grade,
            "passed" => Passed,
            "time_elapsed" => TimeElapsed,
            "rank" => (long)Rank,
            "mode" => (long)Mode,
            "bmap" when path.Length == 2 => Beatmap,
            "bmap" => Beatmap.Get(path[2]),
            _ => null,
        };
    }
}

/// <summary>The map of a <see cref="MedalPlay"/> (bancho.py's <c>score.bmap</c>).</summary>
public sealed class MedalPlayBeatmap
{
    public long Id { get; init; }

    public long SetId { get; init; }

    public string Artist { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public string Creator { get; init; } = string.Empty;

    /// <summary>The map's status on this server (bancho.py's numbers: pending 0, ranked 2, approved 3, qualified 4, loved 5).</summary>
    public int Status { get; init; }

    /// <summary>The map's own ruleset (0-3).</summary>
    public int Mode { get; init; }

    public double Bpm { get; init; }

    public double Cs { get; init; }

    public double Od { get; init; }

    public double Ar { get; init; }

    public double Hp { get; init; }

    /// <summary>The map's own star rating (no mods).</summary>
    public double Diff { get; init; }

    /// <summary>Length in seconds.</summary>
    public long TotalLength { get; init; }

    /// <summary>Whether the map is in an osu!dan course.</summary>
    public bool IsDan { get; init; }

    internal object? Get(string field) => field switch
    {
        "id" => Id,
        "set_id" => SetId,
        "artist" => Artist,
        "title" => Title,
        "version" => Version,
        "creator" => Creator,
        "status" => (long)Status,
        "mode" => (long)Mode,
        "bpm" => Bpm,
        "cs" => Cs,
        "od" => Od,
        "ar" => Ar,
        "hp" => Hp,
        "diff" => Diff,
        "total_length" => TotalLength,
        "is_dan" => IsDan,
        _ => null,
    };
}

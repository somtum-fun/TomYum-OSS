using TomYum.Server.Achievements;
using Xunit;

namespace TomYum.Server.Tests.Achievements;

/// <summary>
/// Custom medal rules read and judge like bancho.py's achievement conditions (its own tests'
/// conditions are the first cases here), so medals made there keep working.
/// </summary>
public class MedalRuleTests
{
    private static MedalPlay Play(
        long mods = 0, double acc = 98.5, bool perfect = true, int modeVn = 0, int nmiss = 0, int beatmapId = 2559287,
        int setId = 292301, string creator = "No0b", int status = 2, string grade = "S", double stars = 6.2) => new()
    {
        Id = 1,
        Mods = mods,
        Accuracy = acc,
        Perfect = perfect,
        ModeVn = modeVn,
        Mode = MedalPlay.ModeNumber(modeVn, mods),
        CountMiss = nmiss,
        MaxCombo = 1200,
        Pp = 312.5,
        Grade = MedalPlay.GradeNumber(grade),
        Passed = true,
        StarRating = stars,
        Beatmap = new MedalPlayBeatmap { Id = beatmapId, SetId = setId, Creator = creator, Status = status, Bpm = 180, Ar = 9.3, TotalLength = 125 },
    };

    [Theory]
    [InlineData("(score.mods & 1 == 0) and score.bmap.id == 2559287 and 85 <= score.acc")]
    [InlineData("(score.mods & 1 == 0) and score.bmap.creator == \"No0b\"")]
    [InlineData("score.mods & 16 and score.bmap.set_id == 292301 and score.nmiss == 1")]
    [InlineData("score.perfect and mode_vn == 0 and not score.mods & 1")]
    [InlineData("True")]
    [InlineData("score.grade >= 8 and score.bmap.bpm >= 180 and score.bmap.total_length > 120")]
    [InlineData("-score.acc < -50 or score.pp % 2 == 0")]
    public void Accepts_bancho_py_conditions(string rule) =>
        Assert.True(MedalRule.TryParse(rule, out _, out var error), error);

    [Theory]
    [InlineData("true")] // not a Python literal
    [InlineData("score.acc > 99 or undefined_name")] // hidden behind a short-circuit
    [InlineData("score.__class__")]
    [InlineData("score.acc.real")]
    [InlineData("__import__('os')")]
    [InlineData("score.acc ** 2 > 1")]
    [InlineData("score.acc in (1, 2)")]
    [InlineData("score.acc >")]
    [InlineData("None")]
    [InlineData("score.bmap.acc > 1")]
    [InlineData("score.acc / 2 > 1")]
    [InlineData("mode_vn.real")]
    [InlineData("")]
    [InlineData("score.acc > 1 and")]
    [InlineData("(score.acc > 1")]
    public void Refuses_everything_else(string rule) =>
        Assert.False(MedalRule.TryParse(rule, out _, out _));

    [Fact]
    public void Reads_every_built_in_bancho_py_medal()
    {
        // The medals in bancho.py's seed (its migrations/base.sql, 83 built in and 3 examples): all read here.
        var path = Path.Combine(AppContext.BaseDirectory, "Achievements", "BanchoPyConditions.txt");
        var rules = File.ReadAllLines(path).Where(l => l.Length > 0).ToList();
        Assert.Equal(86, rules.Count);
        Assert.All(rules, rule => Assert.True(MedalRule.TryParse(rule, out _, out var error), $"{rule}: {error}"));
    }

    [Theory]
    [InlineData("(", ")")]
    [InlineData("not ", "")]
    [InlineData("-", "")]
    public void Deep_nesting_is_refused_not_a_crash(string open, string close)
    {
        // Deeper than allowed but within the token limit: the depth limit refuses it.
        var rule = string.Concat(Enumerable.Repeat(open, 100)) + "score.acc" + string.Concat(Enumerable.Repeat(close, 100));
        Assert.False(MedalRule.TryParse(rule, out _, out var error));
        Assert.Contains("nested too deeply", error, StringComparison.Ordinal);

        // About 1000 levels fit in the length limit (enough to overflow the stack if it were read): refused too.
        var depth = (MedalRule.MaxLength - 20) / (open.Length + close.Length);
        var huge = string.Concat(Enumerable.Repeat(open, depth)) + "score.acc" + string.Concat(Enumerable.Repeat(close, depth));
        Assert.False(MedalRule.TryParse(huge, out _, out _));

        var fine = string.Concat(Enumerable.Repeat(open, MedalRule.MaxDepth)) + "score.acc" + string.Concat(Enumerable.Repeat(close, MedalRule.MaxDepth));
        Assert.True(MedalRule.TryParse(fine, out _, out _));
    }

    [Fact]
    public void A_long_chain_is_refused() =>
        Assert.False(MedalRule.TryParse(string.Join("&", Enumerable.Repeat("1", 900)), out _, out _));

    [Theory]
    [InlineData("(-9223372036854775807 - 1) % -1 == 0", true)] // long.MinValue % -1: 0, as in Python (.NET can throw)
    [InlineData("(score.mods - 9223372036854775807 - 1) % -1 == 0", true)]
    [InlineData("(-9223372036854775807 - 1) % -1", false)]
    [InlineData("9223372036854775807 * 9223372036854775807 + 9223372036854775807 > 0 or True", true)] // wraps, never throws
    public void Overflowing_numbers_never_throw(string rule, bool expected) =>
        Assert.Equal(expected, MedalRule.Parse(rule).Matches(Play()));

    [Fact]
    public void A_long_string_is_refused() =>
        Assert.False(MedalRule.TryParse($"score.bmap.title == \"{new string('a', 257)}\"", out _, out _));

    [Theory]
    [InlineData("(score.mods & 1 == 0) and score.bmap.id == 2559287 and 85 <= score.acc", 0, true)]
    [InlineData("(score.mods & 1 == 0) and score.bmap.id == 2559287 and 85 <= score.acc", 1, false)] // NoFail
    [InlineData("score.perfect and mode_vn == 0 and not score.mods & 1", 0, true)]
    [InlineData("score.perfect and mode_vn == 0 and not score.mods & 1", 1, false)]
    [InlineData("score.mods & 24 == 24", 24, true)] // HD+HR: & binds before ==, as in Python
    [InlineData("score.mods & 24 == 24", 8, false)]
    [InlineData("score.mods & 64 or score.mods & 512", 576, true)]
    [InlineData("score.mode == 4", 128, true)] // relax osu!
    public void Judges_mods_like_python(string rule, long mods, bool expected) =>
        Assert.Equal(expected, MedalRule.Parse(rule).Matches(Play(mods: mods)));

    [Theory]
    [InlineData("85 <= score.acc <= 99", true)] // chained
    [InlineData("90 < score.acc < 95", false)]
    [InlineData("score.grade == 6", true)] // S
    [InlineData("score.grade >= 8", false)]
    [InlineData("score.bmap.creator == 'No0b' and score.bmap.status == 2", true)]
    [InlineData("score.bmap.creator == \"someone\"", false)]
    [InlineData("score.sr >= 6 and score.bmap.ar > 9", true)]
    [InlineData("score.max_combo + 100 > 1250 and score.pp * 2 > 600", true)]
    [InlineData("score.bmap.artist < 5", false)] // a string and a number can't be ordered: false, not an error
    [InlineData("score.bmap.artist == 5", false)]
    [InlineData("score.pp % 0 == 1", false)]
    [InlineData("score.passed and score.nmiss == 0", true)]
    [InlineData("score.rank", false)] // unknown place: 0
    [InlineData("True", true)]
    [InlineData("False or score.perfect", true)]
    public void Judges_plays(string rule, bool expected) =>
        Assert.Equal(expected, MedalRule.Parse(rule).Matches(Play()));

    [Fact]
    public void Grades_and_modes_use_bancho_py_numbers()
    {
        Assert.Equal(9, MedalPlay.GradeNumber("XH"));
        Assert.Equal(8, MedalPlay.GradeNumber("X"));
        Assert.Equal(6, MedalPlay.GradeNumber("S"));
        Assert.Equal(1, MedalPlay.GradeNumber("F"));
        Assert.Equal(0, MedalPlay.GradeNumber("?"));
        Assert.Equal(5, MedalPlay.ModeNumber(1, 128));
        Assert.Equal(8, MedalPlay.ModeNumber(0, 8192));
        Assert.Equal(3, MedalPlay.ModeNumber(3, 0));
    }
}

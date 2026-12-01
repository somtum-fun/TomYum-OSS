using TomYum.Bancho;
using TomYum.Persistence.OsuWeb;
using TomYum.Server.Achievements;
using Xunit;

namespace TomYum.Server.Tests.Achievements;

/// <summary>Custom medals: who can earn them, on which maps, and lazer plays as rules see them.</summary>
public class CustomMedalsTests
{
    private static readonly int[] Leaderboards = [2, 3, 4, 5];
    private static readonly int[] PendingRankedLoved = [0, 2, 5];

    [Theory]
    [InlineData(true, 0, false, true)]
    [InlineData(false, 0, false, false)] // failed
    [InlineData(true, 0, true, false)] // restricted
    [InlineData(true, 2048, false, false)] // autoplay
    [InlineData(true, 128, false, true)] // relax counts, as on bancho.py
    public void Who_can_earn(bool passed, int mods, bool restricted, bool expected) =>
        Assert.Equal(expected, CustomMedals.CanEarn(passed, (Mods)mods, restricted));

    [Fact]
    public void Map_statuses_default_to_leaderboards_and_follow_the_setting()
    {
        Assert.Equal(Leaderboards, CustomMedals.ParseStatuses(null).Order());
        Assert.Equal(Leaderboards, CustomMedals.ParseStatuses(" , x").Order());
        Assert.Equal(PendingRankedLoved, CustomMedals.ParseStatuses("2,5, 0").Order());
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    [InlineData(3, 4)]
    [InlineData(4, 5)]
    [InlineData(0, 0)]
    [InlineData(-2, 0)]
    public void Website_statuses_become_bancho_py_numbers(int approved, int expected) =>
        Assert.Equal(expected, CustomMedals.StatusFromWebsite(approved));

    [Fact]
    public void A_lazer_play_reads_its_mods_and_counts()
    {
        var score = new CustomMedalLazerScore
        {
            ScoreId = 9,
            UserId = 5,
            BeatmapId = 77,
            Ruleset = 0,
            Data = """{"mods":[{"acronym":"HD"},{"acronym":"DT"}],"statistics":{"great":500,"ok":12,"meh":1,"miss":2},"maximum_statistics":{"great":515}}""",
            MaxCombo = 400,
            Grade = "A",
            Passed = true,
            Accuracy = 0.9712,
            Pp = 210,
        };
        var facts = LazerMedalJudge.Read(score.Data, (int)score.MaxCombo);
        var map = new CustomMedalBeatmap { BeatmapId = 77, SetId = 7, Creator = "mapper", Bpm = 200, Ar = 9, Stars = 5.5, Approved = 1 };

        var play = CustomMedals.LazerPlay(score, facts, map, CustomMedals.StatusFromWebsite(map.Approved));

        Assert.True(MedalRule.Parse("score.mods & 8 and score.mods & 64 and score.nmiss == 2 and score.n100 == 12").Matches(play));
        Assert.True(MedalRule.Parse("97 <= score.acc < 98 and score.grade == 5 and score.bmap.bpm == 200 and score.bmap.status == 2").Matches(play));
        Assert.False(MedalRule.Parse("score.perfect").Matches(play));
    }

    [Fact]
    public void Popup_text_never_breaks_the_reply()
    {
        var medal = new Medal(100001, "custom-1", "A+B/C|D", "line\nbreak", _ => false);
        Assert.Equal("custom-1+A&B-C-D+line break", MedalService.FormatAchievementsNew([medal]));
    }
}

using TomYum.Bancho;
using TomYum.Server.Beatmaps;
using Xunit;

namespace TomYum.Server.Tests;

/// <summary>
/// Touch Device on plays stable's own rule misses: a touchscreen on an Easy/Normal map, whose circles are close, on a
/// 2012 and a 2014 build (the owner's plays on dev, 2026-12-01: neither client nor server set it).
/// </summary>
public sealed class TouchTeleportTests
{
    private static string Frames(string fixture) =>
        LegacyScoreRules.Frames(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture)))!;

    private static TomYum.Performance.TouchLayout Layout(string fixture)
    {
        using var osu = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture));
        return TomYum.Performance.TouchLayoutProvider.Build(osu, 0);
    }

    [Theory]
    [InlineData("touch-b20121203.osr", "touch-5048692.osu", "b20121203")]
    [InlineData("touch-b20141222.osr", "touch-5048693.osu", "b20141222.6cuttingedge")]
    public void ATouchscreenOnCloseCircles_GetsTouchDevice(string replay, string map, string build)
    {
        var frames = Frames(replay);
        // What stable's rule saw: under its 11 taps, so neither the client nor the old check set it.
        Assert.True(LegacyScoreRules.TouchJumps(frames, Layout(map)) < 11);

        var (presses, teleports) = LegacyScoreRules.TeleportPresses(frames);
        Assert.True(teleports * 10 >= presses * 7, $"{teleports}/{presses}");
        var verdict = LegacyScoreRules.DecideTouch(0, ClientBuild.Parse(build), frames, Layout(map));
        Assert.Equal(TouchChange.Added, verdict.Change);
        Assert.NotEqual(0, verdict.Mods & (int)Mods.TouchDevice);
    }

    [Theory]
    [InlineData("mouse-26141.osr")]
    [InlineData("mouse-36911.osr")]
    public void AMouse_DoesNot(string replay)
    {
        var frames = Frames(replay);
        var (presses, teleports) = LegacyScoreRules.TeleportPresses(frames);
        Assert.True(presses >= 30 && teleports * 10 < presses, $"{teleports}/{presses}");
        Assert.False(LegacyScoreRules.IsTeleportTapping(frames));
    }

    [Fact]
    public void FewPresses_AreNotJudged()
    {
        // Nine presses, each a jump from a still cursor: too few to call.
        var parts = new List<string> { "0|256|-500|0", "-1|256|-500|0", "100|100|100|0", "16|100|100|0" };
        for (var i = 0; i < 9; i++)
        {
            var x = i % 2 == 0 ? 300 : 100;
            parts.Add($"16|{x}|100|1");
            parts.Add($"16|{x}|100|0");
            parts.Add($"16|{x}|100|0");
        }
        Assert.Equal((9, 9), LegacyScoreRules.TeleportPresses(string.Join(',', parts)));
        Assert.False(LegacyScoreRules.IsTeleportTapping(string.Join(',', parts)));
    }
}

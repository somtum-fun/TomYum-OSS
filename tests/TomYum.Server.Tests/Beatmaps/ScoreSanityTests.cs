using Microsoft.Extensions.Logging.Abstractions;
using TomYum.Bancho;
using TomYum.Domain.Services;
using TomYum.Performance;
using TomYum.Server.Beatmaps;
using Xunit;

namespace TomYum.Server.Tests.Beatmaps;

/// <summary>Made-up and absurd scores: hard bounds, overflow-safe accuracy, pp that can't be stored, and the pp line.</summary>
public class ScoreSanityTests
{
    [Theory]
    [InlineData(1_000_000_000L, 1000, true)]
    [InlineData((long)int.MaxValue, 1000, true)] // stable's int score at its top
    [InlineData((long)int.MaxValue + 1, 1000, false)]
    [InlineData(long.MaxValue, 1000, false)]
    [InlineData(1_000_000L, ScoreChecks.MaxCount, true)]
    [InlineData(1_000_000L, ScoreChecks.MaxCount + 1, false)]
    [InlineData(1_000_000L, int.MaxValue, false)]
    public void Scores_and_combos_no_client_can_send_are_refused(long score, int combo, bool accepted) =>
        Assert.Equal(accepted, ScoreChecks.ValuesProblem(0, (100, 0, 0, 0, 0, 0), score, combo, "S") is null);

    [Theory]
    [InlineData(int.MaxValue, 0)]
    [InlineData(0, int.MaxValue)]
    [InlineData(ScoreChecks.MaxCount + 1, 0)]
    public void Counts_no_map_has_are_refused_even_on_converts(int n300, int miss) =>
        Assert.NotNull(ScoreChecks.ValuesProblem(3, (n300, 0, 0, 0, 0, miss), 1_000_000, 10, "A"));

    [Theory]
    [InlineData(-1, 0, false)] // bit 31
    [InlineData(int.MinValue | (int)Mods.Hidden, 0, false)]
    [InlineData((int)Mods.Relax, 0, true)]
    [InlineData((int)Mods.Relax, 1, true)] // taiko and catch have Relax
    [InlineData((int)Mods.Relax, 2, true)]
    [InlineData((int)(Mods.Relax | Mods.Key4), 3, false)] // mania hasn't
    [InlineData((int)Mods.Autopilot, 0, true)]
    [InlineData((int)Mods.Autopilot, 1, false)] // Autopilot is osu! only
    [InlineData((int)Mods.Autopilot, 3, false)]
    [InlineData((int)(Mods.Key4 | Mods.Hidden), 3, true)]
    [InlineData((int)Mods.Autoplay, 0, false)] // the mode-free checks still apply
    public void Mods_the_mode_has_no_use_for_are_refused(int mods, int mode, bool accepted) =>
        Assert.Equal(accepted, ScoreChecks.ModsProblem(mods, mode) is null);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Accuracy_stays_between_0_and_1_whatever_the_counts(int mode)
    {
        int[] values = [0, 1, 2, 3, 300, int.MaxValue, int.MaxValue - 1, -1, int.MinValue];
        foreach (var a in values)
        foreach (var b in values)
        foreach (var c in values)
        {
            var accuracy = AccuracyCalculator.Compute(mode, a, b, c, b, a, c);
            Assert.InRange(accuracy, 0.0, 1.0);
            Assert.True(double.IsFinite(accuracy));
        }
    }

    [Fact]
    public void Overflowing_counts_no_longer_read_as_far_above_100_percent()
    {
        // Before: ngeki + n300 + nkatu wrapped to 1 in int, so mania's accuracy was ~4 billion percent.
        Assert.Equal(1.0, AccuracyCalculator.Compute(3, int.MaxValue, 0, 0, int.MaxValue, 0, 0));
        Assert.Equal(0.5, AccuracyCalculator.Compute(1, int.MaxValue, 0, 0, 0, 0, int.MaxValue), 6);
    }

    [Fact]
    public void Ordinary_accuracy_is_unchanged() =>
        Assert.Equal((290 * 300.0 + 5 * 100 + 3 * 50) / (300 * 300.0), AccuracyCalculator.Compute(0, 290, 5, 3, 0, 0, 2), 12);

    [Theory]
    [InlineData(double.NaN, 0)]
    [InlineData(double.PositiveInfinity, 0)]
    [InlineData(double.NegativeInfinity, 0)]
    [InlineData(-12.5, 0)]
    [InlineData(0, 0)]
    [InlineData(727.5, 727.5)]
    [InlineData(25_000, 25_000)] // big but a number: the pp line decides, not the calculator
    public async Task Pp_a_backend_cant_stand_behind_is_recorded_as_0(double backendPp, double stored)
    {
        var router = new RoutingPerformanceCalculator(new PerformanceOptions(), new Registry(new FixedBackend(backendPp)), NullLogger<RoutingPerformanceCalculator>.Instance);
        Assert.Equal(stored, await router.CalculateAsync(new PerformanceRequest(1, 0, 0, 500, 0, 0, 0, 0, 0, 500, Passed: true)));
    }

    [Theory]
    [InlineData(0, 1_999, null, false)]
    [InlineData(0, 2_001, null, true)] // over the vanilla line
    [InlineData(4, 2_001, null, false)] // Relax has its own, higher line
    [InlineData(4, 4_001, null, true)]
    [InlineData(8, 4_001, null, true)] // Autopilot too
    [InlineData(0, 1_000, 600.0, true)] // over 1.5x the best play
    [InlineData(0, 900, 600.0, false)]
    [InlineData(0, 450, 100.0, false)] // under the factor rule's floor (a new mode's first plays)
    [InlineData(0, 10_000, 15_000.0, true)] // a poisoned #1 doesn't lift the absolute line
    [InlineData(0, double.NaN, null, false)] // not a number: recorded as 0 before this, never held
    [InlineData(0, -5, null, false)]
    public void The_pp_line(int gameMode, double pp, double? top, bool held)
    {
        var reason = ScoreSanity.Extreme(new ScoreSanityOptions { Enabled = true }, gameMode, pp, top);
        Assert.Equal(held, reason is not null);
        if (reason is not null)
            Assert.Equal(ScoreSanity.PpCode, reason.Code);
    }

    [Fact]
    public void A_mode_can_have_its_own_line_and_the_check_can_be_off()
    {
        var options = new ScoreSanityOptions { Enabled = true, MaxPpByMode = { ["vn!mania"] = 1_000, ["rx"] = 0 } };
        Assert.NotNull(ScoreSanity.Extreme(options, 3, 1_001, null));
        Assert.Null(ScoreSanity.Extreme(options, 0, 1_001, null));
        Assert.Null(ScoreSanity.Extreme(options, 4, 50_000, null)); // 0: no absolute line for Relax
        Assert.Contains("vn!mania", ScoreSanity.Extreme(options, 3, 1_001, null)!.Text, StringComparison.Ordinal);

        Assert.Null(ScoreSanity.Extreme(new ScoreSanityOptions { Enabled = false }, 0, 50_000, 100));
    }

    private sealed class Registry(IPerformanceCalculator backend) : IPerformanceBackendRegistry
    {
        public IPerformanceCalculator Resolve(string name) => backend;
    }

    private sealed class FixedBackend(double pp) : IPerformanceCalculator
    {
        public Task<double> CalculateAsync(PerformanceRequest request, CancellationToken cancellationToken = default) => Task.FromResult(pp);
    }
}

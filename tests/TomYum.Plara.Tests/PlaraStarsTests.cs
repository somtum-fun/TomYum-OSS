using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using osu.Game.Beatmaps;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Difficulty;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.UI;
using Somtum.Plara;
using Xunit;

namespace TomYum.Plara.Tests;

public class PlaraStarsTests
{
    [Fact]
    public void A_dodging_ruleset_counts_speed_mods_as_the_square_root_of_the_rate()
    {
        // DT 1.21 in a dodging ruleset rates like DT 1.1 in any other (√1.21 = 1.1); no mod rates the same.
        Assert.Equal(stars(false), stars(true), 9);
        Assert.Equal(stars(false, speed(1.1)), stars(true, speed(1.21)), 9);
        Assert.True(stars(true, speed(1.21)) < stars(false, speed(1.21)));
    }

    private static double stars(bool dodging, params Mod[] mods) =>
        new PlaraDifficultyCalculator(new StreamRuleset().RulesetInfo, new FlatWorkingBeatmap(stream()), 1, dodging)
            .Calculate(mods).StarRating;

    private static TestDoubleTime speed(double rate) => new TestDoubleTime { SpeedChange = { Value = rate } };

    /// <summary>400 notes, one every 120 ms.</summary>
    private static Beatmap stream() => new Beatmap
    {
        HitObjects = Enumerable.Range(0, 400).Select(i => new HitObject { StartTime = 1000 + i * 120 }).ToList(),
    };

    private sealed class TestDoubleTime : ModDoubleTime
    {
    }

    /// <summary>A ruleset that plays a map's hit objects as they are.</summary>
    private sealed class StreamRuleset : Ruleset
    {
        public override string Description => "stream";

        public override string ShortName => "stream";

        public override IEnumerable<Mod> GetModsFor(ModType type) =>
            type == ModType.DifficultyIncrease ? new Mod[] { new TestDoubleTime() } : Array.Empty<Mod>();

        public override DrawableRuleset CreateDrawableRulesetWith(IBeatmap beatmap, IReadOnlyList<Mod>? mods = null) =>
            throw new NotSupportedException();

        public override IBeatmapConverter CreateBeatmapConverter(IBeatmap beatmap) => new Converter(beatmap, this);

        public override DifficultyCalculator CreateDifficultyCalculator(IWorkingBeatmap beatmap) =>
            new PlaraDifficultyCalculator(RulesetInfo, beatmap, 1);

        private sealed class Converter : BeatmapConverter<HitObject>
        {
            public Converter(IBeatmap beatmap, Ruleset ruleset)
                : base(beatmap, ruleset)
            {
            }

            public override bool CanConvert() => true;

            protected override IEnumerable<HitObject> ConvertHitObject(HitObject original, IBeatmap beatmap, CancellationToken cancellationToken)
            {
                yield return new HitObject { StartTime = original.StartTime };
            }
        }
    }
}

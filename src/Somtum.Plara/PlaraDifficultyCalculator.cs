// Pla-ra: star rating and pp for custom lazer rulesets. Keep this file the same in TomYum (src/Somtum.Plara) and
// TumThai (osu.Game/Rulesets/Plara): the game's numbers must be the server's.

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Beatmaps;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Difficulty;
using osu.Game.Rulesets.Difficulty.Preprocessing;
using osu.Game.Rulesets.Difficulty.Skills;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Objects.Types;
using osu.Game.Rulesets.Scoring;
using osu.Game.Utils;

namespace Somtum.Plara;

/// <summary>Pla-ra's stars of a map in a ruleset, and what they're made of.</summary>
public class PlaraDifficultyAttributes : DifficultyAttributes
{
    public double Density { get; set; }

    public double Stamina { get; set; }

    public double Rhythm { get; set; }

    /// <summary>The map's judged notes (basic judgements, nested ones too) in the ruleset.</summary>
    public int ObjectCount { get; set; }
}

/// <summary>
/// Pla-ra's timing model, for a ruleset whose own difficulty calculator is a placeholder. It rates the map after
/// the ruleset has converted it (with the play's mods), from what every ruleset has: its judged notes' times,
/// chords (notes within 15 ms) and holds. Three strain skills, as osu!'s own are built: Density (bursts), Stamina
/// (long streams) and Rhythm (gaps that change by awkward ratios).
/// </summary>
public class PlaraDifficultyCalculator : DifficultyCalculator
{
    private const double chord_window = 15;
    private const double hold_min_duration = 100;
    private const int max_judged_objects = 500_000;

    private readonly double scale;
    private readonly bool dodging;
    private IBeatmap? progressiveBeatmap;
    private int progressiveRootCount;
    private int progressiveObjectCount;
    private int progressiveMaxCombo;
    private Skill[]? cachedSkills;
    private int cachedSkillProcessCount = -1;
    private double cachedDensity;
    private double cachedStamina;
    private double cachedRhythm;
    private double cachedRaw;

    /// <summary>
    /// With <c>dodging</c> (<see cref="PlaraProfile.Dodging"/>: bosu, touhosu), speed mods count as √rate. Dodging
    /// doesn't get harder in step with the bullet rate the way tapping does, and at the full rate DT 2.0 was most of
    /// the board.
    /// </summary>
    public PlaraDifficultyCalculator(IRulesetInfo ruleset, IWorkingBeatmap beatmap, double scale, bool dodging = false)
        : base(ruleset, beatmap)
    {
        this.scale = scale;
        this.dodging = dodging;
    }

    public override int Version => PlaraProfiles.VERSION;

    /// <summary>Every judged note (nested ones too) whose best result is a basic judgement, in time order.</summary>
    public static List<HitObject> JudgedObjects(IEnumerable<HitObject> hitObjects)
    {
        var list = new List<HitObject>(Math.Min(CountJudgedObjects(hitObjects), max_judged_objects));

        void add(HitObject h)
        {
            if (list.Count >= max_judged_objects)
                return;

            if (h.Judgement.MaxResult.IsBasic())
            {
                list.Add(h);
                if (list.Count >= max_judged_objects)
                    return;
            }

            foreach (var nested in h.NestedHitObjects)
            {
                add(nested);
                if (list.Count >= max_judged_objects)
                    return;
            }
        }

        foreach (var h in hitObjects)
        {
            add(h);
            if (list.Count >= max_judged_objects)
                break;
        }

        list.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
        return list;
    }

    /// <summary>Counts judged notes (basic judgements, nested ones too) without allocating or sorting.</summary>
    public static int CountJudgedObjects(IEnumerable<HitObject> hitObjects)
    {
        int count = 0;

        foreach (var h in hitObjects)
        {
            accumulateCounts(h, ref count, ref UnsafeNullCombo.Ignore);
            if (count >= max_judged_objects)
                break;
        }

        return count;
    }

    /// <summary>How many judgements of the map affect combo.</summary>
    public static int MaxCombo(IEnumerable<HitObject> hitObjects)
    {
        int combo = 0;

        void add(HitObject h)
        {
            if (h.Judgement.MaxResult.AffectsCombo())
                combo++;
            foreach (var nested in h.NestedHitObjects)
                add(nested);
        }

        foreach (var h in hitObjects)
            add(h);

        return combo;
    }

    private static void accumulateCounts(HitObject h, ref int objectCount, ref int maxCombo)
    {
        if (objectCount < max_judged_objects && h.Judgement.MaxResult.IsBasic())
            objectCount++;
        if (h.Judgement.MaxResult.AffectsCombo())
            maxCombo++;

        foreach (var nested in h.NestedHitObjects)
            accumulateCounts(nested, ref objectCount, ref maxCombo);
    }

    private static class UnsafeNullCombo
    {
        [ThreadStatic]
        internal static int Ignore;
    }

    protected override IEnumerable<DifficultyHitObject> CreateDifficultyHitObjects(IBeatmap beatmap, Mod[] mods)
    {
        double clockRate = ModUtils.CalculateRateWithMods(mods);
        if (dodging)
            clockRate = Math.Sqrt(clockRate);

        var judged = JudgedObjects(beatmap.HitObjects);
        int chordCount = 0;
        double currentChordStart = double.NaN;

        for (int i = 0; i < judged.Count; i++)
        {
            double t = judged[i].StartTime;
            if (chordCount == 0 || !(t - currentChordStart < chord_window))
            {
                chordCount++;
                currentChordStart = t;
            }
        }

        var chords = new List<(HitObject First, int Count)>(chordCount);
        for (int i = 0; i < judged.Count; i++)
        {
            var h = judged[i];
            if (chords.Count > 0 && h.StartTime - chords[^1].First.StartTime < chord_window)
            {
                var last = chords[^1];
                chords[^1] = (last.First, last.Count + 1);
            }
            else
            {
                chords.Add((h, 1));
            }
        }

        // Holds by start time, to count the ones still held at each note.
        var holds = beatmap.HitObjects.Where(h => h is IHasDuration d && d.Duration >= hold_min_duration).OrderBy(h => h.StartTime).ToList();
        var held = new List<HitObject>();
        int nextHold = 0;

        var objects = new List<DifficultyHitObject>(Math.Max(0, chords.Count - 1));
        for (int i = 1; i < chords.Count; i++)
        {
            double start = chords[i].First.StartTime;
            while (nextHold < holds.Count && holds[nextHold].StartTime < start - chord_window)
                held.Add(holds[nextHold++]);
            held.RemoveAll(h => h.GetEndTime() <= start);

            objects.Add(new PlaraHitObject(chords[i].First, chords[i - 1].First, clockRate, objects, objects.Count, chords[i].Count, held.Count));
        }

        return objects;
    }

    protected override Skill[] CreateSkills(IBeatmap beatmap, Mod[] mods) =>
        new Skill[] { new PlaraDensity(mods), new PlaraStamina(mods), new PlaraRhythm(mods) };

    protected override DifficultyAttributes CreateDifficultyAttributes(IBeatmap beatmap, Mod[] mods, Skill[] skills)
    {
        // Reuse exact strain difficulty values across CalculateTimed() steps where no new DifficultyHitObject was processed.
        int processedCount = skills.Length > 0 && skills[0] is PlaraDensity d ? d.ProcessedCount : -1;
        if (!ReferenceEquals(skills, cachedSkills) || processedCount < 0 || processedCount != cachedSkillProcessCount)
        {
            cachedDensity = Math.Sqrt(skills[0].DifficultyValue());
            cachedStamina = Math.Sqrt(skills[1].DifficultyValue());
            cachedRhythm = Math.Sqrt(skills[2].DifficultyValue());
            cachedRaw = Math.Pow(Math.Pow(cachedDensity, 1.1) + Math.Pow(cachedStamina, 1.1) + Math.Pow(cachedRhythm, 1.1), 1 / 1.1);
            cachedSkills = skills;
            cachedSkillProcessCount = processedCount;
        }

        // Count judged objects and max combo incrementally when CalculateTimed() appends hitobjects to the same progressive beatmap,
        // avoiding O(N^2 log N) list allocations and LOH churn on dense bullet-hell maps (e.g. touhosu under LowLatency GC).
        var rootObjects = beatmap.HitObjects;
        int rootCount = rootObjects.Count;
        if (!ReferenceEquals(beatmap, progressiveBeatmap) || rootCount < progressiveRootCount)
        {
            progressiveBeatmap = beatmap;
            progressiveRootCount = 0;
            progressiveObjectCount = 0;
            progressiveMaxCombo = 0;
        }

        for (int i = progressiveRootCount; i < rootCount; i++)
            accumulateCounts(rootObjects[i], ref progressiveObjectCount, ref progressiveMaxCombo);

        progressiveRootCount = rootCount;

        return new PlaraDifficultyAttributes
        {
            Mods = mods,
            StarRating = scale * cachedRaw,
            Density = cachedDensity,
            Stamina = cachedStamina,
            Rhythm = cachedRhythm,
            ObjectCount = progressiveObjectCount,
            MaxCombo = progressiveMaxCombo,
        };
    }
}

/// <summary>A chord of judged notes (one note, most of the time), with how many holds are held through it.</summary>
public class PlaraHitObject : DifficultyHitObject
{
    public int ChordSize { get; }

    public int ActiveHolds { get; }

    public PlaraHitObject(HitObject hitObject, HitObject lastObject, double clockRate, List<DifficultyHitObject> objects, int index, int chordSize, int activeHolds)
        : base(hitObject, lastObject, clockRate, objects, index)
    {
        ChordSize = chordSize;
        ActiveHolds = activeHolds;
    }

    /// <summary>How hard the chord is to hit on time: how soon it comes, how many notes are in it, how many holds are held.</summary>
    public double Load => (1 + 0.3 * (ChordSize - 1)) * (1 + 0.2 * ActiveHolds) * 1000 / Math.Max(DeltaTime, 40);
}

/// <summary>Bursts: decays fast, so only the densest moments count.</summary>
public class PlaraDensity : StrainDecaySkill
{
    internal int ProcessedCount { get; private set; }

    public PlaraDensity(Mod[] mods)
        : base(mods)
    {
    }

    protected override double SkillMultiplier => 1;
    protected override double StrainDecayBase => 0.3;

    protected override double StrainValueOf(DifficultyHitObject current)
    {
        ProcessedCount++;
        return ((PlaraHitObject)current).Load;
    }
}

/// <summary>Long streams: decays slowly, so it builds over sustained sections.</summary>
public class PlaraStamina : StrainDecaySkill
{
    public PlaraStamina(Mod[] mods)
        : base(mods)
    {
    }

    protected override double SkillMultiplier => 0.06;
    protected override double StrainDecayBase => 0.85;
    protected override double StrainValueOf(DifficultyHitObject current) => ((PlaraHitObject)current).Load;
}

/// <summary>Rhythm changes: nothing for gaps that stay the same, double or halve; most for awkward ratios (1.5x, 0.75x).</summary>
public class PlaraRhythm : StrainDecaySkill
{
    public PlaraRhythm(Mod[] mods)
        : base(mods)
    {
    }

    protected override double SkillMultiplier => 3;
    protected override double StrainDecayBase => 0.4;

    protected override double StrainValueOf(DifficultyHitObject current)
    {
        if (current.Index == 0)
            return 0;

        double ratio = Math.Max(current.DeltaTime, 1) / Math.Max(current.Previous(0).DeltaTime, 1);
        double s = Math.Sin(Math.PI * Math.Log2(ratio));
        return s * s;
    }
}

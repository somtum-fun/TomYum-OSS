namespace TomYum.Domain.Services;

/// <summary>
/// Per-mode accuracy formula, mirroring the official osu! stable calculation.
/// Result is a fraction in [0, 1] — multiply by 100 for percentage display.
/// </summary>
/// <remarks>
/// Formula references:
///   osu!    — (300·n300 + 100·n100 + 50·n50) / (total · 300)
///   taiko   — (n300 + 0.5·n100) / (n300 + n100 + nmiss)
///   catch   — (n300 + n100 + n50) / (n300 + n100 + n50 + nkatu + nmiss)
///             where nkatu = missed tiny droplets (SmallTickMiss)
///   mania   — (ngeki·300 + n300·300 + nkatu·200 + n100·100 + n50·50)
///             / ((ngeki + n300 + nkatu + n100 + n50 + nmiss) · 300)
/// </remarks>
public static class AccuracyCalculator
{
    /// <summary>
    /// Computes accuracy for the given mode and hit counts, in [0, 1].
    /// Returns 0 when there are no scoreable objects. Counts are summed as longs and a negative count reads as 0, so
    /// made-up counts can't overflow into an accuracy above 100% (or below 0).
    /// </summary>
    public static double Compute(int mode, int n300, int n100, int n50, int ngeki, int nkatu, int nmiss)
    {
        long c300 = Math.Max(0, n300), c100 = Math.Max(0, n100), c50 = Math.Max(0, n50),
            geki = Math.Max(0, ngeki), katu = Math.Max(0, nkatu), miss = Math.Max(0, nmiss);
        var accuracy = mode switch
        {
            // osu! standard
            0 => (c300 + c100 + c50 + miss) is var t && t > 0
                ? (c300 * 300.0 + c100 * 100.0 + c50 * 50.0) / (t * 300.0)
                : 0.0,

            // taiko — drum roll ticks (ngeki/nkatu → LargeBonus) are NOT in the denominator
            1 => (c300 + c100 + miss) is var t && t > 0
                ? (c300 + c100 * 0.5) / t
                : 0.0,

            // catch — nkatu = SmallTickMiss (missed tiny droplets), counted in denominator only
            2 => (c300 + c100 + c50 + katu + miss) is var t && t > 0
                ? (double)(c300 + c100 + c50) / t
                : 0.0,

            // mania — ngeki = MAX/rainbow-300 (Perfect), nkatu = 200 (Good)
            3 => (geki + c300 + katu + c100 + c50 + miss) is var t && t > 0
                ? (geki * 300.0 + c300 * 300.0 + katu * 200.0 + c100 * 100.0 + c50 * 50.0) / (t * 300.0)
                : 0.0,

            _ => 0.0,
        };
        return Math.Clamp(accuracy, 0.0, 1.0);
    }
}

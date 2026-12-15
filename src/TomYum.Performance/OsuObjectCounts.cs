using System.Globalization;
using System.Text;

namespace TomYum.Performance;

/// <summary>A map's hit objects counted from its <c>.osu</c> file, the way the website's <c>countNormal</c>/<c>countSlider</c>/<c>countSpinner</c> count them.</summary>
public readonly record struct OsuObjectCounts(int Circles, int Sliders, int Spinners)
{
    /// <summary>All of them.</summary>
    public int Total => Circles + Sliders + Spinners;

    /// <summary>The counts in a <c>.osu</c> file's <c>[HitObjects]</c> (a mania hold counts as a slider, as on osu!); null when it has none.</summary>
    public static OsuObjectCounts? Read(byte[] osu)
    {
        ArgumentNullException.ThrowIfNull(osu);
        int circles = 0, sliders = 0, spinners = 0;
        var inObjects = false;
        using var reader = new StringReader(Encoding.UTF8.GetString(osu));
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('['))
            {
                inObjects = trimmed.Equals("[HitObjects]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inObjects || trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal))
                continue;
            var fields = trimmed.Split(',', 5);
            if (fields.Length < 4 || !int.TryParse(fields[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var type))
                continue;
            if ((type & 1) != 0)
                circles++;
            else if ((type & 2) != 0 || (type & 128) != 0)
                sliders++;
            else if ((type & 8) != 0)
                spinners++;
        }
        var counts = new OsuObjectCounts(circles, sliders, spinners);
        return counts.Total > 0 ? counts : null;
    }
}

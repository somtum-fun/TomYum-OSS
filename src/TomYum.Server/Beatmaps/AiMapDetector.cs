using System.Text.RegularExpressions;

namespace TomYum.Server.Beatmaps;

/// <summary>
/// Spots the marks that beatmap or music generators leave in a set's metadata or <c>.osu</c> comments:
/// beatmap generators (<c>osu!dreamer</c>, <c>Mapperatorinator</c> and its key=value settings, <c>Melokai</c>,
/// <c>DanceGAI</c>) across creator, difficulty names, tags, source and comments, and AI song generators
/// (<c>Suno</c>, <c>Udio</c>) in tags or source.
/// </summary>
public static partial class AiMapDetector
{
    private static readonly (string Tool, string Mark)[] Names =
    [
        ("osu!dreamer", "osu!dreamer"),
        ("osu!dreamer", "osu_dreamer"),
        ("osu!dreamer", "osudreamer"),
        ("Mapperatorinator", "mapperatorinator"),
        ("Melokai", "melokai"),
        ("DanceGAI", "dancegai"),
    ];

    /// <summary>
    /// The generator that any of <paramref name="files"/> points to (with what gave it away), or <c>null</c>.
    /// </summary>
    public static string? Detect(IEnumerable<OsuFileText> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        foreach (var file in files)
        {
            if (Detect(
                    file.Get("Metadata", "Creator"),
                    [file.Get("Metadata", "Version") ?? string.Empty],
                    file.Get("Metadata", "Tags"),
                    file.Get("Metadata", "Source"),
                    file.Comments) is { } hit)
            {
                return hit;
            }
        }
        return null;
    }

    /// <summary>
    /// The generator the metadata or <c>.osu</c> comments point to (e.g. <c>osu!dreamer (tag "osu_dreamer")</c>),
    /// or <c>null</c> when nothing matches.
    /// </summary>
    public static string? Detect(
        string? creator,
        IEnumerable<string>? versions = null,
        string? tags = null,
        string? source = null,
        IEnumerable<string>? comments = null)
    {
        var commentList = comments?.Where(c => !string.IsNullOrWhiteSpace(c)).ToList() ?? [];

        foreach (var (where, text) in Fields(creator, versions, tags, source, commentList))
        {
            foreach (var (tool, mark) in Names)
            {
                if (text.Contains(mark, StringComparison.OrdinalIgnoreCase))
                    return $"{tool} ({where} \"{Short(text)}\")";
            }
        }

        // Mapperatorinator's generation settings, left in the tags or .osu comments: two or more distinct keys.
        if (CountSettingKeys(tags) >= 2)
            return "Mapperatorinator (generator settings in tags)";

        var joinedComments = commentList.Count > 0 ? string.Join('\n', commentList) : null;
        if (CountSettingKeys(joinedComments) >= 2)
            return "Mapperatorinator (generator settings in comments)";

        if (!string.IsNullOrEmpty(tags) && !string.IsNullOrEmpty(joinedComments)
            && CountSettingKeys(tags + "\n" + joinedComments) >= 2)
        {
            return "Mapperatorinator (generator settings)";
        }

        // Explicit AI song/music generator markers in tags or source (whole tokens only, never substrings of "audio"/"studio"/etc.).
        foreach (var t in (tags ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (MatchSongGenerator(t) is { } tool)
                return $"{tool} (tag \"{Short(t)}\")";
        }
        if (!string.IsNullOrWhiteSpace(source) && MatchSongGenerator(source) is { } sourceTool)
            return $"{sourceTool} (source \"{Short(source)}\")";

        return null;
    }

    private static int CountSettingKeys(string? text) =>
        string.IsNullOrEmpty(text)
            ? 0
            : SettingKeys().Matches(text).Select(m => m.Groups[1].Value.ToUpperInvariant()).Distinct(StringComparer.Ordinal).Count();

    private static string? MatchSongGenerator(string text)
    {
        var match = SongGenerators().Match(text);
        if (!match.Success)
            return null;
        return match.Groups["suno"].Success ? "Suno" : "Udio";
    }

    private static IEnumerable<(string Where, string Text)> Fields(
        string? creator,
        IEnumerable<string>? versions,
        string? tags,
        string? source,
        List<string> comments)
    {
        if (!string.IsNullOrWhiteSpace(creator))
            yield return ("creator", creator);
        foreach (var v in versions ?? [])
        {
            if (!string.IsNullOrWhiteSpace(v))
                yield return ("difficulty", v);
        }
        foreach (var t in (tags ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            yield return ("tag", t);
        if (!string.IsNullOrWhiteSpace(source))
            yield return ("source", source);
        foreach (var c in comments)
            yield return ("comment", c);
    }

    private static string Short(string text) => text.Length <= 40 ? text : text[..40] + "…";

    [GeneratedRegex(@"(?<![a-z0-9_-])(cfg_scale|temperature|timing_temperature|timing_leniency|lookback|lookahead|in_context|seed|descriptors|negative_descriptors|mapper_id)=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SettingKeys();

    [GeneratedRegex(@"(?<![\p{L}\p{N}_])(?:(?<suno>suno\.ai|suno_ai|sunoai|suno)|(?<udio>udio\.com|udio_ai|udio))(?![\p{L}\p{N}_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SongGenerators();
}

using System.Globalization;
using System.Text;
using SharpCompress.Compressors.LZMA;
using TomYum.Bancho;

namespace TomYum.Server.Beatmaps;

/// <summary>
/// What keeps old clients' scores (docs/old-clients.md) fair on the leaderboards they share with
/// today's: score v1 and the mod multipliers haven't changed since, so their scores count as they
/// are, with these exceptions (osuTitanic's server does the same for the mods).
/// </summary>
public static class LegacyScoreRules
{
    /// <summary>Before 2014, mod bit 4 was NoVideo; today it's TouchDevice (which lowers pp).</summary>
    public static readonly DateOnly NoVideoUntil = new(2014, 1, 1);

    private const int ClickKeys = 1 | 2;
    private const double MinJumpDistance = 100.0;
    private const double MaxSettleDistance = 10.0;
    private const int MaxPressDelayMs = 100;
    private const int MinTouchJumps = 11; // osu!stable: jumpCount > 10.0
    private const int MinTeleportPresses = 10;
    private const double MinTeleportJump = 25.0;
    private const double StablePressWindowMs = 74; // Player.UpdateTouchDeviceFlag: GameBase.Time - lastPressTime < 74
    private const long MaxDecompressedReplayBytes = 16 * 1024 * 1024;

    private readonly record struct ReplayPoint(int TimeDelta, int Time, float X, float Y, int Keys);

    /// <summary>
    /// The build that played the score, from the version at the end of the score string (field 18).
    /// Only builds before b1553 send fewer fields, and early ones send an empty version: those are old
    /// builds too (the player's session build when it's known, else an unknown numbered build).
    /// </summary>
    /// <param name="parts">The score string's fields.</param>
    /// <param name="session">The build the player logged in with, if they're online.</param>
    public static ClientBuild BuildOf(IReadOnlyList<string> parts, ClientBuild? session = null)
    {
        ArgumentNullException.ThrowIfNull(parts);
        // The version is padded with spaces (anti-cheat flags); "20140624", "b20140624" or "1553".
        var version = parts.Count >= 18 ? parts[17].Trim() : string.Empty;
        if (version.Length > 0)
            return ClientBuild.Parse(version.StartsWith('b') ? version : "b" + version);
        return session is { IsLegacy: true } ? session : UnknownNumbered;
    }

    /// <summary>A numbered build whose number isn't known (a score without a version).</summary>
    internal static readonly ClientBuild UnknownNumbered = new(string.Empty, null) { Number = 0 };

    /// <summary>The score's mods as today's numbers: NoVideo (bit 4 before 2014) isn't TouchDevice.</summary>
    /// <param name="mods">The score's mods.</param>
    /// <param name="build">The build that played the score.</param>
    public static int Mods(int mods, ClientBuild build)
    {
        ArgumentNullException.ThrowIfNull(build);
        return build.IsBefore(NoVideoUntil) ? mods & ~(int)TomYum.Bancho.Mods.TouchDevice : mods;
    }

    /// <summary>
    /// Whether an osu! replay's LZMA-compressed frames show touchscreen cursor movement (single-frame
    /// teleports to notes while unpressed cursor frames stay still). Old builds never set
    /// <see cref="TomYum.Bancho.Mods.TouchDevice"/> themselves, and pre-2014 builds used bit 4 for NoVideo.
    /// </summary>
    /// <param name="compressedFrames">The LZMA-compressed replay frame stream uploaded with the score.</param>
    public static bool IsTouchDevice(byte[]? compressedFrames) => IsTouchDeviceFrames(Frames(compressedFrames));

    /// <summary>The <c>w|x|y|z</c> frame text of an LZMA-compressed replay frame stream, or null when it can't be read.</summary>
    /// <param name="compressedFrames">The LZMA-compressed replay frame stream uploaded with the score.</param>
    public static string? Frames(byte[]? compressedFrames)
    {
        if (compressedFrames is not { Length: >= 13 })
            return null;

        try
        {
            var properties = compressedFrames[..5];
            var size = BitConverter.ToInt64(compressedFrames, 5);
            if (size is <= 0 or > MaxDecompressedReplayBytes)
                return null;

            using var input = new MemoryStream(compressedFrames, 13, compressedFrames.Length - 13, writable: false);
            using var lzma = LzmaStream.Create(properties, input, compressedFrames.Length - 13, size, leaveOpen: false);
            using var output = new MemoryStream((int)Math.Min(size, 64 * 1024));
            var buffer = new byte[8192];
            long totalRead = 0;
            int read;
            while ((read = lzma.Read(buffer, 0, buffer.Length)) > 0)
            {
                totalRead += read;
                if (totalRead > MaxDecompressedReplayBytes)
                    return null;
                output.Write(buffer, 0, read);
            }

            return Encoding.ASCII.GetString(output.GetBuffer(), 0, (int)output.Length);
        }
#pragma warning disable CA1031 // corrupt or truncated replay bytes must never fail score submission
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>
    /// How many touchscreen taps osu!stable's own rule finds in a replay (<c>Player.UpdateTouchDeviceFlag</c>, read
    /// from today's cuttingedge client): each time the cursor moves, a move of over 100 osu!px that lands on a circle
    /// that can be hit then (its time minus the approach, up to its 50 window) marks a jump, and the next move counts
    /// it when it's under 10 osu!px and a key was pressed less than 74 ms (real time) before; breaks and spinners don't
    /// count. The client sets Touch Device at more than 10. The replay has fewer frames than the client checks (one
    /// per input change rather than per game frame), so the count can differ a little from the client's own.
    /// </summary>
    /// <param name="frameText">The comma-separated <c>w|x|y|z</c> frame string.</param>
    /// <param name="layout">The map as played (circles, windows, breaks, spinners, speed).</param>
    public static int TouchJumps(string? frameText, TomYum.Performance.TouchLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (string.IsNullOrEmpty(frameText) || layout.Circles.Count == 0)
            return 0;

        var frames = ParseFrames(frameText);
        var pressWindow = StablePressWindowMs * layout.Rate;
        // Relax presses for the player, so its replays have no presses at all: without them every flick that stops
        // on a circle would look like a tap (290 of somtum.fun's Relax plays), so such a replay can't be judged.
        if (!frames.Exists(f => (f.Keys & ClickKeys) != 0))
            return 0;
        var jumps = 0;
        var jumpFrame = false;
        double lastPressTime = double.NegativeInfinity;
        var prevClick = 0;
        for (var i = 1; i < frames.Count; i++)
        {
            var prev = frames[i - 1];
            var curr = frames[i];
            var click = curr.Keys & ClickKeys;
            if ((click & ~prevClick) != 0)
                lastPressTime = curr.Time;
            prevClick = click;

            var dist = Distance(prev.X, prev.Y, curr.X, curr.Y);
            if (dist <= 0)
                continue; // stable only checks when the cursor moved

            if (Within(layout.Breaks, curr.Time) || Within(layout.Spinners, curr.Time))
            {
                jumpFrame = false;
                continue;
            }

            if (jumpFrame)
            {
                if (dist < MaxSettleDistance && curr.Time - lastPressTime < pressWindow)
                    jumps++;
                jumpFrame = false;
            }

            if (dist > MinJumpDistance && CircleAt(layout, curr.X, curr.Y, curr.Time))
                jumpFrame = true;
        }

        return jumps;
    }

    /// <summary>
    /// Touch Device as the server decides it for an osu! play (not Autopilot, which is never touch). Any build whose
    /// presses are mostly a still cursor jumping to the press gets it (<see cref="IsTeleportTapping"/>). Builds from
    /// before 2014 (no Touch Device of their own) otherwise get the replay-only check. Later builds are judged by stable's own
    /// rule with the map (<see cref="TouchJumps"/>): more than 10 taps adds it when the client missed it (the client
    /// sometimes does). When the client set it and the replay shows no tap at all, it stays: replays have fewer
    /// frames than the client checks, and on one server's replays (2026-11-02) such plays came from players who
    /// play touch, so taking it off would have raised real touch plays' pp; it's reported instead.
    /// </summary>
    /// <param name="mods">The play's mods.</param>
    /// <param name="build">The build that played it.</param>
    /// <param name="frameText">The replay's frames, if any.</param>
    /// <param name="layout">The map as played, if it could be read (for builds from 2014 on).</param>
    public static TouchVerdict DecideTouch(int mods, ClientBuild build, string? frameText, TomYum.Performance.TouchLayout? layout)
    {
        ArgumentNullException.ThrowIfNull(build);
        const int touch = (int)TomYum.Bancho.Mods.TouchDevice;
        if ((mods & (int)TomYum.Bancho.Mods.Autopilot) != 0)
            return new TouchVerdict(mods, TouchChange.None, null);
        var verdict = DecideTouchByStableRule(mods, build, frameText, layout);
        // A touchscreen's own signature, on any build and without the map: most presses come with the cursor jumping
        // from where it sat dead still (TeleportPresses). Stable's rule misses it on maps whose circles are close.
        if (verdict.Change == TouchChange.None && (mods & touch) == 0 && IsTeleportTapping(frameText))
            return new TouchVerdict(mods | touch, TouchChange.Added, verdict.Jumps);
        return verdict;
    }

    private static TouchVerdict DecideTouchByStableRule(int mods, ClientBuild build, string? frameText, TomYum.Performance.TouchLayout? layout)
    {
        const int touch = (int)TomYum.Bancho.Mods.TouchDevice;
        var clientSet = (mods & touch) != 0;
        if (build.IsBefore(NoVideoUntil))
            return !clientSet && IsTouchDeviceFrames(frameText)
                ? new TouchVerdict(mods | touch, TouchChange.Added, null)
                : new TouchVerdict(mods, TouchChange.None, null);
        if (layout is null)
            return new TouchVerdict(mods, TouchChange.None, null);

        var jumps = TouchJumps(frameText, layout);
        if (!clientSet && jumps >= MinTouchJumps)
            return new TouchVerdict(mods | touch, TouchChange.Added, jumps);
        if (clientSet && jumps == 0 && layout.Circles.Count >= MinTouchJumps && HasPresses(frameText))
            return new TouchVerdict(mods, TouchChange.ClientOnly, jumps);
        return new TouchVerdict(mods, TouchChange.None, jumps);
    }

    /// <summary>
    /// The presses in a replay (from the map's start on), and how many of them came with the cursor jumping at least
    /// 25 osu!px in that frame from where it sat dead still (the frame before didn't move at all). A finger lands where
    /// it taps; a mouse moves to the circle and slows down onto it. On one server's 7,098 osu! replays (2026-12-01),
    /// plays without Touch Device had under 20% of such presses, touchscreen plays 70% and more.
    /// </summary>
    /// <param name="frameText">The comma-separated <c>w|x|y|z</c> frame string.</param>
    public static (int Presses, int Teleports) TeleportPresses(string? frameText)
    {
        if (string.IsNullOrEmpty(frameText))
            return (0, 0);
        var frames = ParseFrames(frameText);
        int presses = 0, teleports = 0;
        for (var i = 2; i < frames.Count; i++)
        {
            var curr = frames[i];
            var prev = frames[i - 1];
            if (curr.Time < 0 || ((curr.Keys & ~prev.Keys) & ClickKeys) == 0)
                continue;
            presses++;
            var before = frames[i - 2];
            if (Distance(prev.X, prev.Y, curr.X, curr.Y) >= MinTeleportJump && Distance(before.X, before.Y, prev.X, prev.Y) == 0)
                teleports++;
        }
        return (presses, teleports);
    }

    /// <summary>Whether at least half of a replay's presses (10 or more) are <see cref="TeleportPresses"/>: a touchscreen.</summary>
    /// <param name="frameText">The comma-separated <c>w|x|y|z</c> frame string.</param>
    public static bool IsTeleportTapping(string? frameText)
    {
        var (presses, teleports) = TeleportPresses(frameText);
        return presses >= MinTeleportPresses && teleports * 2 >= presses;
    }

    /// <summary>Whether a circle can be hit at <paramref name="time"/> where the cursor is (stable's <c>FindCircleAt</c>, hittable range only).</summary>
    private static bool CircleAt(TomYum.Performance.TouchLayout layout, float x, float y, int time)
    {
        var circles = layout.Circles;
        // The first circle whose time is late enough to still be hittable: time <= start + window50.
        int lo = 0, hi = circles.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (circles[mid].StartTime + layout.HitWindow50 < time)
                lo = mid + 1;
            else
                hi = mid;
        }
        var radiusSquared = (double)layout.Radius * layout.Radius;
        for (var i = lo; i < circles.Count && circles[i].StartTime - layout.PreEmpt <= time; i++)
        {
            double dx = circles[i].X - x, dy = circles[i].Y - y;
            if (dx * dx + dy * dy <= radiusSquared)
                return true;
        }
        return false;
    }

    private static bool HasPresses(string? frameText) =>
        !string.IsNullOrEmpty(frameText) && ParseFrames(frameText).Exists(f => (f.Keys & ClickKeys) != 0);

    private static bool Within(IReadOnlyList<TomYum.Performance.TouchSpan> spans, int time)
    {
        foreach (var span in spans)
        {
            if (time >= span.Start && time <= span.End)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Whether decompressed <c>w|x|y|z</c> replay frames show touchscreen cursor movement, using
    /// osu!stable's <c>Player.UpdateTouchDeviceFlag</c> rule (<c>jump &gt; 100</c> osu!px followed by
    /// <c>&lt; 10</c> osu!px within <c>&lt; 100</c> ms of a press, <c>jumpCount &gt; 10</c>), adapted for
    /// 60 fps / 6 fps replay frames by requiring the cursor to be stationary (<c>&lt; 10</c> osu!px) before
    /// the jump so multi-frame mouse swipes aren't mistaken for single-tick teleports.
    /// </summary>
    /// <param name="frameText">The comma-separated <c>w|x|y|z</c> frame string.</param>
    public static bool IsTouchDeviceFrames(string? frameText)
    {
        if (string.IsNullOrEmpty(frameText))
            return false;

        var frames = ParseFrames(frameText);
        if (frames.Count < 20)
            return false;

        var hasClicks = false;
        for (var i = 0; i < frames.Count; i++)
        {
            if ((frames[i].Keys & ClickKeys) != 0)
            {
                hasClicks = true;
                break;
            }
        }

        var jumpCount = 0;
        var jumpFrame = false;
        var jumpTime = 0;
        var prevDist = 0.0;
        var lastPressTime = -1_000_000;
        var prevClick = frames[0].Keys & ClickKeys;

        for (var i = 1; i < frames.Count; i++)
        {
            var curr = frames[i];
            var prev = frames[i - 1];
            var click = curr.Keys & ClickKeys;
            var pressedNow = (click & ~prevClick) != 0;
            if (pressedNow)
                lastPressTime = curr.Time;
            prevClick = click;

            var dist = Distance(prev.X, prev.Y, curr.X, curr.Y);
            if (jumpFrame)
            {
                var recentPress = hasClicks
                    ? lastPressTime >= jumpTime && curr.Time - lastPressTime is >= 0 and < MaxPressDelayMs
                    : curr.TimeDelta is > 0 and < MaxPressDelayMs;
                if (dist < MaxSettleDistance && (curr.TimeDelta >= 8 || dist < 1.5) && recentPress)
                {
                    jumpCount++;
                    if (jumpCount >= MinTouchJumps)
                        return true;
                    jumpFrame = false;
                }
                else if (dist > 0)
                {
                    jumpFrame = false;
                }
            }

            if (dist > MinJumpDistance && prevDist < MaxSettleDistance && (curr.TimeDelta is > 0 and <= 35 || pressedNow))
            {
                jumpFrame = true;
                jumpTime = curr.Time;
            }

            prevDist = dist;
        }

        return false;
    }

    private static List<ReplayPoint> ParseFrames(string text)
    {
        var points = new List<ReplayPoint>();
        var time = 0;
        Span<Range> fields = stackalloc Range[5];
        foreach (var range in text.AsSpan().Split(','))
        {
            var part = text.AsSpan(range);
            if (part.IsEmpty)
                continue;

            if (part.Split(fields, '|') < 4)
                continue;

            if (!int.TryParse(part[fields[0]], NumberStyles.Integer, CultureInfo.InvariantCulture, out var delta)
                || delta == -12345
                || !float.TryParse(part[fields[1]], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                || !float.TryParse(part[fields[2]], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
                || !int.TryParse(part[fields[3]], NumberStyles.Integer, CultureInfo.InvariantCulture, out var keys))
                continue;

            time += delta;
            // Skip lead-in frames and cursor positions outside the 512x384 playfield (+ circle radius).
            if (time < 0 || x is < -32f or > 544f || y is < -32f or > 416f)
                continue;

            if (points.Count > 0 && points[^1].Time == time && (points[^1].Keys & ClickKeys) == (keys & ClickKeys))
                continue;

            var effectiveDelta = points.Count > 0 ? time - points[^1].Time : delta;
            points.Add(new ReplayPoint(effectiveDelta, time, x, y, keys));
        }

        return points;
    }

    private static double Distance(float x1, float y1, float x2, float y2)
    {
        double dx = x2 - x1;
        double dy = y2 - y1;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>Mods an old build's score is refused for: Co-op (made unranked in April 2015; old builds still send it).</summary>
    /// <param name="mods">The score's mods.</param>
    /// <param name="build">The build that played the score.</param>
    public static bool IsRefused(int mods, ClientBuild build)
    {
        ArgumentNullException.ThrowIfNull(build);
        return build.IsLegacy && (mods & (int)TomYum.Bancho.Mods.KeyCoop) != 0;
    }

    /// <summary>
    /// Whether a passed play's judgements cover the map as today's client converts it. In taiko and
    /// catch every object that counts for combo is judged a 300, a 100 or a miss, so those add up to the
    /// map's max combo in that mode; an old client that converted the map differently doesn't match,
    /// and its score stays off the leaderboard. Other modes, or an unknown max combo, always match.
    /// </summary>
    /// <param name="mode">The ruleset.</param>
    /// <param name="count300">The 300 count.</param>
    /// <param name="count100">The 100 count.</param>
    /// <param name="countMiss">The miss count.</param>
    /// <param name="maxCombo">The map's max combo in that mode, if known.</param>
    public static bool JudgementsMatch(int mode, int count300, int count100, int countMiss, int? maxCombo) =>
        mode is not (1 or 2) || maxCombo is not { } expected || expected <= 0
        || count300 + count100 + countMiss == expected;

    /// <summary>For the log: the build's version as sent, or "unknown".</summary>
    /// <param name="build">The build that played the score.</param>
    public static string Describe(ClientBuild build) => build switch
    {
        { Date: { } date } => date.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
        { Number: > 0 and var number } => string.Create(CultureInfo.InvariantCulture, $"b{number}"),
        { Number: 0 } => "a numbered build",
        _ => "unknown",
    };
}

/// <summary>What the server's Touch Device check did.</summary>
public enum TouchChange
{
    /// <summary>Left as the client sent it.</summary>
    None,

    /// <summary>The replay shows a touchscreen the client didn't mark: Touch Device added.</summary>
    Added,

    /// <summary>The client marked Touch Device but the replay shows no tap: kept, and reported.</summary>
    ClientOnly,
}

/// <summary>The play's mods after the Touch Device check, what changed, and stable's tap count when the map was read.</summary>
/// <param name="Mods">The mods.</param>
/// <param name="Change">What changed.</param>
/// <param name="Jumps">The taps stable's rule found, when it was used.</param>
public readonly record struct TouchVerdict(int Mods, TouchChange Change, int? Jumps);

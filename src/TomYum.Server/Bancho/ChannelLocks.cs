using TomYum.Bancho;

namespace TomYum.Server.Bancho;

/// <summary>
/// <c>!moderated on</c> / <c>!moderated off</c> (osu!'s own command; <c>!lock</c> / <c>!unlock</c> do the same): staff say it in a channel (any of the server's channels, <c>#spectator</c> or
/// <c>#multiplayer</c>) and from then on only staff can talk there. Players' messages to a locked channel are
/// dropped on the server without a reply, so a flood just stops. Staff = moderators, developers and owners.
/// </summary>
/// <remarks>
/// The lock lives on the channel (<see cref="ChatChannel.Locked"/>): a room's goes away with the room, a spectating's
/// when its last spectator leaves, and a restart unlocks everything. The website's copy of a server channel is made
/// moderated while locked, so lazer and website chat follow it too.
/// </remarks>
public static class ChannelLocks
{
    private const BanchoPrivileges Staff = BanchoPrivileges.Moderator | BanchoPrivileges.Developer | BanchoPrivileges.Owner;

    /// <summary>Where lock changes are logged (set at startup); null in tests.</summary>
    public static ILogger? Log { get; set; }

    /// <summary>
    /// Logs a lock change: which channel, how many members, and the code path that changed it (a lock is rare, and
    /// knowing why one lifted is the whole point).
    /// </summary>
    internal static void Changed(ChatChannel channel, bool locked)
    {
        if (Log is not { } log || !log.IsEnabled(LogLevel.Information))
            return;
        var path = string.Join(" < ", new System.Diagnostics.StackTrace(2, false).GetFrames()
            .Select(f => f.GetMethod())
            .Where(m => m?.DeclaringType?.Namespace?.StartsWith("TomYum", StringComparison.Ordinal) == true)
            .Select(m => $"{m!.DeclaringType!.Name}.{m.Name}")
            .Take(4));
        log.LogInformation("Channel lock: {Channel} {State} ({Members} members) via {Path}", channel.Name,
            locked ? "locked" : "unlocked", channel.MemberCount, path);
    }

    /// <summary>Whether <paramref name="privileges"/> may lock channels and talk in locked ones.</summary>
    public static bool IsStaff(BanchoPrivileges privileges) => (privileges & Staff) != 0;

    /// <summary>True for <c>!lock</c> / <c>!moderated on</c>, false for <c>!unlock</c> / <c>!moderated off</c>, null for anything else.</summary>
    public static bool? Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var words = text.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return null;
        if (words[0].Equals("!moderated", StringComparison.OrdinalIgnoreCase))
        {
            return words.Length < 2 ? null
                : words[1].Equals("on", StringComparison.OrdinalIgnoreCase) ? true
                : words[1].Equals("off", StringComparison.OrdinalIgnoreCase) ? false
                : null;
        }
        return words[0].Equals("!lock", StringComparison.OrdinalIgnoreCase) ? true
            : words[0].Equals("!unlock", StringComparison.OrdinalIgnoreCase) ? false
            : null;
    }

    /// <summary>BanchoBot's answer in the channel.</summary>
    public static string Reply(string channel, bool locked) => locked
        ? $"{channel} is locked: only staff can talk here for now."
        : $"{channel} is unlocked.";

    /// <summary>BanchoBot's answer to <paramref name="text"/>: osu!'s wording for <c>!moderated</c>, ours for <c>!lock</c>.</summary>
    public static string Reply(string channel, bool locked, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.TrimStart().StartsWith("!moderated", StringComparison.OrdinalIgnoreCase)
            ? locked ? "Moderated mode has been enabled" : "Moderated mode has been disabled"
            : Reply(channel, locked);
    }

}

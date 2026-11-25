using TomYum.Bancho;

namespace TomYum.Server.Bancho;

/// <summary>
/// A room's chat: <c>#multiplayer</c> for whoever is in it (a slot, or a tournament client window following it), and
/// <c>#mp_&lt;id&gt;</c> for referees following it from outside (IRC, or the game's chat).
/// </summary>
public static class MatchChat
{
    /// <summary>Whether <paramref name="player"/> is in the room: a slot, or a tournament window following it.</summary>
    public static bool InRoom(Match match, OnlinePlayer player)
    {
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(player);
        lock (match.SyncRoot)
            return match.IndexOf(player.UserId) >= 0 || player.WatchingMatchId == match.Id;
    }

    /// <summary>The room's chat as <paramref name="player"/> sees it.</summary>
    public static string NameFor(Match match, OnlinePlayer player) => InRoom(match, player) ? "#multiplayer" : match.RefereeChannel;

    /// <summary>Staff who may referee any room (and tournament staff).</summary>
    public static bool IsRefereeStaff(BanchoPrivileges privileges) =>
        (privileges & (BanchoPrivileges.Owner | BanchoPrivileges.Developer | BanchoPrivileges.Moderator | BanchoPrivileges.Tournament)) != 0;

    /// <summary>Whether <paramref name="player"/> may run the room's referee commands and read its chat from outside.</summary>
    public static bool IsReferee(Match match, OnlinePlayer player)
    {
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(player);
        if (IsRefereeStaff(player.Presence.Privileges))
            return true;
        lock (match.SyncRoot)
            return match.Referees.Contains(player.UserId);
    }

    /// <summary>Posts a line in the room's chat, to everyone in it under the name they know it by.</summary>
    public static void Post(Match match, string sender, int senderId, string text, int exceptUserId = 0)
    {
        ArgumentNullException.ThrowIfNull(match);
        byte[]? inRoom = null;
        byte[]? outside = null;
        foreach (var member in match.Channel.Members)
        {
            if (member.UserId == exceptUserId)
                continue;
            var bytes = InRoom(match, member)
                ? inRoom ??= Encode(sender, senderId, text, "#multiplayer")
                : outside ??= Encode(sender, senderId, text, match.RefereeChannel);
            member.Enqueue(bytes);
        }
    }

    /// <summary>The room <paramref name="name"/> (<c>#mp_&lt;id&gt;</c>) names, or null.</summary>
    public static Match? FromChannelName(MatchRegistry matches, string name)
    {
        ArgumentNullException.ThrowIfNull(matches);
        if (name is null || !name.StartsWith("#mp_", StringComparison.Ordinal)
            || !ushort.TryParse(name.AsSpan(4), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id))
            return null;
        return matches.Get(id);
    }

    private static byte[] Encode(string sender, int senderId, string text, string target)
    {
        var w = new BanchoPacketWriter(128);
        ChatEncoder.WriteMessage(w, new BanchoMessage(sender, text, target, senderId));
        return w.ToArray();
    }
}

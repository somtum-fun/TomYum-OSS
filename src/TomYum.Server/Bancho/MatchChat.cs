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
    /// <param name="match">The room.</param>
    /// <param name="sender">Who says it.</param>
    /// <param name="senderId">Their user id.</param>
    /// <param name="text">The line.</param>
    /// <param name="exceptUserId">Who doesn't get it (the sender: their own line).</param>
    /// <param name="registry">
    /// The online sessions: a channel keeps one session per account, so an account in the room's chat twice (a referee on
    /// IRC whose tournament client window follows the room too) would hear it in only one of them. Every session that
    /// joined #mp_&lt;id&gt; itself gets it as well.
    /// </param>
    public static void Post(Match match, string sender, int senderId, string text, int exceptUserId = 0, PlayerRegistry? registry = null)
    {
        ArgumentNullException.ThrowIfNull(match);
        byte[]? inRoom = null;
        byte[]? outside = null;
        var reached = new HashSet<OnlinePlayer>(ReferenceEqualityComparer.Instance);
        foreach (var member in match.Channel.Members)
        {
            if (member.UserId == exceptUserId)
                continue;
            var bytes = InRoom(match, member)
                ? inRoom ??= Encode(sender, senderId, text, "#multiplayer")
                : outside ??= Encode(sender, senderId, text, match.RefereeChannel);
            member.Enqueue(bytes);
            reached.Add(member);
        }

        if (registry is null)
            return;
        foreach (var session in registry.AllSessions)
        {
            if (session.UserId != exceptUserId && !reached.Contains(session) && session.IsInChannel(match.RefereeChannel))
                session.Enqueue(outside ??= Encode(sender, senderId, text, match.RefereeChannel));
        }
    }

    /// <summary>Whether <paramref name="player"/> may talk in the room's chat: a member, or a session that joined #mp_&lt;id&gt;.</summary>
    public static bool MayTalk(Match match, OnlinePlayer player)
    {
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(player);
        return match.Channel.Contains(player.UserId) || (player.IsInChannel(match.RefereeChannel) && IsReferee(match, player));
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

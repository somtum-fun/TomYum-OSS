using TomYum.Bancho;
using TomYum.Server.Cluster;

namespace TomYum.Server.Bancho;

/// <summary>
/// <c>!moderated on</c> / <c>!moderated off</c> (osu!'s own command; <c>!lock</c> / <c>!unlock</c> do the same): staff say it in a channel (any of the server's channels, <c>#spectator</c> or
/// <c>#multiplayer</c>) and from then on only staff can talk there. Players' messages to a locked channel are
/// dropped on the server without a reply, so a flood just stops. Staff = moderators, developers and owners.
/// </summary>
/// <remarks>
/// The lock lives on the channel (<see cref="ChatChannel.Locked"/>): a room's goes away with the room, a spectating's
/// when its last spectator leaves. With the cluster on, a server channel's lock is sent to every node and kept in Redis
/// (<see cref="StoreKey"/>) until <c>!unlock</c>, so a node that starts later is locked too; a <c>#spectator</c> lock goes
/// to the host's node, which drops locked lines from spectators elsewhere. On a single node a restart unlocks everything. The website's copy of a server channel is made moderated while locked, so lazer and website chat
/// follow it too.
/// </remarks>
public static class ChannelLocks
{
    /// <summary>A lock change for the other nodes: <see cref="ClusterMessage.Text"/> the channel (<c>#spectator</c> with
    /// <see cref="ClusterMessage.UserId"/> the host), <see cref="ClusterMessage.Flag"/> locked.</summary>
    public const string ClusterKind = "bancho.channel-lock";

    /// <summary>The server channels locked in the cluster: channel name → when (unix seconds).</summary>
    public const string StoreKey = "tomyum:channel-locks";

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

    /// <summary>Locks or unlocks one of the server's channels here and on the cluster's other nodes.</summary>
    public static void SetServerChannel(ChannelRegistry channels, ChatChannel channel, bool locked)
    {
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(channel);
        channel.Locked = locked;
        channels.Bus?.Send(new ClusterMessage(ClusterKind, Text: channel.Name, Flag: locked));
        if (channels.Bus?.Redis is { } redis)
        {
            try
            {
                var db = redis.GetDatabase();
                if (locked)
                    db.HashSet(StoreKey, channel.Name, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), flags: StackExchange.Redis.CommandFlags.FireAndForget);
                else
                    db.HashDelete(StoreKey, channel.Name, StackExchange.Redis.CommandFlags.FireAndForget);
            }
            catch (StackExchange.Redis.RedisException)
            {
                // The other nodes have the message; only a node starting later would miss it.
            }
        }
    }

    /// <summary>Locks or unlocks the <c>#spectator</c> of <paramref name="hostId"/>, who is on another node.</summary>
    public static void SetSpectatorElsewhere(PlayerRegistry players, int hostId, bool locked)
    {
        ArgumentNullException.ThrowIfNull(players);
        players.Bus?.Send(new ClusterMessage(ClusterKind, UserId: hostId, Text: "#spectator", Flag: locked));
    }

    /// <summary>Takes the other nodes' lock changes (once, at startup).</summary>
    public static void Listen(ChannelRegistry channels, PlayerRegistry players, Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(players);
        if (channels.Bus is not { Enabled: true } bus)
            return;
        // Locks made before this node started.
        if (bus.Redis is { } redis)
        {
            try
            {
                foreach (var entry in redis.GetDatabase().HashGetAll(StoreKey))
                {
                    if (channels.Get(entry.Name.ToString()) is { } locked)
                        locked.Locked = true;
                }
            }
            catch (StackExchange.Redis.RedisException ex)
            {
                // Without Redis just now: only the locks made from here on.
                logger?.LogWarning(ex, "Couldn't read the channel locks made before this node started; they apply from the next change.");
            }
        }
        bus.Handle(ClusterKind, m =>
        {
            if (m.Text == "#spectator")
            {
                if (players.GetByUserId(m.UserId) is { } host)
                    host.SpectatorChannel.Locked = m.Flag;
            }
            else if (m.Text is { } name && channels.Get(name) is { } channel)
            {
                channel.Locked = m.Flag;
            }
        });
    }
}

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using StackExchange.Redis;
using TomYum.Bancho;
using TomYum.Server.Bancho.Packets;
using TomYum.Server.Bancho.Packets.Match;
using TomYum.Server.Cluster;

namespace TomYum.Server.Bancho;

/// <summary>
/// Multiplayer across the cluster's nodes (docs/scaling.md, slice 5). A room lives on the node of the player who
/// made it. A player on another node has their room's packets (joining it, slots, ready, mods, scores, its
/// #multiplayer chat, leaving) sent there (<see cref="TryForward"/>), where they're handled for a stand-in session
/// that relays everything it's sent back to the player (<see cref="OnlinePlayer.Relay"/>), one packet at a time, in
/// order. Room ids are unique in the cluster (claimed in Redis, <c>tomyum:matches:node</c>), the lobby's rooms are
/// listed for every node (<c>tomyum:matches:lobby</c>), and lobby updates reach lobby viewers on every node.
/// Does nothing with the cluster off.
/// </summary>
public sealed class MatchCluster
{
    /// <summary>A player's room packets, for the room's node: UserId the player, Packets the packets, Text the stand-in.</summary>
    public const string PacketKind = "bancho.match-packet";

    /// <summary>A player joined (Flag) or left a room on another node: UserId the player, ExceptUserId the room, Text the room's node.</summary>
    public const string MemberKind = "bancho.match-member";

    /// <summary>Packets for every lobby viewer (Text: a room whose players are left out, if any).</summary>
    public const string LobbyKind = "bancho.lobby";

    /// <summary>A tournament client window's packets for a room on another node (following it, its state, its chat).</summary>
    public const string WatchKind = "bancho.match-watch";

    // A tournament window following a room elsewhere: "<match id>@<node>".
    private const string WatchStateKey = "cluster.match-watch";

    private const string NodeKey = "tomyum:matches:node";
    private const string LobbyKey = "tomyum:matches:lobby";
    private const string StateKey = "cluster.match";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ClusterBus _bus;
    private readonly ClusterNodes _nodes;
    private readonly IConnectionMultiplexer? _redis;
    private readonly ILogger<MatchCluster> _logger;
    private readonly ConcurrentDictionary<int, OnlinePlayer> _standIns = new();
    private readonly Channel<ClusterMessage> _incoming = Channel.CreateUnbounded<ClusterMessage>(new UnboundedChannelOptions { SingleReader = true });

    /// <summary>Multiplayer across the cluster for this node.</summary>
    public MatchCluster(ClusterBus bus, ClusterNodes nodes, ILogger<MatchCluster> logger, IConnectionMultiplexer? redis = null)
    {
        _bus = bus;
        _nodes = nodes;
        _logger = logger;
        _redis = redis;
    }

    /// <summary>Whether rooms are shared with other nodes.</summary>
    public bool Enabled => _bus.Enabled && _redis is not null;

    private string Self => _bus.NodeId;

    private sealed record StandIn(BanchoPresence Presence, string Build, bool Restricted);

    // A tournament window, described for the room's node: replies go to this one session (Token).
    private sealed record WatchStandIn(BanchoPresence Presence, string Build, bool Restricted, string Token);

    // The room's node: one stand-in per following window, by its session token.
    private readonly ConcurrentDictionary<string, OnlinePlayer> _watchers = new(StringComparer.Ordinal);

    // ---- room ids and the lobby ----

    /// <summary>Claims room id <paramref name="id"/> for this node; false when another node's room has it.</summary>
    public bool Claim(ushort id)
    {
        if (!Enabled)
            return true;
        try
        {
            return _redis!.GetDatabase().HashSet(NodeKey, (int)id, Self, When.NotExists);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            _logger.LogWarning(ex, "Cluster: couldn't claim room id {Id}; using it anyway.", id);
            return true;
        }
    }

    /// <summary>Room <paramref name="id"/> is gone.</summary>
    public void Release(ushort id) => Fire(db =>
    {
        db.HashDelete(NodeKey, (int)id, CommandFlags.FireAndForget);
        db.HashDelete(LobbyKey, (int)id, CommandFlags.FireAndForget);
    });

    /// <summary>Lists (or updates) <paramref name="match"/> for other nodes' lobbies.</summary>
    public void Publish(Match match)
    {
        ArgumentNullException.ThrowIfNull(match);
        if (!Enabled)
            return;
        var listing = Convert.ToBase64String(MatchBroadcast.EncodeMatch(ServerPacketId.NewMatch, match, sendPassword: false));
        Fire(db => db.HashSet(LobbyKey, (int)match.Id, listing, flags: CommandFlags.FireAndForget));
    }

    /// <summary>The node room <paramref name="id"/> is on, if any.</summary>
    public string? NodeOf(int id)
    {
        if (!Enabled || id is <= 0 or > ushort.MaxValue)
            return null;
        try
        {
            var node = _redis!.GetDatabase().HashGet(NodeKey, id);
            return node.IsNullOrEmpty ? null : node.ToString();
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            return null;
        }
    }

    /// <summary>The rooms on other live nodes, as NEW_MATCH packets for a lobby.</summary>
    public async Task<IReadOnlyList<byte[]>> RemoteLobbyAsync(CancellationToken cancellationToken)
    {
        if (!Enabled)
            return [];
        var live = (await _nodes.AllAsync(cancellationToken).ConfigureAwait(false)).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var db = _redis!.GetDatabase();
        var nodes = (await db.HashGetAllAsync(NodeKey).ConfigureAwait(false)).ToDictionary(e => e.Name.ToString(), e => e.Value.ToString());
        var list = new List<byte[]>();
        foreach (var entry in await db.HashGetAllAsync(LobbyKey).ConfigureAwait(false))
            if (nodes.TryGetValue(entry.Name.ToString(), out var node) && node != Self && live.Contains(node))
                list.Add(Convert.FromBase64String(entry.Value.ToString()));
        return list;
    }

    /// <summary>Clears this node's rooms from before a restart (they're gone).</summary>
    public async Task ClearOwnAsync()
    {
        if (!Enabled)
            return;
        var db = _redis!.GetDatabase();
        foreach (var entry in await db.HashGetAllAsync(NodeKey).ConfigureAwait(false))
            if (entry.Value == Self)
            {
                await db.HashDeleteAsync(NodeKey, entry.Name).ConfigureAwait(false);
                await db.HashDeleteAsync(LobbyKey, entry.Name).ConfigureAwait(false);
            }
    }

    /// <summary>Lobby packets for every node's lobby viewers (except players in room <paramref name="exceptMatchId"/>).</summary>
    public void ToLobbies(byte[] bytes, int exceptMatchId = 0)
    {
        if (Enabled)
            _bus.Send(new ClusterMessage(LobbyKind, Packets: bytes, Text: exceptMatchId.ToString(CultureInfo.InvariantCulture)));
    }

    // ---- the player's node ----

    /// <summary>The room on another node <paramref name="player"/> is in, if any.</summary>
    public static (int Id, string Node)? RemoteRoomOf(OnlinePlayer player)
    {
        ArgumentNullException.ThrowIfNull(player);
        return player.GetState<string>(StateKey) is { } state && state.Split('@', 2) is [var id, var node]
            ? (int.Parse(id, CultureInfo.InvariantCulture), node)
            : null;
    }

    private static readonly HashSet<ClientPacketId> RoomPackets =
    [
        ClientPacketId.PartMatch, ClientPacketId.MatchChangeSlot, ClientPacketId.MatchReady, ClientPacketId.MatchLock,
        ClientPacketId.MatchChangeSettings, ClientPacketId.MatchStart, ClientPacketId.MatchScoreUpdate, ClientPacketId.MatchComplete,
        ClientPacketId.MatchChangeMods, ClientPacketId.MatchLoadComplete, ClientPacketId.MatchNoBeatmap, ClientPacketId.MatchNotReady,
        ClientPacketId.MatchFailed, ClientPacketId.MatchHasBeatmap, ClientPacketId.MatchSkipRequest, ClientPacketId.MatchTransferHost,
        ClientPacketId.MatchChangeTeam, ClientPacketId.MatchInvite, ClientPacketId.MatchChangePassword,
    ];

    private static readonly byte[] RoomGone = new BanchoPacketWriter(32).WriteStringPacket(ServerPacketId.ChannelKick, "#multiplayer").ToArray();

    // The live nodes, asked of Redis at most every few seconds.
    private readonly Lock _liveGate = new();
    private HashSet<string> _live = new(StringComparer.Ordinal);
    private DateTime _liveAt = DateTime.MinValue;

    private bool IsLive(string node)
    {
        lock (_liveGate)
        {
            if (DateTime.UtcNow - _liveAt > TimeSpan.FromSeconds(5))
            {
                try
                {
                    _live = _nodes.AllAsync().GetAwaiter().GetResult().Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
                }
                catch (Exception ex) when (ex is RedisException or TimeoutException)
                {
                    return true; // can't tell: as if it were
                }
                _liveAt = DateTime.UtcNow;
            }
            return _live.Contains(node);
        }
    }

    private static readonly byte[] PartPacket = new BanchoPacketWriter(8).WritePacket((ServerPacketId)ClientPacketId.PartMatch, null).ToArray();

    /// <summary>
    /// Whether packet <paramref name="id"/> from <paramref name="player"/> is for a room on another node; it's then sent
    /// there and isn't handled here. Joining a room elsewhere first leaves the one they're in; making a room, joining one
    /// here and logging out leave the room elsewhere.
    /// </summary>
    public bool TryForward(OnlinePlayer player, ClientPacketId id, ReadOnlyMemory<byte> payload, ReadOnlyMemory<byte> packet,
        PlayerRegistry registry, MatchRegistry matches)
    {
        ArgumentNullException.ThrowIfNull(player);
        if (!Enabled || player.Relay is not null)
            return false;
        if (player.IsTournamentClient && TryForwardWatch(player, id, payload, packet))
            return true;
        var remote = RemoteRoomOf(player);

        if (id == ClientPacketId.JoinMatch && payload.Length >= 4)
        {
            var target = BitConverter.ToInt32(payload.Span[..4]);
            var node = NodeOf(target);
            if (node is null || node == Self)
            {
                LeaveRemote(player, registry);
                return false; // a room here (or none): handled here
            }
            if (matches.GetByUserId(player.UserId) is { } here)
                MatchBroadcast.RemovePlayer(here, player, registry, matches);
            if (remote is { } current && (current.Id != target || current.Node != node))
                LeaveRemote(player, registry);
            Send(player, packet, node);
            return true;
        }

        if (remote is not { } room)
            return false;
        if (!IsLive(room.Node))
        {
            // The room's node is gone, and the room with it: the player is out of it.
            player.RemoveState(StateKey);
            player.LeaveChannel("#multiplayer");
            player.Enqueue(RoomGone);
            return false;
        }
        if (id == ClientPacketId.CreateMatch || id == ClientPacketId.Logout)
        {
            LeaveRemote(player, registry);
            return false;
        }
        if (RoomPackets.Contains(id) || (id == ClientPacketId.SendPublicMessage && IsMultiplayerChat(payload.Span)))
        {
            Send(player, packet, room.Node);
            return true;
        }
        return false;
    }

    /// <summary>The room on another node a tournament window follows, if any.</summary>
    public static (int Id, string Node)? WatchedRemoteOf(OnlinePlayer player)
    {
        ArgumentNullException.ThrowIfNull(player);
        return player.GetState<string>(WatchStateKey) is { } state && state.Split('@', 2) is [var id, var node]
            ? (int.Parse(id, CultureInfo.InvariantCulture), node)
            : null;
    }

    private static readonly byte[] StopWatchingPacket = new BanchoPacketWriter(16)
        .WritePacket((ServerPacketId)ClientPacketId.TournamentLeaveMatchChannel, w => w.WriteInt32(0)).ToArray();

    // A tournament window asking about, following or leaving a room on another node, or chatting in it: sent there
    // (its own stand-in answers it, docs/scaling.md). True when it was.
    private bool TryForwardWatch(OnlinePlayer player, ClientPacketId id, ReadOnlyMemory<byte> payload, ReadOnlyMemory<byte> packet)
    {
        var watched = WatchedRemoteOf(player);
        if (id is ClientPacketId.TournamentMatchInfoRequest or ClientPacketId.TournamentJoinMatchChannel && payload.Length >= 4)
        {
            var target = BitConverter.ToInt32(payload.Span[..4]);
            var node = NodeOf(target);
            if (id == ClientPacketId.TournamentJoinMatchChannel && watched is { } before && (before.Id != target || before.Node != node))
                StopWatchingRemote(player);
            if (node is null || node == Self)
                return false; // a room here (or none): handled here
            if (id == ClientPacketId.TournamentJoinMatchChannel)
            {
                TournamentWatching.Stop(player, null); // not following one here any more
                player.SetState(WatchStateKey, string.Create(CultureInfo.InvariantCulture, $"{target}@{node}"));
            }
            SendWatch(player, packet, node);
            return true;
        }
        if (watched is not { } room)
            return false;
        if (!IsLive(room.Node))
        {
            player.RemoveState(WatchStateKey);
            player.LeaveChannel("#multiplayer");
            player.Enqueue(RoomGone);
            return false;
        }
        if (id == ClientPacketId.TournamentLeaveMatchChannel)
        {
            SendWatch(player, packet, room.Node);
            player.RemoveState(WatchStateKey);
            return true;
        }
        if (id == ClientPacketId.Logout)
        {
            StopWatchingRemote(player);
            return false;
        }
        if (id == ClientPacketId.SendPublicMessage && IsMultiplayerChat(payload.Span) && RemoteRoomOf(player) is null)
        {
            SendWatch(player, packet, room.Node);
            return true;
        }
        return false;
    }

    /// <summary>
    /// A BanchoBot command about <paramref name="caller"/>'s room typed somewhere else (a PM to BanchoBot) while the room
    /// is on another node: sent there as the room's chat. False when they're in no room elsewhere.
    /// </summary>
    public bool ForwardRoomCommand(OnlinePlayer caller, string text)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (!Enabled || caller.Relay is not null || RemoteRoomOf(caller) is not { } room || !IsLive(room.Node))
            return false;
        var packet = new BanchoPacketWriter(64 + text.Length * 3)
            .WritePacket((ServerPacketId)ClientPacketId.SendPublicMessage,
                w => w.WriteString(string.Empty).WriteString(text).WriteString("#multiplayer").WriteInt32(0))
            .ToArray();
        Send(caller, packet, room.Node);
        return true;
    }

    /// <summary>Stops a tournament window following a room on another node, if it does.</summary>
    public void StopWatchingRemote(OnlinePlayer player)
    {
        ArgumentNullException.ThrowIfNull(player);
        if (WatchedRemoteOf(player) is not { } room)
            return;
        SendWatch(player, StopWatchingPacket, room.Node);
        player.RemoveState(WatchStateKey);
    }

    private void SendWatch(OnlinePlayer player, ReadOnlyMemory<byte> packet, string node)
    {
        var standIn = JsonSerializer.Serialize(new WatchStandIn(player.Presence, player.Build.Version, player.IsRestricted, player.Token), Json);
        _bus.Send(new ClusterMessage(WatchKind, UserId: player.UserId, Packets: packet.ToArray(), Text: standIn), node);
    }

    /// <summary>Leaves the room on another node <paramref name="player"/> is in, if any.</summary>
    public void LeaveRemote(OnlinePlayer player, PlayerRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(player);
        if (RemoteRoomOf(player) is not { } room)
            return;
        Send(player, PartPacket, room.Node);
        player.RemoveState(StateKey);
    }

    private void Send(OnlinePlayer player, ReadOnlyMemory<byte> packet, string node)
    {
        var standIn = JsonSerializer.Serialize(new StandIn(player.Presence, player.Build.Version, player.IsRestricted), Json);
        _bus.Send(new ClusterMessage(PacketKind, UserId: player.UserId, Packets: packet.ToArray(), Text: standIn), node);
    }

    private static bool IsMultiplayerChat(ReadOnlySpan<byte> payload)
    {
        var reader = new BanchoPacketReader(payload);
        _ = reader.ReadString();
        _ = reader.ReadString();
        return reader.ReadString() == "#multiplayer";
    }

    // ---- the room's node ----

    /// <summary>A stand-in for a player on another node left a room here (kicked, or the room closed).</summary>
    public void StandInLeft(OnlinePlayer standIn, ushort matchId)
    {
        ArgumentNullException.ThrowIfNull(standIn);
        if (standIn.Relay is null)
            return;
        _bus.Send(new ClusterMessage(MemberKind, UserId: standIn.UserId, ExceptUserId: matchId, Flag: false, Text: Self));
        _standIns.TryRemove(new KeyValuePair<int, OnlinePlayer>(standIn.UserId, standIn));
    }

    /// <summary>Both sides (once, at startup).</summary>
    public void Listen(PlayerRegistry registry, ChannelRegistry channels, MatchRegistry matches, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(registry);
        if (!Enabled)
            return;

        _bus.Handle(PacketKind, m => _incoming.Writer.TryWrite(m));
        _bus.Handle(WatchKind, m => _incoming.Writer.TryWrite(m));
        _ = Task.Run(() => RunAsync(registry, channels, matches, services));

        _bus.Handle(MemberKind, m =>
        {
            if (registry.GetByUserId(m.UserId) is not { } player)
                return;
            if (m.Flag)
                player.SetState(StateKey, $"{m.ExceptUserId}@{m.Text}");
            else if (RemoteRoomOf(player) is { } room && room.Id == m.ExceptUserId)
                player.RemoveState(StateKey);
        });

        _bus.Handle(LobbyKind, m =>
        {
            var except = int.TryParse(m.Text, CultureInfo.InvariantCulture, out var id) ? id : 0;
            foreach (var player in registry.All)
                if (player.InLobby && (except == 0 || RemoteRoomOf(player)?.Id != except) && matches.GetByUserId(player.UserId)?.Id != except)
                    player.Enqueue(m.Packets ?? []);
        });
    }

    // The other nodes' players' room packets, one at a time, in the order they came.
    private async Task RunAsync(PlayerRegistry registry, ChannelRegistry channels, MatchRegistry matches, IServiceProvider services)
    {
        await foreach (var message in _incoming.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                if (services.GetService<BanchoPacketDispatcher>() is not { } dispatcher || message.Text is not { } json)
                    continue;
                if (message.Kind == WatchKind)
                {
                    await WatchPacketAsync(dispatcher, registry, channels, matches, services, message, json).ConfigureAwait(false);
                    continue;
                }
                if (JsonSerializer.Deserialize<StandIn>(json, Json) is not { } described)
                    continue;
                var userId = message.UserId;
                var standIn = _standIns.GetOrAdd(userId, _ => new OnlinePlayer("cluster~" + userId.ToString(CultureInfo.InvariantCulture), described.Presence)
                {
                    Relay = bytes => registry.EnqueueToUser(userId, bytes),
                    Build = ClientBuild.Parse(described.Build),
                });
                standIn.IsRestricted = described.Restricted;

                var before = matches.GetByUserId(userId)?.Id;
                var reply = await dispatcher.DispatchAsync(standIn, registry, channels, matches, services, message.Packets ?? []).ConfigureAwait(false);
                if (reply.Length > 0)
                    registry.EnqueueToUser(userId, reply);
                var after = matches.GetByUserId(userId)?.Id;

                if (before != after)
                {
                    if (before is { } left)
                        _bus.Send(new ClusterMessage(MemberKind, UserId: userId, ExceptUserId: left, Flag: false, Text: Self));
                    if (after is { } joined)
                        _bus.Send(new ClusterMessage(MemberKind, UserId: userId, ExceptUserId: joined, Flag: true, Text: Self));
                }
                if (after is null)
                    _standIns.TryRemove(userId, out _);
            }
#pragma warning disable CA1031 // one bad packet mustn't stop the rooms
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _logger.LogWarning(ex, "Cluster: a room packet from user {UserId} on {Node} failed.", message.UserId, message.FromNode);
            }
        }
    }

    // A tournament window's packet on the room's node: handled for its own stand-in, whose replies go back to that window.
    private async Task WatchPacketAsync(BanchoPacketDispatcher dispatcher, PlayerRegistry registry, ChannelRegistry channels,
        MatchRegistry matches, IServiceProvider services, ClusterMessage message, string json)
    {
        if (JsonSerializer.Deserialize<WatchStandIn>(json, Json) is not { } described || described.Token.Length == 0)
            return;
        var token = described.Token;
        var standIn = _watchers.GetOrAdd(token, _ => new OnlinePlayer("cluster~watch~" + token, described.Presence)
        {
            Relay = bytes => registry.EnqueueToSession(token, bytes),
            Build = ClientBuild.Parse(described.Build),
            IsTournamentClient = true,
        });
        standIn.IsRestricted = described.Restricted;
        var reply = await dispatcher.DispatchAsync(standIn, registry, channels, matches, services, message.Packets ?? []).ConfigureAwait(false);
        if (reply.Length > 0)
            registry.EnqueueToSession(token, reply);
        if (standIn.WatchingMatchId is null)
            _watchers.TryRemove(token, out _); // not following anything here: nothing to keep
    }

    private void Fire(Action<IDatabase> write)
    {
        if (!Enabled)
            return;
        try
        {
            write(_redis!.GetDatabase());
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            _logger.LogWarning(ex, "Cluster: couldn't update the shared room list.");
        }
    }
}

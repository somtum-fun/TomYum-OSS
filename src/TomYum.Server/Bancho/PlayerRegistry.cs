using System.Collections.Concurrent;
using System.Security.Cryptography;
using TomYum.Bancho;
using TomYum.Server.Cluster;

namespace TomYum.Server.Bancho;

/// <summary>
/// In-memory registry of the players online on this node, indexed by both session token and
/// user id. Thread-safe for concurrent poll requests. With the cluster on (docs/scaling.md), each
/// session stays on its node: broadcasts and messages for players on other nodes go over the
/// <see cref="Bus"/>, and this node's players are listed in the <see cref="Directory"/>.
/// </summary>
public sealed class PlayerRegistry
{
    private readonly ConcurrentDictionary<string, OnlinePlayer> _byToken = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, OnlinePlayer> _byUserId = new();

    /// <summary>Messages to and from the other nodes (null, or off: this node is alone).</summary>
    public ClusterBus? Bus { get; init; }

    /// <summary>Who's online on which node (null, or off: this node is alone).</summary>
    public OnlineDirectory? Directory { get; init; }

    /// <summary>The cluster's live nodes (null, or off: this node is alone).</summary>
    public ClusterNodes? Nodes { get; init; }

    /// <summary>How long the other nodes' online list is reused for (every login reads it: one read serves them all).</summary>
    public static readonly TimeSpan RemoteOnlineKept = TimeSpan.FromSeconds(2);

    private readonly Lock _remoteLock = new();
    private IReadOnlyList<OnlineEntry> _remoteOnline = [];
    private DateTime _remoteOnlineAt = DateTime.MinValue;
    private Task<IReadOnlyList<OnlineEntry>>? _remoteRead;

    /// <summary>
    /// Everyone online on the other nodes (empty when this node is alone), restricted players included: read from Redis at
    /// most every <see cref="RemoteOnlineKept"/>, one read shared by everyone asking meanwhile (a login storm would
    /// otherwise read every node's whole list once per login), and the last list when Redis is slow.
    /// </summary>
    public Task<IReadOnlyList<OnlineEntry>> RemoteOnlineAsync(CancellationToken cancellationToken = default)
    {
        if (Directory is not { Enabled: true } || Nodes is null)
            return Task.FromResult<IReadOnlyList<OnlineEntry>>([]);
        lock (_remoteLock)
        {
            if (DateTime.UtcNow - _remoteOnlineAt < RemoteOnlineKept)
                return Task.FromResult(_remoteOnline);
            return _remoteRead ??= ReadRemoteOnlineAsync();
        }
    }

    private async Task<IReadOnlyList<OnlineEntry>> ReadRemoteOnlineAsync()
    {
        try
        {
            var nodes = await Nodes!.AllAsync().ConfigureAwait(false);
            var list = await Directory!.RemoteAsync(nodes.Select(n => n.Id)).ConfigureAwait(false);
            lock (_remoteLock)
            {
                _remoteOnline = list;
                _remoteOnlineAt = DateTime.UtcNow;
            }
            return list;
        }
        catch (StackExchange.Redis.RedisException)
        {
            return _remoteOnline; // slow or away: the last list, rather than a failed login
        }
        finally
        {
            lock (_remoteLock)
                _remoteRead = null;
        }
    }

    /// <summary>
    /// <paramref name="userId"/> online on this node or another (game or IRC), or null. A player on another node is
    /// as of their last update there.
    /// </summary>
    public async Task<OnlineView?> FindAsync(int userId, CancellationToken cancellationToken = default)
    {
        if (GetByUserId(userId) is { } local)
            return new OnlineView(local.Presence, local.Build, local.IsRestricted, local.IsIrc, local);
        if (Directory is not { Enabled: true } directory)
            return null;
        var entry = await directory.GetRemoteAsync(userId, cancellationToken).ConfigureAwait(false);
        return entry is null ? null : new OnlineView(entry.Presence, ClientBuild.Parse(entry.Build), entry.Restricted, entry.Irc, null);
    }

    /// <summary>The player online as <paramref name="username"/> on this node or another, or null.</summary>
    public async Task<OnlineView?> FindByUsernameAsync(string username, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(username);
        if ((GetByUsername(username) ?? GetByUsername(username.Replace('_', ' '))) is { } local)
            return new OnlineView(local.Presence, local.Build, local.IsRestricted, local.IsIrc, local);
        if (Directory is not { Enabled: true } directory
            || await directory.UserIdOfAsync(username, cancellationToken).ConfigureAwait(false) is not { } userId)
            return null;
        return await FindAsync(userId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Those of <paramref name="userIds"/> online on other nodes (empty when this node is alone).</summary>
    public async Task<IReadOnlyDictionary<int, OnlineEntry>> RemoteAsync(IReadOnlyCollection<int> userIds, CancellationToken cancellationToken = default)
    {
        if (Directory is not { Enabled: true } directory)
            return new Dictionary<int, OnlineEntry>();
        return await directory.GetManyRemoteAsync(userIds, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Message kinds this registry sends between nodes.</summary>
    public static class Kinds
    {
        /// <summary>Packets for everyone (except <see cref="ClusterMessage.ExceptUserId"/>).</summary>
        public const string All = "bancho.all";

        /// <summary>Packets about player <see cref="ClusterMessage.UserId"/> (presence, stats); <see cref="ClusterMessage.Flag"/>: a status update.</summary>
        public const string About = "bancho.about";

        /// <summary>Packets for player <see cref="ClusterMessage.UserId"/>, wherever they are.</summary>
        public const string ToUser = "bancho.to-user";

        /// <summary>Packets for the players in <see cref="ClusterMessage.Text"/> (comma-separated ids), wherever they are.</summary>
        public const string ToUsers = "bancho.to-users";

        /// <summary>Packets for one session, <see cref="ClusterMessage.Text"/> (its token): a tournament client's window.</summary>
        public const string ToSession = "bancho.to-session";
    }

    /// <summary>Takes the other nodes' broadcasts and messages for this node's players (once, at startup).</summary>
    public void ListenToCluster()
    {
        if (Bus is not { Enabled: true } bus)
            return;
        bus.Handle(Kinds.All, m => DeliverToAll(m.Packets ?? [], m.ExceptUserId));
        bus.Handle(Kinds.About, m => DeliverAbout(m.UserId, m.Packets ?? [], m.ExceptUserId, m.Flag));
        bus.Handle(Kinds.ToUser, m => GetByUserId(m.UserId)?.Enqueue(m.Packets ?? []));
        bus.Handle(Kinds.ToSession, m =>
        {
            if (m.Text is { } token)
                GetByToken(token)?.Enqueue(m.Packets ?? []);
        });
        bus.Handle(Kinds.ToUsers, m =>
        {
            foreach (var id in (m.Text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
                if (int.TryParse(id, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var userId))
                    GetByUserId(userId)?.Enqueue(m.Packets ?? []);
        });
    }

    /// <summary>Lists (or updates) <paramref name="player"/> in the cluster's directory.</summary>
    public void Publish(OnlinePlayer player)
    {
        ArgumentNullException.ThrowIfNull(player);
        // Not BanchoBot: every node has its own.
        if (Directory is { Enabled: true } directory && !player.IsTournamentClient && player.UserId != BanchoBot.UserId
            && GetByUserId(player.UserId) == player)
            directory.Put(player.Presence, player.IsRestricted, player.IsIrc, player.Build.Version);
    }

    /// <summary>Number of players currently online on this node.</summary>
    public int Count => _byUserId.Count;

    /// <summary>
    /// A snapshot of all online players (safe to enumerate while others mutate). Tournament client
    /// windows aren't players of their own and aren't in it.
    /// </summary>
    public IReadOnlyCollection<OnlinePlayer> All => _byUserId.Values.ToArray();

    // Each player's own session by name (case-insensitive; a session's name never changes), so a lookup by name
    // (PMs, IRC, osu!direct and leaderboard requests) doesn't scan every session.
    private readonly ConcurrentDictionary<string, OnlinePlayer> _byName = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A snapshot of every session, tournament client windows included.</summary>
    public IReadOnlyCollection<OnlinePlayer> AllSessions => _byToken.Values.ToArray();

    /// <summary>The most tournament client windows one account has open at once (osu!'s client shows up to 16 players).</summary>
    public const int MaxTournamentClients = 16;

    private readonly Lock _tournamentGate = new();

    // Each account's tournament client windows (most have none), so a lookup by user never scans every session.
    private readonly ConcurrentDictionary<int, ConcurrentDictionary<string, OnlinePlayer>> _tournamentByUserId = new();

    /// <summary>
    /// Adds a tournament client window for <paramref name="presence"/>'s account: its own token, next
    /// to (not instead of) the player's own session, which stays the one found by user id. Null when
    /// the account already has <see cref="MaxTournamentClients"/> windows open.
    /// </summary>
    public OnlinePlayer? AddTournamentClient(BanchoPresence presence)
    {
        ArgumentNullException.ThrowIfNull(presence);
        lock (_tournamentGate)
        {
            var windows = _tournamentByUserId.GetOrAdd(presence.UserId, _ => new ConcurrentDictionary<string, OnlinePlayer>(StringComparer.Ordinal));
            if (windows.Count >= MaxTournamentClients)
                return null;
            var token = NewToken();
            var player = new OnlinePlayer(token, presence) { IsTournamentClient = true };
            _byToken[token] = player;
            windows[token] = player;
            return player;
        }
    }

    /// <summary>The sessions of <paramref name="userId"/> (the game, tournament windows) spectating <paramref name="hostUserId"/>.</summary>
    /// <remarks>
    /// Called once per spectator for every frame bundle, #spectator line and join, so it looks the user up instead of
    /// scanning every session (with 1,000 watching one player, the scan was ~10⁹ steps a second and stalled the server).
    /// </remarks>
    public IEnumerable<OnlinePlayer> SpectatingSessions(int userId, int hostUserId)
    {
        var main = _byUserId.TryGetValue(userId, out var player) && player.SpectatingUserId == hostUserId ? player : null;
        if (!_tournamentByUserId.TryGetValue(userId, out var windows) || windows.IsEmpty)
            return main is null ? [] : [main];
        var sessions = new List<OnlinePlayer>(windows.Count + 1);
        if (main is not null)
            sessions.Add(main);
        foreach (var window in windows.Values)
            if (window.SpectatingUserId == hostUserId)
                sessions.Add(window);
        return sessions;
    }

    /// <summary>
    /// Registers <paramref name="presence"/> as a new online session, minting a fresh
    /// opaque token. If the user is already online elsewhere, the prior session is evicted
    /// first (one active bancho session per user, mirroring stable behaviour).
    /// </summary>
    public OnlinePlayer Add(BanchoPresence presence)
    {
        ArgumentNullException.ThrowIfNull(presence);

        if (_byUserId.TryRemove(presence.UserId, out var existing))
        {
            _byToken.TryRemove(existing.Token, out _);
            _byName.TryRemove(new KeyValuePair<string, OnlinePlayer>(existing.Presence.Username, existing));
            existing.ReleaseQueue();
        }

        var token = NewToken();
        var player = new OnlinePlayer(token, presence);
        _byToken[token] = player;
        _byUserId[presence.UserId] = player;
        _byName[presence.Username] = player;
        Publish(player);
        return player;
    }

    /// <summary>Looks up an online player by session token, or <c>null</c> when not found.</summary>
    public OnlinePlayer? GetByToken(string token) =>
        _byToken.TryGetValue(token, out var player) ? player : null;

    /// <summary>Looks up an online player by user id, or <c>null</c> when not found.</summary>
    public OnlinePlayer? GetByUserId(int userId) =>
        _byUserId.TryGetValue(userId, out var player) ? player : null;

    /// <summary>Looks up an online player by username (case-insensitive), or <c>null</c> when not found.</summary>
    public OnlinePlayer? GetByUsername(string username) =>
        username is not null && _byName.TryGetValue(username, out var player) ? player : null;

    /// <summary>Removes a session (logout or reap). Idempotent.</summary>
    public void Remove(string token)
    {
        if (_byToken.TryRemove(token, out var player))
        {
            player.ReleaseQueue();
            if (player.IsTournamentClient)
            {
                lock (_tournamentGate)
                {
                    if (_tournamentByUserId.TryGetValue(player.UserId, out var windows))
                    {
                        windows.TryRemove(token, out _);
                        if (windows.IsEmpty)
                            _tournamentByUserId.TryRemove(player.UserId, out _);
                    }
                }
            }
            // Only the session found by user id: a tournament window leaving isn't the player leaving.
            if (_byUserId.TryRemove(new KeyValuePair<int, OnlinePlayer>(player.UserId, player)))
            {
                _byName.TryRemove(new KeyValuePair<string, OnlinePlayer>(player.Presence.Username, player));
                Directory?.Remove(player.UserId, player.Presence.Username);
            }
        }
    }

    /// <summary>
    /// Queues already-framed packet bytes onto every online player's outbound queue,
    /// optionally skipping the player with <paramref name="exceptUserId"/> (typically the
    /// originator of a broadcast — e.g. a chat sender or a player whose own action changed).
    /// </summary>
    public void EnqueueToAll(ReadOnlySpan<byte> framedPackets, int exceptUserId = 0)
    {
        Bus?.Send(new ClusterMessage(Kinds.All, ExceptUserId: exceptUserId, Packets: framedPackets.ToArray()));
        DeliverToAll(framedPackets, exceptUserId);
    }

    /// <summary>
    /// Queues packets for player <paramref name="userId"/>, on this node or another. True when they're on
    /// this node (a player on another node gets it too, but this node can't tell).
    /// </summary>
    public bool EnqueueToUser(int userId, ReadOnlySpan<byte> framedPackets)
    {
        if (GetByUserId(userId) is { } player)
        {
            player.Enqueue(framedPackets);
            return true;
        }
        Bus?.Send(new ClusterMessage(Kinds.ToUser, UserId: userId, Packets: framedPackets.ToArray()));
        return false;
    }

    /// <summary>
    /// Queues packets for one session (by its token), on this node or the one its token names: a tournament client's
    /// windows share an account, so <see cref="EnqueueToUser"/> can't tell them apart.
    /// </summary>
    public void EnqueueToSession(string token, ReadOnlySpan<byte> framedPackets)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (GetByToken(token) is { } player)
        {
            player.Enqueue(framedPackets);
            return;
        }
        if (Bus is { Enabled: true } bus && NodeOfToken(token) is { } node)
            bus.Send(new ClusterMessage(Kinds.ToSession, Packets: framedPackets.ToArray(), Text: token), node);
    }

    /// <summary>Queues packets for players who aren't on this node, wherever they are: one message to the other nodes.</summary>
    public void EnqueueToUsersElsewhere(IReadOnlyCollection<int> userIds, ReadOnlySpan<byte> framedPackets)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        if (userIds.Count == 0 || Bus is not { Enabled: true } bus)
            return;
        bus.Send(new ClusterMessage(Kinds.ToUsers, Packets: framedPackets.ToArray(),
            Text: string.Join(',', userIds.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
    }

    private void DeliverToAll(ReadOnlySpan<byte> framedPackets, int exceptUserId)
    {
        // Snapshot the values; ConcurrentDictionary enumeration is safe but we also avoid
        // holding any lock across the per-player enqueue (each player locks its own queue).
        foreach (var player in _byToken.Values)
        {
            if (player.UserId == exceptUserId)
            {
                continue;
            }

            player.Enqueue(framedPackets);
        }
    }

    /// <summary>
    /// Queues packets about <paramref name="subject"/> (presence, stats) to the players who can see
    /// them: everyone except <paramref name="exceptUserId"/>, or only the subject itself when it's
    /// restricted (restricted players are invisible to others). A status update (<paramref name="isUpdate"/>)
    /// also skips players whose filter doesn't want it (<see cref="PresenceFilter"/>); a login announcement
    /// goes to everyone, so their user list stays right.
    /// </summary>
    public void EnqueueAbout(OnlinePlayer subject, ReadOnlySpan<byte> framedPackets, int exceptUserId = 0, bool isUpdate = true)
    {
        ArgumentNullException.ThrowIfNull(subject);

        Publish(subject);
        if (subject.IsRestricted)
        {
            if (subject.UserId != exceptUserId)
                subject.Enqueue(framedPackets);
            return;
        }

        Bus?.Send(new ClusterMessage(Kinds.About, UserId: subject.UserId, ExceptUserId: exceptUserId, Packets: framedPackets.ToArray(), Flag: isUpdate));
        DeliverAbout(subject.UserId, framedPackets, exceptUserId, isUpdate);
    }

    private void DeliverAbout(int subjectUserId, ReadOnlySpan<byte> framedPackets, int exceptUserId, bool isUpdate)
    {
        foreach (var player in _byToken.Values)
        {
            if (player.UserId == exceptUserId)
                continue;
            if (isUpdate && player.UserId != subjectUserId && !Wants(player, subjectUserId))
                continue;
            player.Enqueue(framedPackets);
        }
    }

    private static bool Wants(OnlinePlayer viewer, int subjectUserId) => viewer.PresenceFilter switch
    {
        PresenceFilter.None => false,
        PresenceFilter.Friends => viewer.Friends.Contains(subjectUserId),
        _ => true,
    };

    /// <summary>Whether the player <paramref name="viewerUserId"/> may see <paramref name="subject"/> (restricted players only see themselves).</summary>
    public static bool IsVisibleTo(OnlinePlayer subject, int viewerUserId)
    {
        ArgumentNullException.ThrowIfNull(subject);
        return !subject.IsRestricted || subject.UserId == viewerUserId;
    }

    private string NewToken()
    {
        var random = Guid.NewGuid().ToString("N") + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        // With the cluster on, a token says which node its session is on (polls reaching another node are forwarded).
        return Bus is { Enabled: true } bus ? bus.NodeId + TokenNodeSeparator + random : random;
    }

    /// <summary>Between the node id and the rest of a token, with the cluster on.</summary>
    public const char TokenNodeSeparator = '~';

    /// <summary>The node a token's session is on, if the token says (the cluster is on).</summary>
    public static string? NodeOfToken(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        var at = token.IndexOf(TokenNodeSeparator, StringComparison.Ordinal);
        return at > 0 ? token[..at] : null;
    }
}

/// <summary>A player online somewhere in the cluster (<see cref="PlayerRegistry.FindAsync"/>).</summary>
/// <param name="Presence">Their presence and stats.</param>
/// <param name="Build">The game's build they logged in with.</param>
/// <param name="Restricted">Restricted.</param>
/// <param name="Irc">An IRC session rather than the game.</param>
/// <param name="Local">Their session, when it's on this node.</param>
public sealed record OnlineView(BanchoPresence Presence, ClientBuild Build, bool Restricted, bool Irc, OnlinePlayer? Local);

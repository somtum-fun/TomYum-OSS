using System.Collections.Concurrent;
using System.Security.Cryptography;
using TomYum.Bancho;

namespace TomYum.Server.Bancho;

/// <summary>
/// In-memory registry of currently online players, indexed by both session token and
/// user id. Thread-safe for concurrent poll requests. This is the single-node online
/// state store; a Redis-backed cross-node registry replaces/augments it in a later
/// slice (ADR-0003).
/// </summary>
public sealed class PlayerRegistry
{
    private readonly ConcurrentDictionary<string, OnlinePlayer> _byToken = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, OnlinePlayer> _byUserId = new();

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
                _byName.TryRemove(new KeyValuePair<string, OnlinePlayer>(player.Presence.Username, player));
        }
    }

    /// <summary>
    /// Queues already-framed packet bytes onto every online player's outbound queue,
    /// optionally skipping the player with <paramref name="exceptUserId"/> (typically the
    /// originator of a broadcast — e.g. a chat sender or a player whose own action changed).
    /// </summary>
    public void EnqueueToAll(ReadOnlySpan<byte> framedPackets, int exceptUserId = 0)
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

        if (subject.IsRestricted)
        {
            if (subject.UserId != exceptUserId)
                subject.Enqueue(framedPackets);
            return;
        }

        foreach (var player in _byToken.Values)
        {
            if (player.UserId == exceptUserId)
                continue;
            if (isUpdate && player.UserId != subject.UserId && !Wants(player, subject.UserId))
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

    private static string NewToken() => Guid.NewGuid().ToString("N") +
        Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
}

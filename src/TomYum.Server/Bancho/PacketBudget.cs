using System.Collections.Frozen;
using TomYum.Bancho;

namespace TomYum.Server.Bancho;

/// <summary>
/// How many of the packets that make work for other players (or the database) one session may send in
/// <see cref="Window"/>: presence and room changes go to everyone online or in the lobby, so a client sending
/// hundreds a poll would fill everybody's queue. Kept per session (<see cref="OnlinePlayer"/>), not per account:
/// a tournament client's windows each have their own. The numbers are far above what a client sends, a login
/// burst included; a packet over its budget is dropped.
/// </summary>
public sealed class PacketBudget
{
    /// <summary>The window the budgets are counted in.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

    private static readonly FrozenDictionary<ClientPacketId, (string Bucket, int Limit)> Budgets = new Dictionary<ClientPacketId, (string, int)>
    {
        // To every online player (stats/presence).
        [ClientPacketId.ChangeAction] = ("action", 60),
        // To the room and the whole lobby (UPDATE_MATCH).
        [ClientPacketId.CreateMatch] = ("room", 120),
        [ClientPacketId.MatchChangeSlot] = ("room", 120),
        [ClientPacketId.MatchReady] = ("room", 120),
        [ClientPacketId.MatchNotReady] = ("room", 120),
        [ClientPacketId.MatchLock] = ("room", 120),
        [ClientPacketId.MatchChangeSettings] = ("room", 120),
        [ClientPacketId.MatchStart] = ("room", 120),
        [ClientPacketId.MatchComplete] = ("room", 120),
        [ClientPacketId.MatchFailed] = ("room", 120),
        [ClientPacketId.MatchLoadComplete] = ("room", 120),
        [ClientPacketId.MatchSkipRequest] = ("room", 120),
        [ClientPacketId.MatchChangeMods] = ("room", 120),
        [ClientPacketId.MatchNoBeatmap] = ("room", 120),
        [ClientPacketId.MatchHasBeatmap] = ("room", 120),
        [ClientPacketId.MatchChangeTeam] = ("room", 120),
        [ClientPacketId.MatchChangePassword] = ("room", 120),
        [ClientPacketId.MatchTransferHost] = ("room", 120),
        [ClientPacketId.JoinMatch] = ("room", 120),
        [ClientPacketId.PartMatch] = ("room", 120),
        [ClientPacketId.MatchScoreUpdate] = ("match-score", 120),
        [ClientPacketId.MatchInvite] = ("match-invite", 15),
        // Every room sent back; the lobby list.
        [ClientPacketId.JoinLobby] = ("lobby", 30),
        [ClientPacketId.PartLobby] = ("lobby", 30),
        // Everyone online / batches of users sent back.
        [ClientPacketId.UserPresenceRequestAll] = ("presence-all", 20),
        [ClientPacketId.UserStatsRequest] = ("stats-req", 60),
        [ClientPacketId.UserPresenceRequest] = ("presence-req", 60),
        // Database lookups of up to thousands of maps each.
        [ClientPacketId.BeatmapInfoRequest] = ("beatmap-info", 40),
        // Channel member lists change for everyone in them (logins and IRC join many at once).
        [ClientPacketId.ChannelJoin] = ("channel", 200),
        [ClientPacketId.ChannelPart] = ("channel", 200),
        // Database writes.
        [ClientPacketId.FriendAdd] = ("friends", 40),
        [ClientPacketId.FriendRemove] = ("friends", 40),
        // The spectated player and their other spectators are told.
        [ClientPacketId.StartSpectating] = ("spectating", 100),
        [ClientPacketId.StopSpectating] = ("spectating", 100),
        [ClientPacketId.CantSpectate] = ("spectating", 100),
        [ClientPacketId.SpectateFrames] = ("spectate-frames", 400),
        [ClientPacketId.ErrorReport] = ("error-report", 10),
    }.ToFrozenDictionary();

    private readonly Dictionary<string, RateLimit> _buckets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _warned = new(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="id"/> is one with a budget.</summary>
    public static bool IsBudgeted(ClientPacketId id) => Budgets.ContainsKey(id);

    /// <summary>
    /// Counts one <paramref name="id"/> at <paramref name="now"/>: true when it's within its budget (or has
    /// none). <paramref name="firstRefusal"/> is true the first time a bucket is over in a window (to log once).
    /// </summary>
    public bool TryTake(ClientPacketId id, DateTimeOffset now, out bool firstRefusal)
    {
        firstRefusal = false;
        if (!Budgets.TryGetValue(id, out var budget))
            return true;
        lock (_buckets)
        {
            if (!_buckets.TryGetValue(budget.Bucket, out var limit))
                _buckets[budget.Bucket] = limit = new RateLimit(budget.Limit, Window);
            if (limit.TryTake(now))
                return true;
            if (!_warned.TryGetValue(budget.Bucket, out var warned) || now - warned >= Window)
            {
                _warned[budget.Bucket] = now;
                firstRefusal = true;
            }
            return false;
        }
    }
}

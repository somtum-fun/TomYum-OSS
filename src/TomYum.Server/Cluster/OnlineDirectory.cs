using System.Text.Json;
using StackExchange.Redis;
using TomYum.Bancho;

namespace TomYum.Server.Cluster;

/// <summary>A player online on some node, as the other nodes see them.</summary>
/// <param name="Node">The node their session is on.</param>
/// <param name="Presence">Their presence and stats as of their last change.</param>
/// <param name="Restricted">Restricted (only they see themselves).</param>
/// <param name="Irc">An IRC session rather than the game.</param>
/// <param name="Build">The game's version they logged in with (<see cref="ClientBuild.Version"/>).</param>
public sealed record OnlineEntry(string Node, BanchoPresence Presence, bool Restricted, bool Irc, string Build = "");

/// <summary>
/// Who's online on which node (docs/scaling.md, slice 2). Each node keeps its own players in
/// <c>tomyum:online:node:&lt;id&gt;</c> (user id → <see cref="OnlineEntry"/>), which expires when the node stops
/// reporting (<see cref="Refresh"/> with each node report), and <c>tomyum:online:where</c> says which node each
/// player is on. A player listed on a node that's gone counts as offline. With the cluster off, nothing is kept:
/// the registry itself is the whole picture.
/// </summary>
public sealed class OnlineDirectory
{
    /// <summary>User id → node.</summary>
    public const string WhereKey = "tomyum:online:where";

    /// <summary>Lowercased username → user id, for everyone listed.</summary>
    public const string NamesKey = "tomyum:online:names";

    /// <summary>One node's players.</summary>
    public static string NodeKey(string node) => "tomyum:online:node:" + node;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ClusterLeadership _leadership;
    private readonly ILogger<OnlineDirectory> _logger;
    private readonly IConnectionMultiplexer? _redis;

    /// <summary>The directory for this node.</summary>
    public OnlineDirectory(ClusterLeadership leadership, ILogger<OnlineDirectory> logger, IConnectionMultiplexer? redis = null)
    {
        _leadership = leadership;
        _logger = logger;
        _redis = redis;
    }

    /// <summary>Whether there's a directory (the cluster is on).</summary>
    public bool Enabled => _leadership.Clustered;

    private string Self => _leadership.NodeId;

    /// <summary>Lists (or updates) a player of this node. Doesn't wait.</summary>
    /// <param name="presence">Their presence now.</param>
    /// <param name="restricted">Whether they're restricted.</param>
    /// <param name="irc">Whether it's an IRC session.</param>
    /// <param name="build">The game's version they logged in with.</param>
    public void Put(BanchoPresence presence, bool restricted, bool irc, string build = "")
    {
        ArgumentNullException.ThrowIfNull(presence);
        if (!Enabled)
            return;
        var entry = JsonSerializer.Serialize(new OnlineEntry(Self, presence, restricted, irc, build), Json);
        Fire(db =>
        {
            db.HashSet(NodeKey(Self), presence.UserId, entry, flags: CommandFlags.FireAndForget);
            db.HashSet(WhereKey, presence.UserId, Self, flags: CommandFlags.FireAndForget);
            db.HashSet(NamesKey, NameKey(presence.Username), presence.UserId, flags: CommandFlags.FireAndForget);
            db.KeyExpire(NodeKey(Self), ClusterNodes.ExpireAfter, CommandFlags.FireAndForget);
        });
    }

    /// <summary>Takes a player of this node off the list. Doesn't wait.</summary>
    /// <param name="userId">The player.</param>
    /// <param name="username">Their name, to take off the name list too.</param>
    public void Remove(int userId, string? username = null)
    {
        if (!Enabled)
            return;
        Fire(db =>
        {
            db.HashDelete(NodeKey(Self), userId, CommandFlags.FireAndForget);
            // Only if they're still listed here: they may have logged in on another node meanwhile.
            db.ScriptEvaluate(RemoveWhereIfMine, [WhereKey], [userId, Self], CommandFlags.FireAndForget);
            if (!string.IsNullOrEmpty(username))
                db.ScriptEvaluate(RemoveNameIfTheirs, [NamesKey, WhereKey], [NameKey(username), userId], CommandFlags.FireAndForget);
        });
    }

    // The name goes only if it's still theirs and they're no longer listed anywhere.
    private const string RemoveNameIfTheirs =
        "if redis.call('HGET', KEYS[1], ARGV[1]) == ARGV[2] and redis.call('HEXISTS', KEYS[2], ARGV[2]) == 0 then " +
        "return redis.call('HDEL', KEYS[1], ARGV[1]) end return 0";

    private static string NameKey(string username) => username.Replace('_', ' ').ToLowerInvariant();

    /// <summary>The user id of a player listed under <paramref name="username"/> (any node), if any.</summary>
    /// <param name="username">As typed: case and <c>_</c>/space don't matter.</param>
    /// <param name="cancellationToken">Unused by Redis; for symmetry.</param>
    public async Task<int?> UserIdOfAsync(string username, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(username);
        if (!Enabled)
            return null;
        cancellationToken.ThrowIfCancellationRequested();
        var id = await _redis!.GetDatabase().HashGetAsync(NamesKey, NameKey(username)).ConfigureAwait(false);
        return id.TryParse(out int userId) ? userId : null;
    }

    private const string RemoveWhereIfMine =
        "if redis.call('HGET', KEYS[1], ARGV[1]) == ARGV[2] then return redis.call('HDEL', KEYS[1], ARGV[1]) end return 0";

    /// <summary>Keeps this node's list from expiring (with each node report).</summary>
    public void Refresh()
    {
        if (Enabled)
            Fire(db => db.KeyExpire(NodeKey(Self), ClusterNodes.ExpireAfter, CommandFlags.FireAndForget));
    }

    /// <summary>Clears what this node listed before it (re)started: those sessions are gone.</summary>
    /// <param name="cancellationToken">Unused by Redis; for symmetry.</param>
    public async Task ClearOwnAsync(CancellationToken cancellationToken = default)
    {
        if (!Enabled)
            return;
        cancellationToken.ThrowIfCancellationRequested();
        var db = _redis!.GetDatabase();
        var mine = await db.HashKeysAsync(NodeKey(Self)).ConfigureAwait(false);
        foreach (var userId in mine)
            await db.ScriptEvaluateAsync(RemoveWhereIfMine, [WhereKey], [userId, Self]).ConfigureAwait(false);
        await db.KeyDeleteAsync(NodeKey(Self)).ConfigureAwait(false);
    }

    /// <summary>The node <paramref name="userId"/> is online on, if a live one (this node included).</summary>
    /// <param name="userId">The player.</param>
    /// <param name="cancellationToken">Unused by Redis; for symmetry.</param>
    public async Task<string?> WhereAsync(int userId, CancellationToken cancellationToken = default)
    {
        if (!Enabled)
            return null;
        cancellationToken.ThrowIfCancellationRequested();
        var db = _redis!.GetDatabase();
        var node = await db.HashGetAsync(WhereKey, userId).ConfigureAwait(false);
        if (node.IsNullOrEmpty)
            return null;
        // Listed where the node still keeps them (a dead node's list has expired).
        return await db.HashExistsAsync(NodeKey(node.ToString()), userId).ConfigureAwait(false) ? node.ToString() : null;
    }

    /// <summary>A player online on another node, if any.</summary>
    /// <param name="userId">The player.</param>
    /// <param name="cancellationToken">Unused by Redis; for symmetry.</param>
    public async Task<OnlineEntry?> GetRemoteAsync(int userId, CancellationToken cancellationToken = default)
    {
        var node = await WhereAsync(userId, cancellationToken).ConfigureAwait(false);
        if (node is null || node == Self)
            return null;
        var value = await _redis!.GetDatabase().HashGetAsync(NodeKey(node), userId).ConfigureAwait(false);
        return Parse(value);
    }

    /// <summary>The players among <paramref name="userIds"/> who are online on other (live) nodes, by user id.</summary>
    /// <param name="userIds">The players asked about.</param>
    /// <param name="cancellationToken">Unused by Redis; for symmetry.</param>
    public async Task<IReadOnlyDictionary<int, OnlineEntry>> GetManyRemoteAsync(IReadOnlyCollection<int> userIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        var found = new Dictionary<int, OnlineEntry>();
        if (!Enabled || userIds.Count == 0)
            return found;
        cancellationToken.ThrowIfCancellationRequested();
        var db = _redis!.GetDatabase();
        var ids = userIds.ToArray();
        var nodes = await db.HashGetAsync(WhereKey, ids.Select(id => (RedisValue)id).ToArray()).ConfigureAwait(false);
        foreach (var group in ids.Select((id, i) => (id, node: nodes[i])).Where(x => !x.node.IsNullOrEmpty && x.node != Self).GroupBy(x => x.node.ToString()))
        {
            var members = group.Select(x => x.id).ToArray();
            var values = await db.HashGetAsync(NodeKey(group.Key), members.Select(id => (RedisValue)id).ToArray()).ConfigureAwait(false);
            for (var i = 0; i < members.Length; i++)
                if (Parse(values[i]) is { } entry)
                    found[members[i]] = entry;
        }
        return found;
    }

    /// <summary>Everyone online on the other nodes (<paramref name="nodes"/>: the live ones, from <see cref="ClusterNodes"/>).</summary>
    /// <param name="nodes">The live nodes' ids.</param>
    /// <param name="cancellationToken">Unused by Redis; for symmetry.</param>
    public async Task<IReadOnlyList<OnlineEntry>> RemoteAsync(IEnumerable<string> nodes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        if (!Enabled)
            return [];
        cancellationToken.ThrowIfCancellationRequested();
        var db = _redis!.GetDatabase();
        var list = new List<OnlineEntry>();
        foreach (var node in nodes.Where(n => n != Self).Distinct(StringComparer.Ordinal))
            foreach (var field in await db.HashValuesAsync(NodeKey(node)).ConfigureAwait(false))
                if (Parse(field) is { } entry)
                    list.Add(entry);
        return list;
    }

    private static OnlineEntry? Parse(RedisValue value)
    {
        if (value.IsNullOrEmpty)
            return null;
        try
        {
            return JsonSerializer.Deserialize<OnlineEntry>(value.ToString(), Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Fire(Action<IDatabase> write)
    {
        try
        {
            write(_redis!.GetDatabase());
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            _logger.LogWarning(ex, "Cluster: couldn't update the online directory.");
        }
    }
}

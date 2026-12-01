using System.Text.Json;
using StackExchange.Redis;
using TomYum.Server.Bancho;

namespace TomYum.Server.Cluster;

/// <summary>
/// Who's in each of the server's channels on the other nodes (docs/scaling.md), for the channel list's counts and IRC's
/// NAMES: every <see cref="Every"/> each node writes its own members (<c>tomyum:channels:&lt;node&gt;</c>, a hash of channel
/// to names, expiring like its node report, so a dead node's members drop off on their own) and reads the other live
/// nodes'. A few seconds stale; messages themselves never wait for it (<see cref="ChannelRegistry.Broadcast"/>).
/// </summary>
public sealed class ChannelRoster : BackgroundService
{
    /// <summary>How often each node publishes and reads.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(10);

    /// <summary>A node's members.</summary>
    public static string Key(string nodeId) => "tomyum:channels:" + nodeId;

    private readonly ClusterLeadership _leadership;
    private readonly ClusterNodes _nodes;
    private readonly ChannelRegistry _channels;
    private readonly IConnectionMultiplexer? _redis;
    private readonly TimeProvider _time;
    private readonly ILogger<ChannelRoster> _logger;

    /// <summary>The roster for this node.</summary>
    public ChannelRoster(ClusterLeadership leadership, ClusterNodes nodes, ChannelRegistry channels, TimeProvider time,
        ILogger<ChannelRoster> logger, IConnectionMultiplexer? redis = null)
    {
        _leadership = leadership;
        _nodes = nodes;
        _channels = channels;
        _time = time;
        _logger = logger;
        _redis = redis;
    }

    /// <summary>This node's members of each channel: the players it has (not stand-ins for other nodes' players, not BanchoBot).</summary>
    public static Dictionary<string, string[]> Local(ChannelRegistry channels)
    {
        ArgumentNullException.ThrowIfNull(channels);
        return channels.All.ToDictionary(c => c.Name, c => c.Members
            .Where(m => !m.IsRestricted && m.Relay is null && m.UserId != BanchoBot.UserId)
            .Select(m => m.Presence.Username).ToArray(), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Writes this node's members and reads the others' once.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (!_leadership.Clustered || _redis is null)
            return;
        var db = _redis.GetDatabase();
        var key = Key(_leadership.NodeId);
        var mine = Local(_channels).Select(kv => new HashEntry(kv.Key, JsonSerializer.Serialize(kv.Value))).ToArray();
        await db.KeyDeleteAsync(key).ConfigureAwait(false);
        if (mine.Length > 0)
        {
            await db.HashSetAsync(key, mine).ConfigureAwait(false);
            await db.KeyExpireAsync(key, ClusterNodes.ExpireAfter).ConfigureAwait(false);
        }

        var others = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in await _nodes.AllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (node.Id == _leadership.NodeId)
                continue;
            foreach (var entry in await db.HashGetAllAsync(Key(node.Id)).ConfigureAwait(false))
            {
                if (JsonSerializer.Deserialize<string[]>(entry.Value.ToString()) is not { } names)
                    continue;
                if (!others.TryGetValue(entry.Name.ToString(), out var list))
                    others[entry.Name.ToString()] = list = [];
                list.AddRange(names);
            }
        }
        _channels.SetRemoteMembers(others.ToDictionary(kv => kv.Key, kv => kv.Value.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            StringComparer.OrdinalIgnoreCase));
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_leadership.Clustered)
            return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RefreshAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Cluster: couldn't share the channel members.");
            }
            try
            {
                await Task.Delay(Every, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}

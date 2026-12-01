using System.Collections.Concurrent;
using System.Text.Json;
using StackExchange.Redis;

namespace TomYum.Server.Cluster;

/// <summary>A node as it last reported itself.</summary>
/// <param name="Id">Its node id.</param>
/// <param name="InternalUrl">Where other nodes reach it, if set.</param>
/// <param name="Version">TomYum's version on it.</param>
/// <param name="StartedAt">When it started.</param>
/// <param name="SeenAt">When it last reported.</param>
/// <param name="Leader">Whether it led then.</param>
/// <param name="Counters">Its own numbers (players online on it, and so on).</param>
/// <param name="Details">What it runs on and what it's doing (the admin panel's node list); null from older nodes.</param>
public sealed record ClusterNode(
    string Id, string InternalUrl, string Version, DateTimeOffset StartedAt, DateTimeOffset SeenAt, bool Leader,
    IReadOnlyDictionary<string, long> Counters, NodeDetails? Details = null);

/// <summary>A node's machine, process and load, for staff.</summary>
/// <param name="Machine">The machine's (container's) name.</param>
/// <param name="Os">The operating system.</param>
/// <param name="Architecture">x64, Arm64...</param>
/// <param name="Cores">Logical processors it may use.</param>
/// <param name="MemoryBytes">Memory it may use (the machine's, or its container limit).</param>
/// <param name="ProcessMemoryBytes">The server process's working set.</param>
/// <param name="GcHeapBytes">The managed heap.</param>
/// <param name="CpuPercent">The server process's CPU over the last report interval, of all its cores.</param>
/// <param name="Threads">The process's threads.</param>
/// <param name="Runtime">.NET's version.</param>
/// <param name="Commit">TomYum's commit, when the build knows it.</param>
/// <param name="Players">Game sessions on it.</param>
/// <param name="Irc">IRC sessions on it.</param>
/// <param name="Rooms">Multiplayer rooms on it.</param>
/// <param name="RedisMs">Its last round trip to Redis, in milliseconds.</param>
/// <param name="Plugins">Its loaded plugins: id and version.</param>
public sealed record NodeDetails(
    string Machine, string Os, string Architecture, int Cores, long MemoryBytes, long ProcessMemoryBytes, long GcHeapBytes,
    double CpuPercent, int Threads, string Runtime, string Commit, int Players, int Irc, int Rooms, double? RedisMs,
    IReadOnlyList<KeyValuePair<string, string>> Plugins);

/// <summary>
/// The nodes in the cluster: each writes <c>tomyum:cluster:node:&lt;id&gt;</c> every <see cref="ReportEvery"/>, which
/// expires after <see cref="ExpireAfter"/>, so a dead node drops off on its own. Each also reports its own
/// counters (<see cref="SetCounter"/>), which the leader adds up for the website (<see cref="SumAsync"/>).
/// With the cluster off, the list is just this node.
/// </summary>
public sealed class ClusterNodes : BackgroundService
{
    /// <summary>The set of node ids that have reported (dead ones are dropped when read).</summary>
    public const string SetKey = "tomyum:cluster:nodes";

    /// <summary>A node's own key.</summary>
    public static string NodeKey(string id) => "tomyum:cluster:node:" + id;

    /// <summary>How often each node reports.</summary>
    public static readonly TimeSpan ReportEvery = TimeSpan.FromSeconds(10);

    /// <summary>How long a report counts.</summary>
    public static readonly TimeSpan ExpireAfter = TimeSpan.FromSeconds(35);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ClusterOptions _options;
    private readonly ClusterLeadership _leadership;
    private readonly TimeProvider _time;
    private readonly ILogger<ClusterNodes> _logger;
    private readonly IConnectionMultiplexer? _redis;
    private readonly ConcurrentDictionary<string, long> _counters = new(StringComparer.Ordinal);
    private readonly DateTimeOffset _startedAt;
    private readonly string _version;
    private readonly IServiceProvider? _services;
    private readonly Lock _cpuGate = new();
    private TimeSpan _cpuBefore;
    private DateTimeOffset _cpuAt;
    private double _cpuPercent;
    private double? _redisMs;

    /// <summary>The node list for this node.</summary>
    public ClusterNodes(ClusterOptions options, ClusterLeadership leadership, TimeProvider time, ILogger<ClusterNodes> logger,
        IConnectionMultiplexer? redis = null, IServiceProvider? services = null)
    {
        _services = services;
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _leadership = leadership;
        _time = time;
        _logger = logger;
        _redis = redis;
        _startedAt = time.GetUtcNow();
        _version = typeof(ClusterNodes).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        _cpuBefore = process.TotalProcessorTime;
        _cpuAt = time.GetUtcNow();
    }

    /// <summary>This node's machine, process and load now.</summary>
    public NodeDetails Details()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var now = _time.GetUtcNow();
        lock (_cpuGate)
        {
            var elapsed = (now - _cpuAt).TotalMilliseconds;
            if (elapsed >= 1000)
            {
                var used = (process.TotalProcessorTime - _cpuBefore).TotalMilliseconds;
                _cpuPercent = Math.Round(100 * used / elapsed / Environment.ProcessorCount, 1);
                _cpuBefore = process.TotalProcessorTime;
                _cpuAt = now;
            }
        }

        // Resolved when asked: the registries depend on this list, so they can't be handed in.
        var players = _services?.GetService<TomYum.Server.Bancho.PlayerRegistry>();
        var plugins = _services?.GetService<TomYum.Server.Plugins.LoadedPluginRegistry>()?.Loaded
            .Select(p => new KeyValuePair<string, string>(p.Id, p.Version)).ToArray() ?? [];
        var sessions = players?.AllSessions ?? [];
        return new NodeDetails(
            Environment.MachineName,
            System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString(),
            Environment.ProcessorCount,
            GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            process.WorkingSet64,
            GC.GetTotalMemory(false),
            _cpuPercent,
            process.Threads.Count,
            System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            _services?.GetService<TomYum.Server.Bancho.TomYumVersion>()?.Commit ?? "unknown",
            sessions.Count(p => !p.IsIrc && !p.IsTournamentClient && p.UserId != TomYum.Server.Bancho.BanchoBot.UserId),
            sessions.Count(p => p.IsIrc),
            _services?.GetService<TomYum.Server.Bancho.MatchRegistry>()?.Count ?? 0,
            _redisMs,
            plugins);
    }

    /// <summary>Sets one of this node's own counters (reported with its next report).</summary>
    /// <param name="name">The counter, e.g. <c>online.stable</c>.</param>
    /// <param name="value">Its value on this node.</param>
    public void SetCounter(string name, long value) => _counters[name] = value;

    /// <summary>This node as it reports itself now.</summary>
    public ClusterNode Self() => new(_leadership.NodeId, _options.InternalUrl, _version, _startedAt, _time.GetUtcNow(),
        _leadership.IsLeader, new Dictionary<string, long>(_counters, StringComparer.Ordinal), Details());

    /// <summary>Every live node (this one included), by id.</summary>
    /// <param name="cancellationToken">Unused by Redis; for symmetry.</param>
    public async Task<IReadOnlyList<ClusterNode>> AllAsync(CancellationToken cancellationToken = default)
    {
        if (!_leadership.Clustered)
            return [Self()];
        cancellationToken.ThrowIfCancellationRequested();
        var db = _redis!.GetDatabase();
        var ids = (await db.SetMembersAsync(SetKey).ConfigureAwait(false)).Select(v => v.ToString()).Order(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0)
            return [Self()];
        var values = await db.StringGetAsync(ids.Select(id => (RedisKey)NodeKey(id)).ToArray()).ConfigureAwait(false);
        var nodes = new List<ClusterNode>(ids.Length);
        for (var i = 0; i < ids.Length; i++)
        {
            if (values[i].IsNullOrEmpty)
            {
                await db.SetRemoveAsync(SetKey, ids[i]).ConfigureAwait(false); // gone quiet: dropped
                continue;
            }
            try
            {
                if (JsonSerializer.Deserialize<ClusterNode>(values[i].ToString(), Json) is { } node)
                    nodes.Add(node);
            }
            catch (JsonException)
            {
                // Another version's report: skip it.
            }
        }
        if (!nodes.Any(n => n.Id == _leadership.NodeId))
            nodes.Add(Self());
        return nodes;
    }

    /// <summary>A counter added up over every live node.</summary>
    /// <param name="name">The counter.</param>
    /// <param name="cancellationToken">Unused by Redis; for symmetry.</param>
    public async Task<long> SumAsync(string name, CancellationToken cancellationToken = default)
    {
        var self = _leadership.NodeId;
        long total = 0;
        foreach (var node in await AllAsync(cancellationToken).ConfigureAwait(false))
        {
            // This node's own value is always current; the others' are their last reports.
            if (node.Id == self)
                total += _counters.TryGetValue(name, out var own) ? own : 0;
            else if (node.Counters.TryGetValue(name, out var value))
                total += value;
        }
        return total;
    }

    /// <summary>Writes this node's report now.</summary>
    /// <param name="cancellationToken">Unused by Redis; for symmetry.</param>
    public async Task ReportAsync(CancellationToken cancellationToken = default)
    {
        if (!_leadership.Clustered)
            return;
        cancellationToken.ThrowIfCancellationRequested();
        var db = _redis!.GetDatabase();
        _redisMs = Math.Round((await db.PingAsync().ConfigureAwait(false)).TotalMilliseconds, 2);
        var self = Self();
        await db.StringSetAsync(NodeKey(self.Id), JsonSerializer.Serialize(self, Json), ExpireAfter).ConfigureAwait(false);
        await db.SetAddAsync(SetKey, self.Id).ConfigureAwait(false);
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
                await ReportAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Cluster: couldn't report this node to Redis.");
            }
            try
            {
                await Task.Delay(ReportEvery, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (!_leadership.Clustered)
            return;
        try
        {
            var db = _redis!.GetDatabase();
            await db.KeyDeleteAsync(NodeKey(_leadership.NodeId)).ConfigureAwait(false);
            await db.SetRemoveAsync(SetKey, _leadership.NodeId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            _logger.LogWarning(ex, "Cluster: couldn't take this node off the list; it drops off on its own.");
        }
    }
}

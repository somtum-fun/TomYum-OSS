using System.Diagnostics;
using StackExchange.Redis;
using TomYum.Server.Bancho;

namespace TomYum.Server.Cluster;

/// <summary>
/// The admin panel's view of the server's nodes (<c>GET /_admin/cluster</c>): every live node's machine, process,
/// load, plugins and version as it last reported (<see cref="ClusterNodes"/>), how old that report is, and its HTTP
/// latency measured now from the node answering (its <c>/health</c>, a few seconds at most). With the cluster off,
/// the one node.
/// </summary>
public static class ClusterStatus
{
    private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(3);

    /// <summary>The nodes, as JSON for the admin panel.</summary>
    public static async Task<IResult> GetAsync(ClusterNodes nodes, ClusterLeadership leadership, TomYumVersion version,
        IHttpClientFactory http, TimeProvider time, IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(leadership);
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(services);

        var all = await nodes.AllAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var client = http.CreateClient("cluster-status");
        client.Timeout = HealthTimeout;
        var latencies = await Task.WhenAll(all.Select(n => PingAsync(client, n, cancellationToken))).ConfigureAwait(false);

        double? redisMs = null;
        if (services.GetService<IConnectionMultiplexer>() is { } redis)
        {
            try
            {
                redisMs = Math.Round((await redis.GetDatabase().PingAsync().ConfigureAwait(false)).TotalMilliseconds, 2);
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                // Shown as unknown.
            }
        }

        return Results.Ok(new
        {
            clustered = leadership.Clustered,
            answeredBy = leadership.NodeId,
            product = TomYumVersion.Product,
            serverName = version.ServerName,
            version = version.Display,
            commit = version.Commit,
            redisMs,
            nodes = all.OrderBy(n => n.Id, StringComparer.Ordinal).Zip(latencies.OrderBy(l => l.Id, StringComparer.Ordinal), (n, l) => new
            {
                id = n.Id,
                internalUrl = n.InternalUrl,
                version = n.Version,
                leader = n.Leader,
                startedAt = n.StartedAt,
                uptimeSeconds = (long)(now - n.StartedAt).TotalSeconds,
                reportAgeSeconds = Math.Round((now - n.SeenAt).TotalSeconds, 1),
                httpMs = l.Ms,
                reachable = l.Reachable,
                counters = n.Counters,
                details = n.Details,
            }),
        });
    }

    private static async Task<(string Id, double? Ms, bool? Reachable)> PingAsync(HttpClient client, ClusterNode node, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(node.InternalUrl))
            return (node.Id, null, null);
        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await client.GetAsync(node.InternalUrl.TrimEnd('/') + "/health", cancellationToken).ConfigureAwait(false);
            return (node.Id, Math.Round(watch.Elapsed.TotalMilliseconds, 1), response.IsSuccessStatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (node.Id, null, false);
        }
    }
}

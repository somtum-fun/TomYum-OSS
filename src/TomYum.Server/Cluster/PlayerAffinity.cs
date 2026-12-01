using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace TomYum.Server.Cluster;

/// <summary>
/// Each player's home node (docs/scaling.md, slice 6): the node their session is on, or, while they're offline,
/// the one a stable hash of their name picks among the live nodes (rendezvous hashing: a node joining or leaving
/// moves only its share). Their login goes there, so what the server and its plugins keep about a player in memory is
/// all on one node.
/// </summary>
public sealed class PlayerAffinity
{
    private static readonly TimeSpan NodesFor = TimeSpan.FromSeconds(5);

    private readonly ClusterLeadership _leadership;
    private readonly ClusterNodes _nodes;
    private readonly OnlineDirectory _directory;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private string[] _live = [];
    private DateTimeOffset _liveAt = DateTimeOffset.MinValue;

    /// <summary>Home nodes for this node.</summary>
    public PlayerAffinity(ClusterLeadership leadership, ClusterNodes nodes, OnlineDirectory directory, TimeProvider time)
    {
        _leadership = leadership;
        _nodes = nodes;
        _directory = directory;
        _time = time;
    }

    /// <summary>Whether there are other nodes to send players to.</summary>
    public bool Enabled => _leadership.Clustered;

    /// <summary>The home node of <paramref name="username"/>: where their session is, else the rendezvous pick. Null with the cluster off.</summary>
    public async Task<string?> HomeOfAsync(string username, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(username);
        if (!Enabled || username.Length == 0)
            return null;
        if (await _directory.UserIdOfAsync(username, cancellationToken).ConfigureAwait(false) is { } userId
            && await _directory.WhereAsync(userId, cancellationToken).ConfigureAwait(false) is { } node)
            return node;
        return Pick(username, await LiveAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The rendezvous pick for <paramref name="username"/> among <paramref name="nodes"/> (public for tests).</summary>
    public static string? Pick(string username, IReadOnlyCollection<string> nodes)
    {
        ArgumentNullException.ThrowIfNull(username);
        ArgumentNullException.ThrowIfNull(nodes);
        var name = username.Replace('_', ' ').ToLowerInvariant();
        string? best = null;
        ulong bestScore = 0;
        foreach (var node in nodes)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(name + "\n" + node));
            var score = BinaryPrimitives.ReadUInt64BigEndian(hash);
            if (best is null || score > bestScore || (score == bestScore && string.CompareOrdinal(node, best) < 0))
            {
                best = node;
                bestScore = score;
            }
        }
        return best;
    }

    private async Task<string[]> LiveAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
            if (_time.GetUtcNow() - _liveAt < NodesFor && _live.Length > 0)
                return _live;
        var live = (await _nodes.AllAsync(cancellationToken).ConfigureAwait(false)).Select(n => n.Id).Order(StringComparer.Ordinal).ToArray();
        lock (_gate)
        {
            _live = live;
            _liveAt = _time.GetUtcNow();
        }
        return live;
    }
}

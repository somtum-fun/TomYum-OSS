namespace TomYum.Server.Cluster;

/// <summary>
/// Running TomYum as several nodes behind one load balancer (docs/scaling.md). Off by default: one node,
/// which is always the leader and keeps everything in its own memory, as before.
/// </summary>
public sealed class ClusterOptions
{
    /// <summary>The configuration section (<c>TOMYUM_CLUSTER__…</c>).</summary>
    public const string SectionName = "Cluster";

    /// <summary>Whether this node is one of several: leadership and the node list go through Redis.</summary>
    public bool Enabled { get; set; }

    /// <summary>This node's name, unique in the cluster. Empty: the machine (container) name.</summary>
    public string NodeId { get; set; } = string.Empty;

    /// <summary>Where the other nodes reach this one (its own HTTP address inside the cluster's network), if anywhere.</summary>
    public string InternalUrl { get; set; } = string.Empty;

    /// <summary>The node id in use: <see cref="NodeId"/>, else the machine name.</summary>
    public string ResolvedNodeId => string.IsNullOrWhiteSpace(NodeId) ? Environment.MachineName : NodeId.Trim();
}

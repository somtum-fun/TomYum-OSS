using System.Globalization;
using TomYum.Bancho;
using TomYum.Server.Cluster;

namespace TomYum.Server.Bancho.Packets.Spectate;

/// <summary>
/// Spectating a player whose session is on another of the cluster's nodes (docs/scaling.md, slice 4). The host's node
/// keeps the spectating (who watches, the #spectator chat), as with a spectator on the same node: a spectator elsewhere
/// asks it to start, stop or say it can't watch, and the host's node sends everything for its spectators to them
/// wherever they are (<see cref="SpectatorManager.SendToSpectators"/>). The spectator's node keeps only whom it watches
/// and its #spectator tab.
/// </summary>
internal static class SpectatorCluster
{
    /// <summary>Start watching (a question): UserId the spectator, ExceptUserId the host, Text the spectator's privileges, Flag a re-announce.</summary>
    public const string StartKind = "bancho.spectate-start";

    /// <summary>Stop watching: UserId the spectator, ExceptUserId the host.</summary>
    public const string StopKind = "bancho.spectate-stop";

    /// <summary>Can't watch (no map): UserId the spectator, ExceptUserId the host.</summary>
    public const string CantKind = "bancho.spectate-cant";

    /// <summary>The host left: UserId the spectator, ExceptUserId the host.</summary>
    public const string EndedKind = "bancho.spectate-ended";

    /// <summary>A #spectator chat line: UserId the host, ExceptUserId the sender, Packets the framed message.</summary>
    public const string ChatKind = "bancho.spectate-chat";

    private const BanchoPrivileges Staff = BanchoPrivileges.Moderator | BanchoPrivileges.Developer | BanchoPrivileges.Owner;

    /// <summary>
    /// <paramref name="spectator"/> starts watching <paramref name="hostId"/>, who is on another node. False when the host
    /// isn't online anywhere (or may not be watched); the cluster being off counts as not online.
    /// </summary>
    public static async Task<bool> StartWatchingElsewhereAsync(OnlinePlayer spectator, int hostId, PlayerRegistry registry, CancellationToken cancellationToken)
    {
        if (registry.Bus is not { Enabled: true } bus || registry.Directory is not { } directory
            || await directory.WhereAsync(hostId, cancellationToken).ConfigureAwait(false) is not { } node || node == bus.NodeId)
            return false;

        var reannounce = spectator.SpectatingUserId == hostId;
        var answer = await bus.AskAsync(new ClusterMessage(StartKind, UserId: spectator.UserId, ExceptUserId: hostId,
                Text: ((int)spectator.Presence.Privileges).ToString(CultureInfo.InvariantCulture), Flag: reannounce),
            node, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        if (answer is not { Flag: true } || reannounce)
            return answer is { Flag: true };

        // Leave whoever they watched before (here, or on another node).
        if (spectator.SpectatingUserId is int previousHostId)
        {
            if (registry.GetByUserId(previousHostId) is { } previousHost)
                SpectatorManager.Detach(previousHost, spectator, registry);
            else
                StopWatchingElsewhere(spectator, previousHostId, registry);
        }

        spectator.SpectatingUserId = hostId;
        foreach (var existing in Ids(answer.Text))
            spectator.Enqueue(SpectatorManager.FellowSpectatorJoined(existing));
        spectator.JoinChannel(SpectatorManager.SpectatorChannelName);
        spectator.Enqueue(SpectatorManager.SpectatorChannelJoin);
        return true;
    }

    /// <summary><paramref name="spectator"/> stops watching <paramref name="hostId"/>, who isn't on this node (or is gone).</summary>
    public static void StopWatchingElsewhere(OnlinePlayer spectator, int hostId, PlayerRegistry registry)
    {
        registry.Bus?.Send(new ClusterMessage(StopKind, UserId: spectator.UserId, ExceptUserId: hostId));
        spectator.SpectatingUserId = null;
        if (spectator.IsInChannel(SpectatorManager.SpectatorChannelName))
        {
            spectator.LeaveChannel(SpectatorManager.SpectatorChannelName);
            spectator.Enqueue(SpectatorManager.SpectatorChannelKick);
        }
    }

    /// <summary><paramref name="spectator"/> can't watch <paramref name="hostId"/>, who is on another node.</summary>
    public static void CantWatchElsewhere(OnlinePlayer spectator, int hostId, PlayerRegistry registry) =>
        registry.Bus?.Send(new ClusterMessage(CantKind, UserId: spectator.UserId, ExceptUserId: hostId));

    /// <summary>A #spectator line from a spectator of a host on another node (<paramref name="mayPostLocked"/>: staff or
    /// BanchoBot, who get through a <c>!lock</c>; Flag on the message).</summary>
    public static void ChatElsewhere(int hostId, int senderId, byte[] framed, PlayerRegistry registry, bool mayPostLocked = false) =>
        registry.Bus?.Send(new ClusterMessage(ChatKind, UserId: hostId, ExceptUserId: senderId, Packets: framed, Flag: mayPostLocked));

    /// <summary>Tells a spectator on another node that <paramref name="hostId"/> left.</summary>
    public static void TellHostLeft(PlayerRegistry registry, int spectatorId, int hostId) =>
        registry.Bus?.Send(new ClusterMessage(EndedKind, UserId: spectatorId, ExceptUserId: hostId));

    /// <summary>A #spectator line for everyone in <paramref name="host"/>'s spectating, here or elsewhere, except its sender.</summary>
    public static void Chat(OnlinePlayer host, byte[] framed, int senderId, PlayerRegistry registry)
    {
        if (host.UserId != senderId && host.SpectatorChannel.Contains(host.UserId))
            host.Enqueue(framed);
        SpectatorManager.SendToSpectators(host, framed, registry, exceptUserId: senderId);
    }

    /// <summary>The host's node's side (once, at startup).</summary>
    public static void Listen(PlayerRegistry registry)
    {
        if (registry.Bus is not { Enabled: true } bus)
            return;

        bus.Answer(StartKind, question =>
        {
            var spectatorId = question.UserId;
            if (registry.GetByUserId(question.ExceptUserId) is not { } host || host.UserId == spectatorId)
                return Task.FromResult(question with { Flag = false });
            var privileges = (BanchoPrivileges)int.Parse(question.Text ?? "0", CultureInfo.InvariantCulture);
            if (!PlayerRegistry.IsVisibleTo(host, spectatorId) && (privileges & Staff) == 0)
                return Task.FromResult(question with { Flag = false });

            if (question.Flag && host.Spectators.Contains(spectatorId))
            {
                host.Enqueue(SpectatorManager.SpectatorJoined(spectatorId));
                SpectatorManager.SendToSpectators(host, SpectatorManager.FellowSpectatorJoined(spectatorId), registry, exceptUserId: spectatorId);
                return Task.FromResult(question with { Flag = true, Text = string.Empty });
            }

            var existing = host.Spectators.Where(id => id != spectatorId).ToArray();
            SpectatorManager.SendToSpectators(host, SpectatorManager.FellowSpectatorJoined(spectatorId), registry, exceptUserId: spectatorId);
            host.Enqueue(SpectatorManager.SpectatorJoined(spectatorId));
            var first = host.SpectatorCount == 0;
            host.AddSpectator(spectatorId);
            if (first)
                SpectatorManager.JoinSpectatorChannel(host, host);
            return Task.FromResult(question with
            {
                Flag = true,
                Text = string.Join(',', existing.Select(id => id.ToString(CultureInfo.InvariantCulture))),
            });
        });

        bus.Handle(StopKind, m =>
        {
            if (registry.GetByUserId(m.ExceptUserId) is not { } host || !host.RemoveSpectator(m.UserId))
                return;
            SpectatorManager.SendToSpectators(host, SpectatorManager.FellowSpectatorLeft(m.UserId), registry);
            host.Enqueue(SpectatorManager.SpectatorLeft(m.UserId));
            if (host.SpectatorCount == 0)
                SpectatorManager.LeaveSpectatorChannel(host, host);
        });

        bus.Handle(CantKind, m =>
        {
            if (registry.GetByUserId(m.ExceptUserId) is not { } host || !host.Spectators.Contains(m.UserId))
                return;
            var packet = SpectatorManager.SpectatorCantSpectate(m.UserId);
            host.Enqueue(packet);
            SpectatorManager.SendToSpectators(host, packet, registry); // the sender too, as on one node
        });

        bus.Handle(EndedKind, m =>
        {
            if (registry.GetByUserId(m.UserId) is { } spectator && spectator.SpectatingUserId == m.ExceptUserId)
            {
                spectator.SpectatingUserId = null;
                spectator.LeaveChannel(SpectatorManager.SpectatorChannelName);
                spectator.Enqueue(SpectatorManager.SpectatorChannelKick);
            }
        });

        bus.Handle(ChatKind, m =>
        {
            // BanchoBot's replies (ExceptUserId 0) and spectators' lines; anyone else isn't in this spectating.
            if (registry.GetByUserId(m.UserId) is { } host && (m.ExceptUserId == 0 || host.Spectators.Contains(m.ExceptUserId))
                && (!host.SpectatorChannel.Locked || m.Flag))
                Chat(host, m.Packets ?? [], m.ExceptUserId, registry);
        });
    }

    private static IEnumerable<int> Ids(string? csv) =>
        (csv ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(id => int.Parse(id, CultureInfo.InvariantCulture));
}

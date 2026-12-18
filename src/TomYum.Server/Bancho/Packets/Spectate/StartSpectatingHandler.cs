using TomYum.Bancho;

namespace TomYum.Server.Bancho.Packets.Spectate;

/// <summary>
/// START_SPECTATING (16): payload is an i32 host user id. Attaches the sender as a spectator of that
/// host. Re-sending START for the current host (the "map finished downloading" case) just re-announces.
/// </summary>
public sealed class StartSpectatingHandler : IClientPacketHandler
{
    /// <inheritdoc />
    public ClientPacketId PacketId => ClientPacketId.StartSpectating;

    /// <inheritdoc />
    public async Task HandleAsync(ClientPacketContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Payload.Length < sizeof(int))
            return;

        var targetId = new BanchoPacketReader(context.Payload.Span).ReadInt32();
        var spectator = context.Player;
        var log = context.Services.GetService<ILoggerFactory>()?.CreateLogger<StartSpectatingHandler>();
        void Debug(string result) => log?.LogDebug("Start spectating: {User} (tournament window: {Window}) -> {Target}: {Result}",
            spectator.UserId, spectator.IsTournamentClient, targetId, result);

        var host = context.Registry.GetByUserId(targetId);
        if (targetId == spectator.UserId)
        {
            Debug("self");
            return; // trying to spectate self
        }
        if (host is null)
        {
            Debug("not on this node's stable");
            // On another of the cluster's nodes (docs/scaling.md), or unknown: someone not on osu!stable (a TumThai
            // player that tomyum.stable-spectate showed as watching) can't be spectated from here.
            if (!await SpectatorCluster.StartWatchingElsewhereAsync(spectator, targetId, context.Registry, cancellationToken).ConfigureAwait(false))
                spectator.Enqueue(new BanchoPacketWriter(128).WriteStringPacket(ServerPacketId.Notification,
                    "That player isn't on osu!(stable), so they can't be spectated.").ToArray());
            return;
        }

        // Restricted accounts cannot spectate others; a restricted host is invisible to non-staff.
        const BanchoPrivileges Staff = BanchoPrivileges.Moderator | BanchoPrivileges.Developer | BanchoPrivileges.Owner;
        if (spectator.IsRestricted && (spectator.Presence.Privileges & Staff) == 0)
        {
            Debug("spectator restricted");
            return;
        }
        if (!PlayerRegistry.IsVisibleTo(host, spectator.UserId) && (spectator.Presence.Privileges & Staff) == 0)
        {
            Debug("hidden (restricted)");
            return;
        }

        if (spectator.SpectatingUserId == targetId)
        {
            SpectatorManager.Reannounce(host, spectator, context.Registry);
            Debug("already watching: announced again");
            return;
        }

        if (spectator.SpectatingUserId is int previousHostId)
        {
            var previousHost = context.Registry.GetByUserId(previousHostId);
            if (previousHost is not null)
                SpectatorManager.Detach(previousHost, spectator, context.Registry);
            else
                SpectatorCluster.StopWatchingElsewhere(spectator, previousHostId, context.Registry);
        }

        SpectatorManager.Attach(host, spectator, context.Registry);
        Debug("attached");
    }
}

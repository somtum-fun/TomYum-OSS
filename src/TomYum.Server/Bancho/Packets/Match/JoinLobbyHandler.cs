using TomYum.Bancho;

namespace TomYum.Server.Bancho.Packets.Match;

/// <summary>
/// JOIN_LOBBY (30): the client opened the multiplayer lobby tab. Mark the player as a
/// lobby viewer and send them a NEW_MATCH (27) for every active match so the list appears.
/// </summary>
public sealed class JoinLobbyHandler : IClientPacketHandler
{
    public ClientPacketId PacketId => ClientPacketId.JoinLobby;

    public async Task HandleAsync(ClientPacketContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Restricted players see an empty lobby (and get no lobby updates), with the reason.
        if (context.Player.IsRestricted)
        {
            context.Response.WriteStringPacket(ServerPacketId.Notification, ModerationPackets.NoMultiplayer);
            return;
        }

        context.Player.InLobby = true;

        foreach (var match in context.Matches.All)
        {
            var bytes = MatchBroadcast.EncodeMatch(ServerPacketId.NewMatch, match, sendPassword: false);
            context.Response.WriteRaw(bytes);
        }

        // Rooms on the cluster's other nodes (docs/scaling.md).
        if (context.Services.GetService<MatchCluster>() is { Enabled: true } rooms)
            foreach (var bytes in await rooms.RemoteLobbyAsync(cancellationToken).ConfigureAwait(false))
                context.Response.WriteRaw(bytes);
    }
}

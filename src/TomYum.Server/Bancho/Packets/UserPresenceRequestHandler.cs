using TomYum.Bancho;

namespace TomYum.Server.Bancho.Packets;

/// <summary>
/// USER_PRESENCE_REQUEST (id 97): the client sends an i32 list of user ids it wants static
/// USER_PRESENCE (id 83) for. We reply with one USER_PRESENCE per requested id that is online.
/// Unknown/offline ids are skipped.
/// </summary>
public sealed class UserPresenceRequestHandler : IClientPacketHandler
{
    /// <summary>The most players one request is answered for.</summary>
    internal const int MaxIds = 4096;

    /// <inheritdoc />
    public ClientPacketId PacketId => ClientPacketId.UserPresenceRequest;

    /// <inheritdoc />
    public async Task HandleAsync(ClientPacketContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var reader = new BanchoPacketReader(context.Payload.Span);
        // Each player once, and no more than a client's user list could ask for.
        var ids = reader.ReadInt32List().Distinct().Take(MaxIds).ToArray();

        var elsewhere = new List<int>();
        foreach (var id in ids)
        {
            var target = context.Registry.GetByUserId(id);
            if (target is null)
                elsewhere.Add(id);
            else if (PlayerRegistry.IsVisibleTo(target, context.Player.UserId))
                LoginResponseBuilder.WritePresence(context.Response, target.Presence);
        }

        // Players on the cluster's other nodes (docs/scaling.md); none when this node is alone.
        foreach (var (_, entry) in await context.Registry.RemoteAsync(elsewhere, cancellationToken).ConfigureAwait(false))
            if (!entry.Restricted)
                LoginResponseBuilder.WritePresence(context.Response, entry.Presence);
    }
}

using TomYum.Bancho;

namespace TomYum.Server.Bancho.Packets.Match;

/// <summary>
/// MATCH_LOCK (40): host toggles an empty slot between Open and Locked, or kicks the occupant
/// of an occupied slot and locks it. Payload: i32 slot.
/// </summary>
public sealed class MatchLockHandler : IClientPacketHandler
{
    public ClientPacketId PacketId => ClientPacketId.MatchLock;

    public Task HandleAsync(ClientPacketContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var match = context.Matches.GetByUserId(context.Player.UserId);
        if (match is null || match.HostUserId != context.Player.UserId) return Task.CompletedTask;

        var reader = new BanchoPacketReader(context.Payload.Span);
        var slot   = reader.ReadInt32();
        if (slot is < 0 or >= 16) return Task.CompletedTask;

        int occupantId;
        lock (match.SyncRoot)
        {
            occupantId = match.Slots[slot].UserId;
            if (occupantId == context.Player.UserId)
                return Task.CompletedTask; // host cannot kick/lock their own slot

            if (occupantId == 0)
            {
                match.Slots[slot].Status = match.Slots[slot].Status == SlotStatus.Locked
                    ? SlotStatus.Open
                    : SlotStatus.Locked;
            }
        }

        if (occupantId != 0)
        {
            var kicked = context.Registry.GetByUserId(occupantId);
            if (kicked is not null)
            {
                // Remove the kicked occupant cleanly (slot reset, #multiplayer leave + CHANNEL_KICK,
                // match history, and auto-completion if an in-progress match now finishes).
                var disbanded = MatchBroadcast.RemovePlayer(match, kicked, context.Registry, context.Matches);
                if (disbanded)
                    return Task.CompletedTask;
            }

            lock (match.SyncRoot)
            {
                if (match.Slots[slot].UserId == occupantId)
                    match.Slots[slot].Reset();
                if (match.Slots[slot].UserId == 0)
                    match.Slots[slot].Status = SlotStatus.Locked;
            }

            // Send the kicked client an UPDATE_MATCH showing their slot is gone/locked so
            // osu!stable's MatchSetup immediately exits back to the lobby.
            if (kicked is not null)
                kicked.Enqueue(MatchBroadcast.EncodeMatch(ServerPacketId.UpdateMatch, match, sendPassword: false));
        }

        MatchBroadcast.UpdateMatch(match, context.Registry);
        return Task.CompletedTask;
    }
}

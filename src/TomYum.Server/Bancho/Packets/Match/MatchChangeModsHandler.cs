using TomYum.Bancho;

namespace TomYum.Server.Bancho.Packets.Match;

/// <summary>
/// MATCH_CHANGE_MODS (51): change mods. In free-mods mode, the host sets the room's global
/// speed mods (DT/NC/HT) alongside their own personal mods, while non-hosts can only set
/// personal FreeMod-allowed mods on their own slot; otherwise the host sets global match mods.
/// Payload: i32 mods.
/// </summary>
public sealed class MatchChangeModsHandler : IClientPacketHandler
{
    /// <summary>Global speed mods that apply to the whole room even when FreeMod is enabled.</summary>
    internal const uint SpeedMods = (uint)(Mods.DoubleTime | Mods.HalfTime | Mods.Nightcore);

    /// <summary>Personal mods allowed per slot when FreeMod is enabled.</summary>
    internal const uint FreeModAllowed = (uint)(
        Mods.NoFail | Mods.Easy | Mods.Hidden | Mods.HardRock | Mods.SuddenDeath | Mods.Perfect |
        Mods.Flashlight | Mods.FadeIn | Mods.Relax | Mods.Autopilot | Mods.SpunOut |
        Mods.Key1 | Mods.Key2 | Mods.Key3 | Mods.Key4 | Mods.Key5 | Mods.Key6 | Mods.Key7 | Mods.Key8 | Mods.Key9 |
        Mods.KeyCoop | Mods.Random | Mods.Mirror);

    public ClientPacketId PacketId => ClientPacketId.MatchChangeMods;

    public Task HandleAsync(ClientPacketContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var match = context.Matches.GetByUserId(context.Player.UserId);
        if (match is null) return Task.CompletedTask;

        var reader = new BanchoPacketReader(context.Payload.Span);
        var mods   = reader.ReadUInt32();

        lock (match.SyncRoot)
        {
            if (match.InProgress) return Task.CompletedTask;
            if (match.FreeMods)
            {
                var idx = match.IndexOf(context.Player.UserId);
                if (idx < 0) return Task.CompletedTask;
                if (match.HostUserId == context.Player.UserId)
                    match.Mods = mods & SpeedMods;
                match.Slots[idx].Mods = mods & FreeModAllowed;
            }
            else if (match.HostUserId == context.Player.UserId)
            {
                match.Mods = mods;
            }
            else
            {
                return Task.CompletedTask;
            }
        }

        MatchBroadcast.UpdateMatch(match, context.Registry);
        return Task.CompletedTask;
    }
}

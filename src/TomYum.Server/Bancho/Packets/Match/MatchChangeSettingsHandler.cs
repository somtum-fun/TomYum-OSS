using TomYum.Bancho;

namespace TomYum.Server.Bancho.Packets.Match;

/// <summary>
/// MATCH_CHANGE_SETTINGS (41): host sends a full match composite with updated settings
/// (new beatmap, name, mods, team type, etc.). Only room settings are applied; client-supplied
/// slot statuses, teams, and user IDs are ignored so neither a crafted packet nor a concurrent
/// join/leave/ready race can inject ghost slots or overwrite player states.
/// </summary>
public sealed class MatchChangeSettingsHandler : IClientPacketHandler
{
    public ClientPacketId PacketId => ClientPacketId.MatchChangeSettings;

    public Task HandleAsync(ClientPacketContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var match = context.Matches.GetByUserId(context.Player.UserId);
        if (match is null || match.HostUserId != context.Player.UserId) return Task.CompletedTask;

        var args = MatchEncoder.ReadCreateArgs(context.Payload.Span);

        lock (match.SyncRoot)
        {
            if (match.InProgress)
                return Task.CompletedTask;

            var newName    = ChatLimits.Cut(args.Name, 50);
            var newMapName = ChatLimits.Cut(args.MapName, 256);
            var newMapMd5  = ChatLimits.Cut(args.MapMd5, 32);

            var mapChanged      = match.MapId != args.MapId || !string.Equals(match.MapMd5, newMapMd5, StringComparison.Ordinal);
            var freeModsChanged = match.FreeMods != args.FreeMods;
            var teamTypeValid   = Enum.IsDefined(args.TeamType);
            var teamTypeChanged = teamTypeValid && match.TeamType != args.TeamType;

            match.Name     = newName;
            if (!string.IsNullOrEmpty(args.Password))
                match.Password = ChatLimits.Cut(args.Password, 64);
            match.MapName  = newMapName;
            match.MapId    = args.MapId;
            match.MapMd5   = newMapMd5;
            match.Mods     = args.FreeMods ? args.Mods & MatchChangeModsHandler.SpeedMods : args.Mods;
            match.FreeMods = args.FreeMods;
            match.Seed     = args.Seed;

            if (args.Mode <= 3)
                match.Mode = args.Mode;
            if (Enum.IsDefined(args.WinCondition))
                match.WinCondition = args.WinCondition;
            if (teamTypeValid)
                match.TeamType = args.TeamType;

            var isTeamMode = match.TeamType is MatchTeamType.TeamVs or MatchTeamType.TagTeamVs;

            foreach (var slot in match.Slots)
            {
                if (!slot.HasPlayer)
                    continue;

                if (mapChanged && slot.Status is SlotStatus.Ready or SlotStatus.NoMap)
                    slot.Status = SlotStatus.NotReady;

                if (freeModsChanged)
                    slot.Mods = 0;

                if (teamTypeChanged)
                    slot.Team = isTeamMode ? (slot.Team == 0 ? (byte)1 : slot.Team) : (byte)0;
            }
        }

        MatchBroadcast.UpdateMatch(match, context.Registry);
        return Task.CompletedTask;
    }
}

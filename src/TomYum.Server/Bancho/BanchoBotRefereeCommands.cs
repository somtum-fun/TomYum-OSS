using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using TomYum.Bancho;
using TomYum.Server.Bancho.Packets.Match;

namespace TomYum.Server.Bancho;

/// <summary>
/// !mp: a room's commands, for its host, and osu!'s referee commands for tournaments. A referee runs a room made with
/// <c>!mp make</c> (or added with <c>!mp addref</c>) without a slot in it, from IRC or the game's chat, by typing in
/// the room's <c>#mp_&lt;id&gt;</c> channel. Staff (and tournament staff) may referee any room.
/// </summary>
public sealed partial class BanchoBotCommands
{
    /// <summary>The commands only a room's host, referees and staff may use.</summary>
    private static readonly HashSet<string> RefereeSubcommands = new(StringComparer.Ordinal)
    {
        "start", "abort", "countdown", "timer", "aborttimer", "host", "clearhost", "kick", "ban", "unban", "close",
        "addref", "removeref", "set", "size", "map", "mods", "team", "move", "lock", "unlock", "name", "password",
    };

    private async Task<string?> MpAsync(
        OnlinePlayer caller,
        string[] parts,
        BanchoPrivileges privileges,
        string? channel,
        CancellationToken cancellationToken)
    {
        if (parts.Length < 2)
            return "Usage: !mp <make|close|settings|start|abort|timer|map|mods|set|size|team|move|lock|unlock|host|clearhost|kick|ban|invite|name|password|addref|removeref|listrefs>";

        var sub = parts[1].ToLowerInvariant();
        if (sub == "make")
            return MpMake(caller, parts, privileges);

        // The room: the #mp_<id> it was typed in, else the caller's own, else the newest one they referee.
        var match = channel is not null && channel.StartsWith("#mp_", StringComparison.Ordinal)
            ? MatchChat.FromChannelName(_matches, channel)
            : _matches.GetByUserId(caller.UserId) ?? RefereedBy(caller.UserId);
        if (match is null)
        {
            return "You are not in a multiplayer room. Referees: type it in the room's #mp_<id> channel, or make one with !mp make <name>.";
        }

        bool referee = MatchChat.IsReferee(match, caller);
        bool host;
        lock (match.SyncRoot)
            host = match.HostUserId == caller.UserId;
        if (RefereeSubcommands.Contains(sub) && !referee && !host && !IsStaff(privileges))
            return "Only the host or a referee can do that.";

        return sub switch
        {
            "start"      => await MpStartAsync(match, parts).ConfigureAwait(false),
            "abort"      => TomYum.Server.Admin.MatchModeration.Abort(match, _players) ? null : "Nothing to abort.",
            "countdown" or "timer" => await MpTimerAsync(match, parts).ConfigureAwait(false),
            "aborttimer" => MpAbortTimer(match),
            "host"       => MpHost(match, parts, caller, privileges),
            "clearhost"  => MpClearHost(match),
            "kick"       => MpKick(match, parts, caller, privileges),
            "ban"        => await MpBanAsync(match, parts, caller, privileges, cancellationToken).ConfigureAwait(false),
            "unban"      => await MpUnbanAsync(match, parts, cancellationToken).ConfigureAwait(false),
            "invite"     => MpInvite(match, parts, caller),
            "close"      => MpClose(match),
            "addref"     => await MpAddRefAsync(match, parts, cancellationToken).ConfigureAwait(false),
            "removeref"  => await MpRemoveRefAsync(match, parts, cancellationToken).ConfigureAwait(false),
            "listrefs"   => MpListRefs(match),
            "settings"   => MpSettings(match),
            "set"        => MpSet(match, parts),
            "size"       => MpSize(match, parts),
            "map"        => await MpMapAsync(match, parts, cancellationToken).ConfigureAwait(false),
            "mods"       => MpMods(match, parts),
            "team"       => MpTeam(match, parts),
            "move"       => MpMove(match, parts),
            "lock"       => MpLock(match, true),
            "unlock"     => MpLock(match, false),
            "name"       => MpName(match, parts),
            "password"   => MpPassword(match, parts),
            _ => string.Create(CultureInfo.InvariantCulture, $"Unknown !mp subcommand \"{sub}\"."),
        };
    }

    /// <summary>The newest open room <paramref name="userId"/> referees.</summary>
    private Match? RefereedBy(int userId)
    {
        Match? newest = null;
        foreach (var m in _matches.All)
        {
            lock (m.SyncRoot)
            {
                if (m.Referees.Contains(userId) && (newest is null || m.Id > newest.Id))
                    newest = m;
            }
        }
        return newest;
    }

    // ---- making and closing a referee room ----

    /// <summary>Maximum concurrent open !mp make referee rooms a non-staff user may hold.</summary>
    internal const int MaxRefereeRoomsPerUser = 2;

    /// <summary>!mp make &lt;name&gt;: an empty room the caller referees from #mp_&lt;id&gt;, open until !mp close.</summary>
    private string? MpMake(OnlinePlayer caller, string[] parts, BanchoPrivileges privileges)
    {
        if (parts.Length < 3)
            return "Usage: !mp make <name>";
        if (caller.IsRestricted)
            return "Your account is restricted, so you can't make rooms.";
        if (!IsStaff(privileges))
        {
            var openRefRooms = 0;
            foreach (var existing in _matches.All)
            {
                lock (existing.SyncRoot)
                {
                    if (existing.RefereeRoom && existing.Referees.Contains(caller.UserId))
                        openRefRooms++;
                }
            }
            if (openRefRooms >= MaxRefereeRoomsPerUser)
                return string.Create(CultureInfo.InvariantCulture, $"You already have {openRefRooms} open referee rooms. Close one with !mp close first.");
        }
        if (!caller.RoomRate.TryTake(DateTimeOffset.UtcNow))
            return "You're making rooms a little too fast. Wait a minute, then try again.";

        var name = string.Join(' ', parts.Skip(2));
        if (name.Length > 50)
            name = name[..50];
        Match match;
        try
        {
            match = _matches.Create(0, name, string.Empty, string.Empty, 0, string.Empty, 0,
                MatchWinCondition.Score, MatchTeamType.HeadToHead, freeMods: false, mods: 0, seed: Random.Shared.Next());
        }
        catch (InvalidOperationException)
        {
            return "There's no room left to make a match. Try again later.";
        }

        lock (match.SyncRoot)
        {
            match.RefereeRoom = true;
            match.Referees.Add(caller.UserId);
        }

        // The referee follows the room's chat as #mp_<id>.
        match.Channel.Join(caller);
        caller.JoinChannel(match.RefereeChannel);
        caller.Enqueue(new BanchoPacketWriter(32).WriteStringPacket(ServerPacketId.ChannelJoinSuccess, match.RefereeChannel).ToArray());

        match.History?.Created(match, caller.UserId);
        MatchBroadcast.ToLobby(_players, MatchBroadcast.EncodeMatch(ServerPacketId.NewMatch, match, sendPassword: false));
        return string.Create(CultureInfo.InvariantCulture, $"Created the tournament match {match.RefereeChannel} {name}");
    }

    /// <summary>!mp close: everyone leaves and the room is gone.</summary>
    private string? MpClose(Match match)
    {
        PostToMatch(match, "Closed the match.");
        List<int> playerIds;
        List<OnlinePlayer> outside = [];
        lock (match.SyncRoot)
        {
            playerIds = [.. match.PlayerIds()];
            match.RefereeRoom = true; // the last player leaving doesn't disband it before the referees are told
        }
        foreach (var member in match.Channel.Members)
            if (!MatchChat.InRoom(match, member))
                outside.Add(member);
        // Sessions that joined #mp_<id> themselves (another window of the account may hold its place in the chat).
        foreach (var session in _players.AllSessions)
            if (session.IsInChannel(match.RefereeChannel) && !outside.Contains(session))
                outside.Add(session);

        foreach (var userId in playerIds)
        {
            if (_players.GetByUserId(userId) is { } player)
                MatchBroadcast.RemovePlayer(match, player, _players, _matches);
        }

        CancellationTokenSource? countdown;
        lock (match.SyncRoot)
        {
            countdown = match.CountdownCts;
            match.CountdownCts = null;
        }
        countdown?.Cancel();
        foreach (var watcher in match.TournamentWatchers.ToArray())
        {
            watcher.WatchingMatchId = null;
            watcher.LeaveChannel("#multiplayer");
            watcher.Enqueue(new BanchoPacketWriter(32).WriteStringPacket(ServerPacketId.ChannelKick, "#multiplayer").ToArray());
        }
        foreach (var referee in outside)
        {
            match.Channel.Leave(referee.UserId);
            referee.LeaveChannel(match.RefereeChannel);
            referee.Enqueue(new BanchoPacketWriter(32).WriteStringPacket(ServerPacketId.ChannelKick, match.RefereeChannel).ToArray());
        }

        _matches.Remove(match.Id);
        match.History?.Disbanded(match);
        MatchBroadcast.ToLobby(_players, new BanchoPacketWriter(16).WriteInt32Packet(ServerPacketId.DisposeMatch, match.Id).ToArray());
        return null;
    }

    // ---- referees ----

    private async Task<string> MpAddRefAsync(Match match, string[] parts, CancellationToken cancellationToken)
    {
        if (UserArg(parts, 2) is not { } name)
            return "Usage: !mp addref <username>";
        if (await FindUserAsync(name, cancellationToken).ConfigureAwait(false) is not { } user)
            return string.Create(CultureInfo.InvariantCulture, $"\"{name}\" isn't a player here.");
        lock (match.SyncRoot)
            match.Referees.Add(user.Id);
        return string.Create(CultureInfo.InvariantCulture, $"Added {user.Name} to the match referees. They can join {match.RefereeChannel}.");
    }

    private async Task<string> MpRemoveRefAsync(Match match, string[] parts, CancellationToken cancellationToken)
    {
        if (UserArg(parts, 2) is not { } name)
            return "Usage: !mp removeref <username>";
        if (await FindUserAsync(name, cancellationToken).ConfigureAwait(false) is not { } user)
            return string.Create(CultureInfo.InvariantCulture, $"\"{name}\" isn't a player here.");
        bool removed;
        lock (match.SyncRoot)
            removed = match.Referees.Remove(user.Id);
        if (!removed)
            return string.Create(CultureInfo.InvariantCulture, $"{user.Name} isn't a referee of this match.");
        // Every session of theirs following the room as a referee (the game, IRC, a tournament client window).
        foreach (var online in _players.AllSessions.Where(p => p.UserId == user.Id))
        {
            if (MatchChat.InRoom(match, online) || MatchChat.IsRefereeStaff(online.Presence.Privileges))
                continue;
            if (match.Channel.Members.Any(m => ReferenceEquals(m, online)))
                match.Channel.Leave(online.UserId);
            if (online.IsInChannel(match.RefereeChannel))
            {
                online.LeaveChannel(match.RefereeChannel);
                online.Enqueue(new BanchoPacketWriter(32).WriteStringPacket(ServerPacketId.ChannelKick, match.RefereeChannel).ToArray());
            }
        }
        return string.Create(CultureInfo.InvariantCulture, $"Removed {user.Name} from the match referees.");
    }

    private string MpListRefs(Match match)
    {
        int[] ids;
        lock (match.SyncRoot)
            ids = [.. match.Referees];
        if (ids.Length == 0)
            return "This match has no referees.";
        return "Match referees: " + string.Join(", ", ids.Select(NameOf));
    }

    // ---- settings ----

    private string? MpSettings(Match match)
    {
        var lines = new List<string>();
        lock (match.SyncRoot)
        {
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"Room name: {match.Name}, {match.RefereeChannel}"));
            lines.Add(match.MapId > 0
                ? string.Create(CultureInfo.InvariantCulture, $"Beatmap: {match.MapId} {match.MapName}")
                : "Beatmap: none");
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"Team mode: {match.TeamType}, Win condition: {match.WinCondition}"));
            lines.Add("Active mods: " + (match.FreeMods ? "Freemod" + (match.Mods != 0 ? ", " + ModText(match.Mods) : string.Empty) : ModText(match.Mods)));
            var players = match.Slots.Count(s => s.HasPlayer);
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"Players: {players}{(match.PlayersLocked ? " (locked)" : string.Empty)}"));
            for (var i = 0; i < match.Slots.Length; i++)
            {
                var slot = match.Slots[i];
                if (!slot.HasPlayer)
                    continue;
                var status = (slot.Status & SlotStatus.Ready) != 0 ? "Ready" : (slot.Status & SlotStatus.NoMap) != 0 ? "No Map" : "Not Ready";
                var extra = new List<string>();
                if (slot.UserId == match.HostUserId)
                    extra.Add("Host");
                if (match.TeamType is MatchTeamType.TeamVs or MatchTeamType.TagTeamVs)
                    extra.Add(slot.Team == 1 ? "Team Blue" : slot.Team == 2 ? "Team Red" : "No Team");
                if (match.FreeMods && slot.Mods != 0)
                    extra.Add(ModText(slot.Mods));
                lines.Add(string.Create(CultureInfo.InvariantCulture,
                    $"Slot {i + 1,-2} {status,-9} {NameOf(slot.UserId)}{(extra.Count > 0 ? " [" + string.Join(" / ", extra) + "]" : string.Empty)}"));
            }
        }
        foreach (var line in lines)
            PostToMatch(match, line);
        return null;
    }

    /// <summary>!mp set &lt;teammode&gt; [scoremode] [size]: 0 Head To Head, 1 Tag Coop, 2 Team Vs, 3 Tag Team Vs; 0 Score, 1 Accuracy, 2 Combo, 3 ScoreV2.</summary>
    private string? MpSet(Match match, string[] parts)
    {
        if (parts.Length < 3 || !byte.TryParse(parts[2], CultureInfo.InvariantCulture, out var team) || team > 3)
            return "Usage: !mp set <teammode 0-3> [scoremode 0-3] [size 1-16]";
        byte? score = null;
        if (parts.Length > 3)
        {
            if (!byte.TryParse(parts[3], CultureInfo.InvariantCulture, out var s) || s > 3)
                return "Score mode: 0 Score, 1 Accuracy, 2 Combo, 3 ScoreV2.";
            score = s;
        }
        lock (match.SyncRoot)
        {
            var teams = (MatchTeamType)team is MatchTeamType.TeamVs or MatchTeamType.TagTeamVs;
            if (match.InProgress)
                return "Not while a map is being played.";
            match.TeamType = (MatchTeamType)team;
            if (score is { } win)
                match.WinCondition = (MatchWinCondition)win;
            // Teams on: everyone gets one (alternating), as osu! does; teams off: none.
            var i = 0;
            foreach (var slot in match.Slots)
                if (slot.HasPlayer)
                    slot.Team = teams ? (slot.Team is 1 or 2 ? slot.Team : (byte)(i++ % 2 == 0 ? 1 : 2)) : (byte)0;
        }
        if (parts.Length > 4)
            return MpSize(match, ["mp", "size", parts[4]]);
        MatchBroadcast.UpdateMatch(match, _players);
        return "Changed the match settings.";
    }

    /// <summary>!mp size &lt;1-16&gt;: slots past the size are locked (players there stay until they move).</summary>
    private string MpSize(Match match, string[] parts)
    {
        if (parts.Length < 3 || !int.TryParse(parts[2], CultureInfo.InvariantCulture, out var size) || size is < 1 or > 16)
            return "Usage: !mp size <1-16>";
        lock (match.SyncRoot)
        {
            for (var i = 0; i < match.Slots.Length; i++)
            {
                var slot = match.Slots[i];
                if (slot.HasPlayer)
                    continue;
                slot.Status = i < size ? SlotStatus.Open : SlotStatus.Locked;
            }
        }
        MatchBroadcast.UpdateMatch(match, _players);
        return string.Create(CultureInfo.InvariantCulture, $"Changed the match size to {size}.");
    }

    /// <summary>!mp map &lt;beatmap id&gt; [mode 0-3]: everyone is set to not ready.</summary>
    private async Task<string?> MpMapAsync(Match match, string[] parts, CancellationToken cancellationToken)
    {
        if (parts.Length < 3 || !int.TryParse(parts[2], CultureInfo.InvariantCulture, out var mapId) || mapId <= 0)
            return "Usage: !mp map <beatmap id> [mode 0-3]";
        byte? mode = null;
        if (parts.Length > 3)
        {
            if (!byte.TryParse(parts[3], CultureInfo.InvariantCulture, out var m) || m > 3)
                return "Mode: 0 osu!, 1 taiko, 2 catch, 3 mania.";
            mode = m;
        }
        lock (match.SyncRoot)
            if (match.InProgress)
                return "Not while a map is being played.";

        TomYum.Domain.Entities.Beatmap? map;
        using (var scope = _scopeFactory.CreateScope())
        {
            map = await scope.ServiceProvider.GetRequiredService<TomYum.Domain.Repositories.IBeatmapRepository>()
                .GetByIdAsync(mapId, cancellationToken).ConfigureAwait(false);
            if (map is null && scope.ServiceProvider.GetService<TomYum.Server.Beatmaps.IOsuApiClient>() is { } api)
                map = await api.GetByIdAsync(mapId, cancellationToken).ConfigureAwait(false);
        }
        if (map is null || string.IsNullOrEmpty(map.Md5))
            return string.Create(CultureInfo.InvariantCulture, $"Beatmap {mapId} wasn't found.");

        lock (match.SyncRoot)
        {
            match.MapId = map.Id;
            match.MapMd5 = map.Md5;
            match.MapName = map.FullName;
            match.Mode = mode ?? (byte)map.Mode;
            foreach (var slot in match.Slots)
                if ((slot.Status & (SlotStatus.Ready | SlotStatus.NoMap)) != 0)
                    slot.Status = SlotStatus.NotReady;
        }
        MatchBroadcast.UpdateMatch(match, _players);
        return string.Create(CultureInfo.InvariantCulture, $"Changed beatmap to {map.Id} {map.FullName}");
    }

    /// <summary>!mp mods &lt;mods…|Freemod|None&gt;: e.g. HD HR, DT Freemod (DT for everyone, the rest each player's).</summary>
    private string? MpMods(Match match, string[] parts)
    {
        if (parts.Length < 3)
            return "Usage: !mp mods <mods...|Freemod|None>, e.g. !mp mods HD HR, or !mp mods DT Freemod";
        uint mods = 0;
        var freeMod = false;
        foreach (var word in parts.Skip(2))
        {
            var w = word.ToUpperInvariant();
            if (w is "FREEMOD" or "FM")
            {
                freeMod = true;
                continue;
            }
            if (w is "NONE" or "NM")
                continue;
            if (!ModBits.TryGetValue(w, out var bit))
                return string.Create(CultureInfo.InvariantCulture, $"Unknown mod \"{word}\".");
            mods |= bit;
        }
        lock (match.SyncRoot)
        {
            if (match.InProgress)
                return "Not while a map is being played.";
            match.FreeMods = freeMod;
            // Freemod: only the speed mods stay the room's; each player picks the rest.
            match.Mods = freeMod ? mods & SpeedMods : mods;
            foreach (var slot in match.Slots)
                slot.Mods = 0;
        }
        MatchBroadcast.UpdateMatch(match, _players);
        return "Enabled " + (freeMod ? "Freemod" + (mods & SpeedMods) switch { 0 => string.Empty, var s => ", " + ModText(s) } : mods == 0 ? "no mods" : ModText(mods)) + ".";
    }

    /// <summary>!mp team &lt;username&gt; &lt;red|blue&gt;.</summary>
    private string MpTeam(Match match, string[] parts)
    {
        if (parts.Length < 4 || parts[^1].ToLowerInvariant() is not ("red" or "blue"))
            return "Usage: !mp team <username> <red|blue>";
        var name = string.Join(' ', parts[2..^1]);
        var team = parts[^1].Equals("blue", StringComparison.OrdinalIgnoreCase) ? (byte)1 : (byte)2;
        if ((_players.GetByUsername(name) ?? _players.GetByUsername(name.Replace('_', ' '))) is not { } target)
            return string.Create(CultureInfo.InvariantCulture, $"\"{name}\" is not online.");
        lock (match.SyncRoot)
        {
            var i = match.IndexOf(target.UserId);
            if (i < 0)
                return string.Create(CultureInfo.InvariantCulture, $"{target.Presence.Username} is not in this room.");
            match.Slots[i].Team = team;
        }
        MatchBroadcast.UpdateMatch(match, _players);
        return string.Create(CultureInfo.InvariantCulture, $"Moved {target.Presence.Username} to team {(team == 1 ? "Blue" : "Red")}.");
    }

    /// <summary>!mp move &lt;username&gt; &lt;slot 1-16&gt;.</summary>
    private string MpMove(Match match, string[] parts)
    {
        if (parts.Length < 4 || !int.TryParse(parts[^1], CultureInfo.InvariantCulture, out var to) || to is < 1 or > 16)
            return "Usage: !mp move <username> <slot 1-16>";
        var name = string.Join(' ', parts[2..^1]);
        if ((_players.GetByUsername(name) ?? _players.GetByUsername(name.Replace('_', ' '))) is not { } target)
            return string.Create(CultureInfo.InvariantCulture, $"\"{name}\" is not online.");
        lock (match.SyncRoot)
        {
            var from = match.IndexOf(target.UserId);
            if (from < 0)
                return string.Create(CultureInfo.InvariantCulture, $"{target.Presence.Username} is not in this room.");
            var dest = match.Slots[to - 1];
            if (from == to - 1)
                return string.Create(CultureInfo.InvariantCulture, $"{target.Presence.Username} is already in slot {to}.");
            if (dest.HasPlayer)
                return string.Create(CultureInfo.InvariantCulture, $"Slot {to} isn't free.");
            var src = match.Slots[from];
            dest.UserId = src.UserId;
            dest.Status = src.Status;
            dest.Team = src.Team;
            dest.Mods = src.Mods;
            src.Reset();
        }
        MatchBroadcast.UpdateMatch(match, _players);
        return string.Create(CultureInfo.InvariantCulture, $"Moved {target.Presence.Username} into slot {to}.");
    }

    private static string MpLock(Match match, bool locked)
    {
        lock (match.SyncRoot)
            match.PlayersLocked = locked;
        return locked ? "Locked the match: players can't change slot or team." : "Unlocked the match.";
    }

    private string MpName(Match match, string[] parts)
    {
        if (parts.Length < 3)
            return "Usage: !mp name <name>";
        var name = string.Join(' ', parts.Skip(2));
        if (name.Length > 50)
            name = name[..50];
        lock (match.SyncRoot)
            match.Name = name;
        MatchBroadcast.UpdateMatch(match, _players);
        return string.Create(CultureInfo.InvariantCulture, $"Room name updated to \"{name}\".");
    }

    private string MpPassword(Match match, string[] parts)
    {
        var password = parts.Length > 2 ? string.Join(' ', parts.Skip(2)) : string.Empty;
        lock (match.SyncRoot)
            match.Password = password;
        MatchBroadcast.UpdateMatch(match, _players);
        return password.Length == 0 ? "Removed the match password." : "Changed the match password.";
    }

    private string MpClearHost(Match match)
    {
        lock (match.SyncRoot)
            match.HostUserId = 0;
        MatchBroadcast.UpdateMatch(match, _players);
        return "Cleared match host.";
    }

    private async Task<string?> MpTimerAsync(Match match, string[] parts)
    {
        var seconds = 30;
        if (parts.Length > 2 && (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out seconds) || seconds <= 0))
            return "Usage: !mp timer [seconds]";
        return await MpCountdownCoreAsync(match, seconds, autoStart: false).ConfigureAwait(false);
    }

    private static string MpAbortTimer(Match match)
    {
        CancellationTokenSource? cts;
        lock (match.SyncRoot)
        {
            cts = match.CountdownCts;
            match.CountdownCts = null;
        }
        if (cts is null)
            return "There's no countdown running.";
        cts.Cancel();
        return "Countdown aborted.";
    }

    /// <summary>!mp ban &lt;username&gt;: kicked, and can't join again (!mp unban to let them back).</summary>
    private async Task<string> MpBanAsync(Match match, string[] parts, OnlinePlayer caller, BanchoPrivileges privileges, CancellationToken cancellationToken)
    {
        if (UserArg(parts, 2) is not { } name)
            return "Usage: !mp ban <username>";
        if (await FindUserAsync(name, cancellationToken).ConfigureAwait(false) is not { } user)
            return string.Create(CultureInfo.InvariantCulture, $"\"{name}\" isn't a player here.");
        lock (match.SyncRoot)
            match.Banned.Add(user.Id);
        var inRoom = false;
        lock (match.SyncRoot)
            inRoom = match.IndexOf(user.Id) >= 0;
        if (inRoom)
            MpKick(match, ["mp", "kick", user.Name], caller, privileges);
        return string.Create(CultureInfo.InvariantCulture, $"Banned {user.Name} from the match.");
    }

    private async Task<string> MpUnbanAsync(Match match, string[] parts, CancellationToken cancellationToken)
    {
        if (UserArg(parts, 2) is not { } name || await FindUserAsync(name, cancellationToken).ConfigureAwait(false) is not { } user)
            return "Usage: !mp unban <username>";
        lock (match.SyncRoot)
            match.Banned.Remove(user.Id);
        return string.Create(CultureInfo.InvariantCulture, $"Unbanned {user.Name} from the match.");
    }

    // ---- helpers ----

    private static string? UserArg(string[] parts, int from) => parts.Length > from ? string.Join(' ', parts.Skip(from)) : null;

    /// <summary>A player by name (spaces or underscores), online or not; null when there's no such account.</summary>
    private async Task<(int Id, string Name)?> FindUserAsync(string name, CancellationToken cancellationToken)
    {
        if ((_players.GetByUsername(name) ?? _players.GetByUsername(name.Replace('_', ' '))) is { } online)
            return (online.UserId, online.Presence.Username);
        using var scope = _scopeFactory.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<TomYum.Domain.Repositories.IUserRepository>();
        var user = await users.GetBySafeNameAsync(TomYum.Domain.Entities.User.MakeSafeName(name), cancellationToken).ConfigureAwait(false)
            ?? await users.GetBySafeNameAsync(TomYum.Domain.Entities.User.MakeSafeName(name.Replace('_', ' ')), cancellationToken).ConfigureAwait(false);
        if (user is not null)
            _refereeNames[user.Id] = user.Username;
        return user is null ? null : (user.Id, user.Username);
    }

    // Names of referees who aren't online, for !mp listrefs.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> _refereeNames = new();

    private string NameOf(int userId) => _players.GetByUserId(userId)?.Presence.Username
        ?? (_refereeNames.TryGetValue(userId, out var name) ? name : userId.ToString(CultureInfo.InvariantCulture));

    private const uint SpeedMods = 64 | 256 | 512; // DT, HT, NC

    private static readonly Dictionary<string, uint> ModBits = new(StringComparer.Ordinal)
    {
        ["NF"] = 1, ["EZ"] = 2, ["TD"] = 4, ["HD"] = 8, ["HR"] = 16, ["SD"] = 32, ["DT"] = 64, ["RX"] = 128,
        ["HT"] = 256, ["NC"] = 512 | 64, ["FL"] = 1024, ["SO"] = 4096, ["AP"] = 8192, ["PF"] = 16384 | 32,
        ["FI"] = 1 << 20, ["MR"] = 1 << 30, ["V2"] = 1 << 29,
    };

    private static string ModText(uint mods)
    {
        if (mods == 0)
            return "None";
        var names = new List<string>();
        foreach (var (name, bit) in ModBits)
        {
            // NC and PF include DT and SD: show the bigger one only.
            if ((mods & bit) == bit && !(name == "DT" && (mods & 512) != 0) && !(name == "SD" && (mods & 16384) != 0))
                names.Add(name);
        }
        return string.Join(" ", names);
    }
}

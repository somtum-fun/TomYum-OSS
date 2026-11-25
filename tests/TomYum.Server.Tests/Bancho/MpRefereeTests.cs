using TomYum.Bancho;
using TomYum.Domain.Entities;
using TomYum.Server.Bancho;
using TomYum.Server.Beatmaps;
using Xunit;

namespace TomYum.Server.Tests.Bancho;

/// <summary>BanchoBot's referee commands: !mp make, and running a room from its #mp_&lt;id&gt; channel without a slot.</summary>
public class MpRefereeTests
{
    private sealed class NoMaps : IOsuApiClient
    {
        public Task<Beatmap?> GetByMd5Async(string md5, CancellationToken cancellationToken = default) => Task.FromResult<Beatmap?>(null);

        public Task<IReadOnlyList<Beatmap>> GetSetAsync(int setId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Beatmap>>([]);

        public Task<IReadOnlyList<Beatmap>> GetSinceAsync(DateTimeOffset since, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Beatmap>>([]);

        public bool SupportsSince => false;
    }

    private sealed class Setup
    {
        public PlayerRegistry Players { get; } = new();
        public MatchRegistry Matches { get; } = new();
        public BanchoBotCommands Commands { get; }

        public Setup() => Commands = new BanchoBotCommands(new TomYumVersion(), Players, new ChannelRegistry(), Matches,
            new BeatmapService(new NoMaps()), TestScopeFactory.Create(new InMemoryUserRepository()),
            new Plugins.PluginCommandRegistry(), new Plugins.LoadedPluginRegistry());

        public OnlinePlayer Add(int id, string name, BanchoPrivileges privileges = BanchoPrivileges.Player) =>
            Players.Add(new BanchoPresence { UserId = id, Username = name, Privileges = privileges });

        public Task<string?> Say(OnlinePlayer who, string text, string? channel = null) =>
            Commands.TryHandleAsync(who, text, who.Presence.Privileges, channel);

        public TomYum.Server.Bancho.Match Join(TomYum.Server.Bancho.Match room, OnlinePlayer player)
        {
            lock (room.SyncRoot)
                room.Slots[room.FirstOpenSlot()].Join(player.UserId);
            room.Channel.Join(player);
            return room;
        }
    }

    [Fact]
    public async Task MpMake_MakesAnEmptyRoomTheCallerReferees()
    {
        var s = new Setup();
        var referee = s.Add(10, "Referee");

        var reply = await s.Say(referee, "!mp make OWC: (Team A) vs (Team B)");

        var room = Assert.Single(s.Matches.All);
        Assert.Equal($"Created the tournament match #mp_{room.Id} OWC: (Team A) vs (Team B)", reply);
        Assert.True(room.RefereeRoom);
        Assert.Contains(10, room.Referees);
        Assert.Empty(room.PlayerIds());
        Assert.Equal(0, room.HostUserId);
        Assert.True(room.Channel.Contains(10));
        Assert.Equal($"#mp_{room.Id}", MatchChat.NameFor(room, referee));
    }

    [Fact]
    public async Task Referee_RunsTheRoomFromItsChannel_WithoutASlot()
    {
        var s = new Setup();
        var referee = s.Add(10, "Referee");
        var a = s.Add(11, "Alice");
        var b = s.Add(12, "Bob");
        await s.Say(referee, "!mp make Final");
        var room = Assert.Single(s.Matches.All);
        s.Join(room, a);
        s.Join(room, b);
        var channel = room.RefereeChannel;

        Assert.Equal("Changed the match settings.", await s.Say(referee, "!mp set 2 3", channel));
        Assert.Equal(MatchTeamType.TeamVs, room.TeamType);
        Assert.Equal(MatchWinCondition.ScoreV2, room.WinCondition);

        Assert.Equal("Moved Bob to team Blue.", await s.Say(referee, "!mp team Bob blue", channel));
        Assert.Equal(1, room.Slots[room.IndexOf(12)].Team);

        Assert.Equal("Enabled Freemod, DT.", await s.Say(referee, "!mp mods DT Freemod", channel));
        Assert.True(room.FreeMods);
        Assert.Equal(64u, room.Mods);

        Assert.Equal("Moved Alice into slot 8.", await s.Say(referee, "!mp move Alice 8", channel));
        Assert.Equal(7, room.IndexOf(11));

        Assert.Equal("Changed the match size to 4.", await s.Say(referee, "!mp size 4", channel));
        Assert.Equal(SlotStatus.Locked, room.Slots[5].Status);

        Assert.Equal("Bob is now the host.", await s.Say(referee, "!mp host Bob", channel));
        Assert.Equal(12, room.HostUserId);
        Assert.Equal("Cleared match host.", await s.Say(referee, "!mp clearhost", channel));
        Assert.Equal(0, room.HostUserId);
    }

    [Fact]
    public async Task APlayer_IsNoReferee_AndAnAddedOneIs()
    {
        var s = new Setup();
        var referee = s.Add(10, "Referee");
        var other = s.Add(13, "Other");
        await s.Say(referee, "!mp make Final");
        var room = Assert.Single(s.Matches.All);

        Assert.Equal("Only the host or a referee can do that.", await s.Say(other, "!mp size 4", room.RefereeChannel));
        Assert.Equal($"Added Other to the match referees. They can join {room.RefereeChannel}.", await s.Say(referee, "!mp addref Other", room.RefereeChannel));
        Assert.Equal("Changed the match size to 4.", await s.Say(other, "!mp size 4", room.RefereeChannel));
        Assert.Equal("Match referees: Referee, Other", await s.Say(other, "!mp listrefs", room.RefereeChannel));
        Assert.Equal("Removed Other from the match referees.", await s.Say(referee, "!mp removeref Other", room.RefereeChannel));
        Assert.Equal("Only the host or a referee can do that.", await s.Say(other, "!mp size 6", room.RefereeChannel));
    }

    [Fact]
    public async Task ARefereeRoom_StaysOpenWhenEmpty_UntilClosed()
    {
        var s = new Setup();
        var referee = s.Add(10, "Referee");
        var a = s.Add(11, "Alice");
        await s.Say(referee, "!mp make Final");
        var room = Assert.Single(s.Matches.All);
        s.Join(room, a);

        TomYum.Server.Bancho.Packets.Match.MatchBroadcast.RemovePlayer(room, a, s.Players, s.Matches);
        Assert.Same(room, Assert.Single(s.Matches.All));
        Assert.True(room.Channel.Contains(10)); // the referee keeps the room's chat

        Assert.Null(await s.Say(referee, "!mp close", room.RefereeChannel));
        Assert.Empty(s.Matches.All);
        Assert.False(room.Channel.Contains(10));
    }

    [Fact]
    public async Task Ban_KicksAndKeepsOut()
    {
        var s = new Setup();
        var referee = s.Add(10, "Referee");
        var a = s.Add(11, "Alice");
        await s.Say(referee, "!mp make Final");
        var room = Assert.Single(s.Matches.All);
        s.Join(room, a);

        Assert.Equal("Banned Alice from the match.", await s.Say(referee, "!mp ban Alice", room.RefereeChannel));
        Assert.Equal(-1, room.IndexOf(11));
        Assert.Contains(11, room.Banned);
    }

    [Fact]
    public async Task AnyAccount_CanBeAReferee_OnlineOrNot()
    {
        var users = new InMemoryUserRepository();
        await users.AddAsync(new User { Id = 20, Username = "Offline Ref", SafeName = User.MakeSafeName("Offline Ref") });
        var players = new PlayerRegistry();
        var matches = new MatchRegistry();
        var commands = new BanchoBotCommands(new TomYumVersion(), players, new ChannelRegistry(), matches,
            new BeatmapService(new NoMaps()), TestScopeFactory.Create(users), new Plugins.PluginCommandRegistry(), new Plugins.LoadedPluginRegistry());
        var referee = players.Add(new BanchoPresence { UserId = 10, Username = "Referee" });
        await commands.TryHandleAsync(referee, "!mp make Final", BanchoPrivileges.Player);
        var room = Assert.Single(matches.All);

        Assert.Equal($"Added Offline Ref to the match referees. They can join {room.RefereeChannel}.",
            await commands.TryHandleAsync(referee, "!mp addref Offline_Ref", BanchoPrivileges.Player, room.RefereeChannel));
        Assert.Contains(20, room.Referees);
        Assert.Equal("Match referees: Referee, Offline Ref", await commands.TryHandleAsync(referee, "!mp listrefs", BanchoPrivileges.Player, room.RefereeChannel));
    }

    [Fact]
    public void LobbyUpdates_ReachTournamentClientWindows()
    {
        var players = new PlayerRegistry();
        var window = players.AddTournamentClient(new BanchoPresence { UserId = 30, Username = "Streamer" })!;
        window.InLobby = true;
        TomYum.Server.Bancho.Packets.Match.MatchBroadcast.ToLobby(players, [1, 2, 3]);
        Assert.True(window.QueuedBytes > 0);
    }

    [Fact]
    public async Task WithoutARoom_TheCommandSaysHow()
    {
        var s = new Setup();
        var someone = s.Add(10, "Someone");
        var reply = await s.Say(someone, "!mp settings");
        Assert.StartsWith("You are not in a multiplayer room.", reply, StringComparison.Ordinal);
    }

    [Fact]
    public void RoomChat_HasTwoNames()
    {
        var s = new Setup();
        var room = s.Matches.Create(0, "room", string.Empty, string.Empty, 0, string.Empty, 0, default, default, false, 0, 0);
        var player = s.Add(11, "Alice");
        var referee = s.Add(10, "Referee");
        s.Join(room, player);
        room.Referees.Add(10);

        Assert.Equal("#multiplayer", MatchChat.NameFor(room, player));
        Assert.Equal(room.RefereeChannel, MatchChat.NameFor(room, referee));
        Assert.True(MatchChat.IsReferee(room, referee));
        Assert.False(MatchChat.IsReferee(room, player));
        Assert.Same(room, MatchChat.FromChannelName(s.Matches, room.RefereeChannel));
        Assert.Null(MatchChat.FromChannelName(s.Matches, "#mp_x"));
    }
}

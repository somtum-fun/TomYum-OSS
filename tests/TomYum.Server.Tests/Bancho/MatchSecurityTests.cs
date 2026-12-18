using Microsoft.Extensions.DependencyInjection;
using TomYum.Bancho;
using TomYum.Domain.Entities;
using TomYum.Domain.Enums;
using TomYum.Domain.Repositories;
using TomYum.Plugins.Abstractions;
using TomYum.Server.Bancho;
using TomYum.Server.Bancho.Packets;
using TomYum.Server.Bancho.Packets.Match;
using Xunit;

namespace TomYum.Server.Tests.Bancho;

/// <summary>Regression tests for Bancho input validation and multiplayer slot integrity.</summary>
public class MatchSecurityTests
{
    private sealed class StubEventBus : IEventBus
    {
        public IDisposable Subscribe<TEvent>(Func<TEvent, CancellationToken, Task> handler) where TEvent : IPluginEvent => new Noop();
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : IPluginEvent => Task.CompletedTask;
        private sealed class Noop : IDisposable { public void Dispose() { } }
    }

    private sealed class RecordingStatsRepo : IUserStatsRepository
    {
        public List<int> RequestedModes { get; } = [];

        public Task<UserStats?> GetAsync(int userId, int mode, CancellationToken cancellationToken = default)
            => Task.FromResult<UserStats?>(new UserStats { UserId = userId, Mode = mode });

        public Task<UserStats> GetOrCreateAsync(int userId, int mode, CancellationToken cancellationToken = default)
        {
            RequestedModes.Add(mode);
            return Task.FromResult(new UserStats { UserId = userId, Mode = mode });
        }

        public Task<UserStats> UpdateAsync(UserStats stats, CancellationToken cancellationToken = default) => Task.FromResult(stats);
        public Task<int> GetGlobalRankAsync(int userId, int mode, CancellationToken cancellationToken = default) => Task.FromResult(1);
        public Task<int> GetCountryRankAsync(int userId, string country, int mode, CancellationToken cancellationToken = default) => Task.FromResult(1);
        public Task<IReadOnlyList<UserStats>> GetLeaderboardAsync(int mode, int limit, int offset, string? country = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<UserStats>>([]);
    }

    private static ClientPacketContext Context(
        OnlinePlayer player,
        PlayerRegistry players,
        MatchRegistry matches,
        byte[] payload,
        BanchoPacketWriter response,
        IServiceProvider? services = null) =>
        new(player, players, new ChannelRegistry(), matches, services ?? new ServiceCollection().BuildServiceProvider(), payload, response);

    private static byte[] EncodeMatchBody(Match template) =>
        MatchBroadcast.EncodeMatch(ServerPacketId.UpdateMatch, template, sendPassword: true)[PacketHeader.Size..];

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(3, 0, 3)]
    [InlineData(0, 1 << 7, 4)]   // std + RX -> 4
    [InlineData(3, 1 << 7, 3)]   // mania + RX -> stays 3 (no rx!mania = 7)
    [InlineData(0, 1 << 13, 8)]  // std + AP -> 8
    [InlineData(1, 1 << 13, 1)]  // taiko + AP -> stays 1 (no ap!taiko = 9)
    [InlineData(255, 0, 0)]      // out-of-range -> 0
    [InlineData(255, 1 << 13, 0)]
    public void GameMode_FromLegacyMods_OnlyProducesValidModes(int vanilla, int mods, int expected)
    {
        var result = GameMode.FromLegacyMods(vanilla, mods);
        Assert.Equal(expected, result);
        Assert.True(GameMode.IsValid(result));
    }

    [Fact]
    public async Task ChangeAction_RejectsOutOfRangeModeByte_AndDoesNotCreateJunkStatsRows()
    {
        var statsRepo = new RecordingStatsRepo();
        var services = new ServiceCollection()
            .AddSingleton<IUserStatsRepository>(statsRepo)
            .AddSingleton<IEventBus>(new StubEventBus())
            .BuildServiceProvider();

        var players = new PlayerRegistry();
        var player = players.Add(new BanchoPresence { UserId = 501, Username = "Probe", Mode = 0, GameMode = 0 });

        var payload = new BanchoPacketWriter(64)
            .WriteByte(0)           // action
            .WriteString(string.Empty)
            .WriteString(string.Empty)
            .WriteUInt32(0)         // mods
            .WriteByte(200)         // bogus mode byte!
            .WriteInt32(0)
            .ToArray();

        await new ChangeActionHandler().HandleAsync(Context(player, players, new MatchRegistry(), payload, new BanchoPacketWriter(), services));

        Assert.Equal(0, player.Presence.Mode);
        Assert.Equal(0, player.Presence.GameMode);
        Assert.Empty(statsRepo.RequestedModes);
    }

    [Fact]
    public async Task MatchLock_OnOccupiedSlot_KicksPlayerProperlyAndLocksSlot()
    {
        var players = new PlayerRegistry();
        var matches = new MatchRegistry();
        var host = players.Add(new BanchoPresence { UserId = 2, Username = "Host" });
        var guest = players.Add(new BanchoPresence { UserId = 3, Username = "Guest" });

        var template = new MatchRegistry().Create(2, "room", string.Empty, "map", 1, "md5", 0, default, default, false, 0, 0);
        await new CreateMatchHandler().HandleAsync(Context(host, players, matches, EncodeMatchBody(template), new BanchoPacketWriter()));
        var match = matches.GetByUserId(2)!;
        var joinPayload = new BanchoPacketWriter(16).WriteInt32(match.Id).WriteString(string.Empty).ToArray();
        await new JoinMatchHandler().HandleAsync(Context(guest, players, matches, joinPayload, new BanchoPacketWriter()));

        var guestSlot = match.IndexOf(3);
        Assert.True(guestSlot >= 0);

        // Host locks the guest's slot (= Kick in osu!stable)
        var lockPayload = new BanchoPacketWriter(8).WriteInt32(guestSlot).ToArray();
        await new MatchLockHandler().HandleAsync(Context(host, players, matches, lockPayload, new BanchoPacketWriter()));

        Assert.Equal(SlotStatus.Locked, match.Slots[guestSlot].Status);
        Assert.Equal(0, match.Slots[guestSlot].UserId);
        Assert.Null(matches.GetByUserId(3));
        Assert.Equal([2], match.PlayerIds());
        Assert.DoesNotContain(match.Channel.Members, m => m.UserId == 3);

        // Host trying to lock their own slot is ignored
        var hostSlot = match.IndexOf(2);
        var selfLock = new BanchoPacketWriter(8).WriteInt32(hostSlot).ToArray();
        await new MatchLockHandler().HandleAsync(Context(host, players, matches, selfLock, new BanchoPacketWriter()));
        Assert.Equal(2, match.Slots[hostSlot].UserId);
        Assert.True(match.Slots[hostSlot].HasPlayer);
    }

    [Fact]
    public async Task MatchChangeSettings_IgnoresClientSlotStatuses_PreventsGhostSlotsAndStatusOverwrite()
    {
        var players = new PlayerRegistry();
        var matches = new MatchRegistry();
        var host = players.Add(new BanchoPresence { UserId = 2, Username = "Host" });
        var guest = players.Add(new BanchoPresence { UserId = 3, Username = "Guest" });

        var template = new MatchRegistry().Create(2, "room", string.Empty, "map", 10, "md5-a", 0, default, default, false, 0, 0);
        await new CreateMatchHandler().HandleAsync(Context(host, players, matches, EncodeMatchBody(template), new BanchoPacketWriter()));
        var match = matches.GetByUserId(2)!;
        var joinPayload = new BanchoPacketWriter(16).WriteInt32(match.Id).WriteString(string.Empty).ToArray();
        await new JoinMatchHandler().HandleAsync(Context(guest, players, matches, joinPayload, new BanchoPacketWriter()));

        var guestSlot = match.IndexOf(3);
        match.Slots[guestSlot].Status = SlotStatus.Ready;

        // Craft a malicious/stale composite where:
        // - slot 5 (empty) claims HasPlayer (NotReady) -> would inject a ghost UserId=0 slot
        // - guest's slot claims NotReady (stale host view while guest already readied up, same map!)
        var forged = new Match(match.Id, 2, "renamed", string.Empty, "map", 10, "md5-a", 0, MatchWinCondition.Score, MatchTeamType.HeadToHead, false, 0, 0);
        forged.Slots[0].Status = SlotStatus.NotReady;
        forged.Slots[0].UserId = 2;
        forged.Slots[guestSlot].Status = SlotStatus.NotReady;
        forged.Slots[guestSlot].UserId = 3;
        forged.Slots[5].Status = SlotStatus.NotReady;
        forged.Slots[5].UserId = 999;

        await new MatchChangeSettingsHandler().HandleAsync(Context(host, players, matches, EncodeMatchBody(forged), new BanchoPacketWriter()));

        Assert.Equal("renamed", match.Name);
        Assert.Equal(SlotStatus.Open, match.Slots[5].Status);   // NO ghost slot!
        Assert.Equal(0, match.Slots[5].UserId);
        Assert.Equal(SlotStatus.Ready, match.Slots[guestSlot].Status); // Guest's Ready preserved on non-map change!
        Assert.Equal(3, match.Slots[guestSlot].UserId);

        // Changing the beatmap unreadies Ready players server-side
        var mapChange = new Match(match.Id, 2, "renamed", string.Empty, "new map", 20, "md5-b", 0, MatchWinCondition.Score, MatchTeamType.HeadToHead, false, 0, 0);
        await new MatchChangeSettingsHandler().HandleAsync(Context(host, players, matches, EncodeMatchBody(mapChange), new BanchoPacketWriter()));
        Assert.Equal(20, match.MapId);
        Assert.Equal(SlotStatus.NotReady, match.Slots[guestSlot].Status);
    }

    [Fact]
    public async Task MatchChangeMods_FreeModSplitsHostSpeedModsAndRestrictsGuestMods()
    {
        var players = new PlayerRegistry();
        var matches = new MatchRegistry();
        var host = players.Add(new BanchoPresence { UserId = 2, Username = "Host" });
        var guest = players.Add(new BanchoPresence { UserId = 3, Username = "Guest" });

        var template = new MatchRegistry().Create(2, "freemod", string.Empty, "map", 10, "md5-a", 0, default, default, freeMods: true, mods: 0, seed: 0);
        await new CreateMatchHandler().HandleAsync(Context(host, players, matches, EncodeMatchBody(template), new BanchoPacketWriter()));
        var match = matches.GetByUserId(2)!;
        var joinPayload = new BanchoPacketWriter(16).WriteInt32(match.Id).WriteString(string.Empty).ToArray();
        await new JoinMatchHandler().HandleAsync(Context(guest, players, matches, joinPayload, new BanchoPacketWriter()));

        // Host selects DT + NC + HD + HR together in one MATCH_CHANGE_MODS packet
        var hostMods = (uint)(Mods.DoubleTime | Mods.Nightcore | Mods.Hidden | Mods.HardRock);
        var hostPayload = new BanchoPacketWriter(8).WriteUInt32(hostMods).ToArray();
        await new MatchChangeModsHandler().HandleAsync(Context(host, players, matches, hostPayload, new BanchoPacketWriter()));

        Assert.Equal((uint)(Mods.DoubleTime | Mods.Nightcore), match.Mods);
        Assert.Equal((uint)(Mods.Hidden | Mods.HardRock), match.Slots[match.IndexOf(2)].Mods);

        // Guest sends HT + FL: room mods stay DT+NC, guest slot gets only FL
        var guestMods = (uint)(Mods.HalfTime | Mods.Flashlight);
        var guestPayload = new BanchoPacketWriter(8).WriteUInt32(guestMods).ToArray();
        await new MatchChangeModsHandler().HandleAsync(Context(guest, players, matches, guestPayload, new BanchoPacketWriter()));

        Assert.Equal((uint)(Mods.DoubleTime | Mods.Nightcore), match.Mods);
        Assert.Equal((uint)Mods.Flashlight, match.Slots[match.IndexOf(3)].Mods);

        // Host switches room to HT + EZ: room mods become HT, host slot becomes EZ
        var hostHt = (uint)(Mods.HalfTime | Mods.Easy);
        await new MatchChangeModsHandler().HandleAsync(Context(host, players, matches, new BanchoPacketWriter(8).WriteUInt32(hostHt).ToArray(), new BanchoPacketWriter()));
        Assert.Equal((uint)Mods.HalfTime, match.Mods);
        Assert.Equal((uint)Mods.Easy, match.Slots[match.IndexOf(2)].Mods);
    }

    [Fact]
    public async Task CreateMatch_RespectsInitialLockedSlotsAndIgnoresForgedPlayerSlots()
    {
        var players = new PlayerRegistry();
        var matches = new MatchRegistry();
        var host = players.Add(new BanchoPresence { UserId = 2, Username = "Host" });

        // Host requests a 4-slot room (slots 0..3 open, slots 4..15 locked), with forged Ready on slot 2 and Locked on slot 0
        var template = new Match(0, 2, "4-player", string.Empty, "map", 10, "md5-a", 0, MatchWinCondition.Score, MatchTeamType.HeadToHead, false, 0, 0);
        template.Slots[0].Status = SlotStatus.Locked; // must still join host in slot 0
        template.Slots[2].Status = SlotStatus.Ready;  // forged HasPlayer must stay Open
        template.Slots[2].UserId = 999;
        for (var i = 4; i < 16; i++)
            template.Slots[i].Status = SlotStatus.Locked;

        await new CreateMatchHandler().HandleAsync(Context(host, players, matches, EncodeMatchBody(template), new BanchoPacketWriter()));
        var match = matches.GetByUserId(2)!;

        Assert.Equal(SlotStatus.NotReady, match.Slots[0].Status);
        Assert.Equal(2, match.Slots[0].UserId);
        Assert.Equal(SlotStatus.Open, match.Slots[1].Status);
        Assert.Equal(SlotStatus.Open, match.Slots[2].Status);
        Assert.Equal(0, match.Slots[2].UserId);
        Assert.Equal(SlotStatus.Open, match.Slots[3].Status);
        for (var i = 4; i < 16; i++)
            Assert.Equal(SlotStatus.Locked, match.Slots[i].Status);
    }
}

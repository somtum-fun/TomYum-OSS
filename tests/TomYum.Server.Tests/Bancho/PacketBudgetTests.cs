using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TomYum.Bancho;
using TomYum.Server.Bancho;
using TomYum.Server.Bancho.Packets;
using Xunit;

namespace TomYum.Server.Tests.Bancho;

/// <summary>
/// Packets that make work for other players have a budget per session (<see cref="PacketBudget"/>): a flood
/// is cut off, a real client's login burst and a tournament client's windows are not.
/// </summary>
public class PacketBudgetTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CountingHandler(ClientPacketId id) : IClientPacketHandler
    {
        public int Count { get; private set; }

        public byte LastPayloadByte { get; private set; }

        public ClientPacketId PacketId => id;

        public Task HandleAsync(ClientPacketContext context, CancellationToken cancellationToken = default)
        {
            Count++;
            LastPayloadByte = context.Payload.Length > 0 ? context.Payload.Span[0] : (byte)0;
            return Task.CompletedTask;
        }
    }

    private static byte[] Frame(ClientPacketId id, params byte[] payload)
    {
        var frame = new byte[PacketHeader.Size + payload.Length];
        BitConverter.GetBytes((ushort)id).CopyTo(frame, 0);
        BitConverter.GetBytes((uint)payload.Length).CopyTo(frame, 3);
        payload.CopyTo(frame, PacketHeader.Size);
        return frame;
    }

    private static byte[] Repeat(ClientPacketId id, int times) =>
        Enumerable.Repeat(Frame(id), times).SelectMany(b => b).ToArray();

    private static Task<byte[]> DispatchAsync(BanchoPacketDispatcher dispatcher, PlayerRegistry registry, OnlinePlayer player, byte[] body) =>
        dispatcher.DispatchAsync(player, registry, new ChannelRegistry(), new MatchRegistry(), new ServiceCollection().BuildServiceProvider(), body);

    [Fact]
    public async Task ChangeActions_InOneRequest_OnlyTheLastIsRun()
    {
        var action = new CountingHandler(ClientPacketId.ChangeAction);
        var dispatcher = new BanchoPacketDispatcher([action], NullLogger<BanchoPacketDispatcher>.Instance, time: new Clock());
        var registry = new PlayerRegistry();
        var player = registry.Add(new BanchoPresence { UserId = 2, Username = "A" });
        var body = Enumerable.Range(0, BanchoPacketDispatcher.MaxPacketsPerRequest)
            .SelectMany(i => Frame(ClientPacketId.ChangeAction, (byte)i)).ToArray();

        await DispatchAsync(dispatcher, registry, player, body);

        Assert.Equal(1, action.Count);
        Assert.Equal((byte)((BanchoPacketDispatcher.MaxPacketsPerRequest - 1) & 0xFF), action.LastPayloadByte);
    }

    [Fact]
    public async Task AFlood_AcrossRequests_IsCutOff_UntilTheWindowPasses()
    {
        var clock = new Clock();
        var ready = new CountingHandler(ClientPacketId.MatchReady);
        var action = new CountingHandler(ClientPacketId.ChangeAction);
        var dispatcher = new BanchoPacketDispatcher([ready, action], NullLogger<BanchoPacketDispatcher>.Instance, time: clock);
        var registry = new PlayerRegistry();
        var player = registry.Add(new BanchoPresence { UserId = 2, Username = "A" });

        for (var poll = 0; poll < 20; poll++)
            await DispatchAsync(dispatcher, registry, player, [.. Repeat(ClientPacketId.MatchReady, 500), .. Frame(ClientPacketId.ChangeAction)]);
        var readyInWindow = ready.Count;
        var actionsInWindow = action.Count;
        Assert.InRange(readyInWindow, 1, 200);
        Assert.Equal(20, actionsInWindow); // one a poll, under its budget

        clock.Now += PacketBudget.Window;
        await DispatchAsync(dispatcher, registry, player, Repeat(ClientPacketId.MatchReady, 1));
        Assert.Equal(readyInWindow + 1, ready.Count);
    }

    [Fact]
    public async Task OverBudget_WithEnforceOff_IsOnlyLogged()
    {
        var ready = new CountingHandler(ClientPacketId.MatchReady);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Bancho:PacketBudget:Enforce"] = "false" }).Build();
        var dispatcher = new BanchoPacketDispatcher([ready], NullLogger<BanchoPacketDispatcher>.Instance, config, new Clock());
        var registry = new PlayerRegistry();
        var player = registry.Add(new BanchoPresence { UserId = 2, Username = "A" });

        await DispatchAsync(dispatcher, registry, player, Repeat(ClientPacketId.MatchReady, 500));

        Assert.Equal(500, ready.Count);
    }

    [Fact]
    public async Task ALoginBurst_IsNotCutOff()
    {
        // What stable sends in its first polls: presence for everyone, stats, a status, a dozen channels, the lobby.
        var handlers = new[]
        {
            ClientPacketId.UserPresenceRequestAll, ClientPacketId.UserStatsRequest, ClientPacketId.ChangeAction,
            ClientPacketId.ChannelJoin, ClientPacketId.JoinLobby, ClientPacketId.BeatmapInfoRequest, ClientPacketId.FriendAdd,
        }.Select(id => new CountingHandler(id)).ToArray();
        var dispatcher = new BanchoPacketDispatcher(handlers, NullLogger<BanchoPacketDispatcher>.Instance, time: new Clock());
        var registry = new PlayerRegistry();
        var player = registry.Add(new BanchoPresence { UserId = 2, Username = "A" });
        byte[] burst =
        [
            .. Frame(ClientPacketId.UserPresenceRequestAll), .. Frame(ClientPacketId.UserStatsRequest),
            .. Frame(ClientPacketId.ChangeAction), .. Repeat(ClientPacketId.ChannelJoin, 40),
            .. Frame(ClientPacketId.JoinLobby), .. Repeat(ClientPacketId.BeatmapInfoRequest, 5),
        ];

        for (var poll = 0; poll < 3; poll++)
            await DispatchAsync(dispatcher, registry, player, burst);

        Assert.Equal(3, handlers[0].Count);
        Assert.Equal(3, handlers[1].Count);
        Assert.Equal(3, handlers[2].Count);
        Assert.Equal(120, handlers[3].Count);
        Assert.Equal(3, handlers[4].Count);
        Assert.Equal(15, handlers[5].Count);
    }

    [Fact]
    public async Task TournamentWindows_EachHaveTheirOwnBudget()
    {
        var spectate = new CountingHandler(ClientPacketId.StartSpectating);
        var presence = new CountingHandler(ClientPacketId.UserPresenceRequestAll);
        var dispatcher = new BanchoPacketDispatcher([spectate, presence], NullLogger<BanchoPacketDispatcher>.Instance, time: new Clock());
        var registry = new PlayerRegistry();
        var windows = Enumerable.Range(0, PlayerRegistry.MaxTournamentClients)
            .Select(_ => registry.AddTournamentClient(new BanchoPresence { UserId = 5, Username = "Ref" })!)
            .Append(registry.Add(new BanchoPresence { UserId = 5, Username = "Ref" }))
            .ToList();

        foreach (var window in windows)
            await DispatchAsync(dispatcher, registry, window, [.. Repeat(ClientPacketId.StartSpectating, 10), .. Repeat(ClientPacketId.UserPresenceRequestAll, 2)]);

        Assert.Equal(10 * windows.Count, spectate.Count);
        Assert.Equal(2 * windows.Count, presence.Count);
    }
}

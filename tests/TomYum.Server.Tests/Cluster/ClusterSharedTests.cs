using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using TomYum.Bancho;
using TomYum.Server.Bancho;
using TomYum.Server.Cluster;
using Xunit;

namespace TomYum.Server.Tests.Cluster;

/// <summary>Channel members and per-player limits across nodes (docs/scaling.md).</summary>
[Collection(RedisFactAttribute.Collection)]
public sealed class ClusterSharedTests
{
    private static BanchoPresence Presence(int id, string name) => new() { UserId = id, Username = name };

    private static (ClusterLeadership Leadership, ClusterNodes Nodes) Node(string id, IConnectionMultiplexer redis)
    {
        var leadership = new ClusterLeadership(new ClusterOptions { Enabled = true, NodeId = id }, TimeProvider.System,
            NullLogger<ClusterLeadership>.Instance, redis);
        return (leadership, new ClusterNodes(new ClusterOptions { Enabled = true, NodeId = id }, leadership, TimeProvider.System,
            NullLogger<ClusterNodes>.Instance, redis));
    }

    [Fact]
    public void LocalMembers_LeaveOutStandInsRestrictedAndBanchoBot()
    {
        var channels = new ChannelRegistry();
        var osu = new ChatChannel("#osu", "t", autoJoin: true);
        channels.Add(osu);
        osu.Join(new OnlinePlayer("a", Presence(1, "here")));
        osu.Join(new OnlinePlayer("b", Presence(2, "stand-in")) { Relay = _ => { } });
        osu.Join(new OnlinePlayer("c", Presence(3, "hidden")) { IsRestricted = true });
        osu.Join(new OnlinePlayer("d", Presence(BanchoBot.UserId, "BanchoBot")));

        Assert.Equal(["here"], ChannelRoster.Local(channels)["#osu"]);
    }

    [RedisFact]
    public async Task ChannelMembers_OnOtherNodes_AreCountedAndNamed()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable(RedisFactAttribute.EnvVar)!);
        await redis.GetDatabase().KeyDeleteAsync([ClusterNodes.SetKey, ClusterNodes.NodeKey("roster-a"), ClusterNodes.NodeKey("roster-b"),
            ChannelRoster.Key("roster-a"), ChannelRoster.Key("roster-b")]);
        var (la, na) = Node("roster-a", redis);
        var (lb, nb) = Node("roster-b", redis);
        await na.ReportAsync();
        await nb.ReportAsync();

        ChannelRegistry Registry(string player, int id)
        {
            var registry = new ChannelRegistry();
            var osu = new ChatChannel("#osu", "t", autoJoin: true);
            registry.Add(osu);
            osu.Join(new OnlinePlayer(player, Presence(id, player)));
            return registry;
        }

        var onA = Registry("alice", 1);
        var onB = Registry("bob", 2);
        var rosterA = new ChannelRoster(la, na, onA, TimeProvider.System, NullLogger<ChannelRoster>.Instance, redis);
        var rosterB = new ChannelRoster(lb, nb, onB, TimeProvider.System, NullLogger<ChannelRoster>.Instance, redis);
        await rosterA.RefreshAsync();
        await rosterB.RefreshAsync();
        await rosterA.RefreshAsync();

        Assert.Equal(["bob"], onA.RemoteMembers("#osu"));
        Assert.Equal(["alice"], onB.RemoteMembers("#osu"));
        Assert.Equal(2, onA.CountOf(onA.Get("#osu")!));
    }

    [RedisFact]
    public async Task ASession_OnAnotherNode_GetsItsOwnPackets_NotTheAccountsOtherWindows()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable(RedisFactAttribute.EnvVar)!);
        async Task<(PlayerRegistry Registry, ClusterBus Bus)> Start(string id)
        {
            var leadership = new ClusterLeadership(new ClusterOptions { Enabled = true, NodeId = id }, TimeProvider.System,
                NullLogger<ClusterLeadership>.Instance, redis);
            var bus = new ClusterBus(leadership, NullLogger<ClusterBus>.Instance, redis);
            var registry = new PlayerRegistry { Bus = bus };
            registry.ListenToCluster();
            await bus.StartAsync(CancellationToken.None);
            return (registry, bus);
        }
        var a = await Start("session-a");
        var b = await Start("session-b");
        try
        {
            // A tournament client: two windows of one account on node b.
            var window1 = b.Registry.Add(Presence(42, "referee"));
            var window2 = b.Registry.Add(Presence(42, "referee"));
            Assert.StartsWith("session-b~", window1.Token, StringComparison.Ordinal);

            a.Registry.EnqueueToSession(window2.Token, [1, 2, 3]);

            for (var i = 0; i < 100 && !window2.HasQueued; i++)
                await Task.Delay(20);
            Assert.Equal([1, 2, 3], window2.DequeueAll());
            Assert.False(window1.HasQueued);
        }
        finally
        {
            await a.Bus.StopAsync(CancellationToken.None);
            await b.Bus.StopAsync(CancellationToken.None);
        }
    }

    [RedisFact]
    public async Task PerUserLimit_IsTheClustersNotEachNodes()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable(RedisFactAttribute.EnvVar)!);
        await redis.GetDatabase().KeyDeleteAsync("tomyum:limit:test-shots:7");
        // Two nodes, each with its own limiter: two uploads in the window in all, not two each.
        var nodeA = new PerUserLimit(2, TimeSpan.FromMinutes(1));
        var nodeB = new PerUserLimit(2, TimeSpan.FromMinutes(1));

        Assert.True(await nodeA.TryTakeAsync(7, "test-shots", redis));
        Assert.True(await nodeB.TryTakeAsync(7, "test-shots", redis));
        Assert.False(await nodeA.TryTakeAsync(7, "test-shots", redis));
        Assert.False(await nodeB.TryTakeAsync(7, "test-shots", redis));
        Assert.True(await nodeB.TryTakeAsync(8, "test-shots", redis));
        await redis.GetDatabase().KeyDeleteAsync(["tomyum:limit:test-shots:7", "tomyum:limit:test-shots:8"]);
    }
}

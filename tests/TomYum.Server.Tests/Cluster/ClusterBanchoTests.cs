using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using TomYum.Bancho;
using TomYum.Server.Bancho;
using TomYum.Server.Cluster;
using Xunit;

namespace TomYum.Server.Tests.Cluster;

/// <summary>Two nodes in one process, through a real Redis (TOMYUM_TEST_REDIS): slice 2 of docs/scaling.md.</summary>
[Collection(RedisFactAttribute.Collection)] // they share Redis keys: one at a time
public sealed class ClusterBanchoTests
{
    private sealed record Node(string Id, ClusterLeadership Leadership, ClusterBus Bus, OnlineDirectory Directory, ClusterNodes Nodes, PlayerRegistry Registry,
        ChannelRegistry Channels);

    private static async Task<Node> StartNodeAsync(string id, IConnectionMultiplexer redis)
    {
        var options = new ClusterOptions { Enabled = true, NodeId = id, InternalUrl = "http://" + id };
        var leadership = new ClusterLeadership(options, TimeProvider.System, NullLogger<ClusterLeadership>.Instance, redis);
        var bus = new ClusterBus(leadership, NullLogger<ClusterBus>.Instance, redis);
        var directory = new OnlineDirectory(leadership, NullLogger<OnlineDirectory>.Instance, redis);
        var nodes = new ClusterNodes(options, leadership, TimeProvider.System, NullLogger<ClusterNodes>.Instance, redis);
        var registry = new PlayerRegistry { Bus = bus, Directory = directory, Nodes = nodes };
        var channels = new ChannelRegistry { Bus = bus };
        await directory.ClearOwnAsync();
        registry.ListenToCluster();
        channels.ListenToCluster();
        await bus.StartAsync(CancellationToken.None);
        await nodes.ReportAsync();
        return new Node(id, leadership, bus, directory, nodes, registry, channels);
    }

    private static async Task StopAsync(params Node[] nodes)
    {
        foreach (var node in nodes)
        {
            foreach (var player in node.Registry.AllSessions)
                node.Registry.Remove(player.Token);
            await node.Bus.StopAsync(CancellationToken.None);
            await node.Nodes.StopAsync(CancellationToken.None);
        }
    }

    private static BanchoPresence Presence(int id, string name) => new() { UserId = id, Username = name };

    private static async Task<byte[]> ReceiveAsync(OnlinePlayer player)
    {
        for (var i = 0; i < 100; i++)
        {
            if (player.HasQueued)
                return player.DequeueAll();
            await Task.Delay(20);
        }
        return [];
    }

    [RedisFact]
    public async Task PlayersOnTwoNodes_SeeEachOther_AndGetEachOthersMessages()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable(RedisFactAttribute.EnvVar)!);
        var a = await StartNodeAsync("test-node-a", redis);
        var b = await StartNodeAsync("test-node-b", redis);
        try
        {
            var alice = a.Registry.Add(Presence(9001, "alice"));
            var bob = b.Registry.Add(Presence(9002, "bob"));
            Assert.StartsWith("test-node-a" + PlayerRegistry.TokenNodeSeparator, alice.Token);
            Assert.Equal("test-node-b", PlayerRegistry.NodeOfToken(bob.Token));

            // The directory: each node sees the other's player, not its own, as remote.
            Assert.Equal("test-node-b", await a.Directory.WhereAsync(9002));
            var remote = await a.Registry.RemoteOnlineAsync();
            Assert.Equal("bob", Assert.Single(remote, e => e.Presence.UserId == 9002).Presence.Username);
            Assert.DoesNotContain(remote, e => e.Presence.UserId == 9001);
            var asked = await b.Registry.RemoteAsync([9001, 9002, 12345]);
            Assert.Equal([9001], asked.Keys);

            // A broadcast from node a reaches bob on node b; the sender's exception holds there too.
            a.Registry.EnqueueToAll([1, 2, 3], exceptUserId: 9001);
            Assert.Equal([1, 2, 3], await ReceiveAsync(bob));
            Assert.False(alice.HasQueued);

            // A message for bob, sent from node a.
            Assert.False(a.Registry.EnqueueToUser(9002, [4, 5]));
            Assert.Equal([4, 5], await ReceiveAsync(bob));

            // An update about alice reaches bob, unless his filter says friends only.
            a.Registry.EnqueueAbout(alice, [6], exceptUserId: 9001);
            Assert.Equal([6], await ReceiveAsync(bob));
            bob.PresenceFilter = PresenceFilter.Friends;
            a.Registry.EnqueueAbout(alice, [7], exceptUserId: 9001);
            a.Registry.EnqueueToUser(9002, [8]); // sent after, so it arrives after: nothing came before it
            Assert.Equal([8], await ReceiveAsync(bob));

            // A restricted player's updates stay with them.
            bob.PresenceFilter = PresenceFilter.All;
            alice.IsRestricted = true;
            a.Registry.EnqueueAbout(alice, [9]);
            a.Registry.EnqueueToUser(9002, [10]);
            Assert.Equal([10], await ReceiveAsync(bob));
            Assert.True((await b.Registry.RemoteAsync([9001]))[9001].Restricted);

            // Leaving: off the directory.
            a.Registry.Remove(alice.Token);
            for (var i = 0; i < 50 && await b.Directory.WhereAsync(9001) is not null; i++)
                await Task.Delay(20);
            Assert.Null(await b.Directory.WhereAsync(9001));
        }
        finally
        {
            await StopAsync(a, b);
        }
    }

    [RedisFact]
    public async Task ChannelMessages_ReachMembersOnEveryNode_ButMatchChannelsStayHome()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable(RedisFactAttribute.EnvVar)!);
        var a = await StartNodeAsync("test-node-a", redis);
        var b = await StartNodeAsync("test-node-b", redis);
        try
        {
            var alice = a.Registry.Add(Presence(9001, "alice"));
            var bob = b.Registry.Add(Presence(9002, "bob"));
            var carol = b.Registry.Add(Presence(9003, "carol"));
            a.Channels.Get("#osu")!.Join(alice);
            b.Channels.Get("#osu")!.Join(bob);
            b.Channels.Get("#english")!.Join(carol);

            a.Channels.Broadcast(a.Channels.Get("#osu")!, [1, 2], exceptUserId: 9001);
            Assert.Equal([1, 2], await ReceiveAsync(bob));
            Assert.False(alice.HasQueued);

            // Not in #osu on any node: nothing for carol; a channel outside the registry (a match's) stays on its node.
            var matchChannel = new ChatChannel("#multiplayer", "", autoJoin: false);
            matchChannel.Join(alice);
            a.Channels.Broadcast(matchChannel, [3]);
            Assert.Equal([3], alice.DequeueAll());
            b.Registry.EnqueueToUser(9003, [4]);
            Assert.Equal([4], await ReceiveAsync(carol));
            await Task.Delay(100);
            Assert.False(bob.HasQueued);
        }
        finally
        {
            await StopAsync(a, b);
        }
    }

    [RedisFact]
    public async Task AQuestion_GetsItsAnswer_AndAGoneNodeTimesOut()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable(RedisFactAttribute.EnvVar)!);
        var a = await StartNodeAsync("test-node-a", redis);
        var b = await StartNodeAsync("test-node-b", redis);
        try
        {
            b.Bus.Answer("test.echo", q => Task.FromResult(q with { Text = "echo " + q.Text, Flag = true }));
            var answer = await a.Bus.AskAsync(new ClusterMessage("test.echo", Text: "hi"), "test-node-b", TimeSpan.FromSeconds(5));
            Assert.NotNull(answer);
            Assert.Equal("echo hi", answer!.Text);
            Assert.True(answer.Flag);

            Assert.Null(await a.Bus.AskAsync(new ClusterMessage("test.echo"), "test-node-gone", TimeSpan.FromMilliseconds(300)));
        }
        finally
        {
            await StopAsync(a, b);
        }
    }

    [Fact]
    public void TheReplaceRule_IsTheLoginsOwn()
    {
        var now = DateTimeOffset.UtcNow;
        var online = new OnlinePlayer("t", Presence(1, "p")) { Device = "machine-1", LastActivityUtc = now };
        Assert.False(BanchoLoginHandler.MayReplace(online, "machine-2", now));
        Assert.True(BanchoLoginHandler.MayReplace(online, "MACHINE-1", now));
        Assert.True(BanchoLoginHandler.MayReplace(online, "machine-2", now + BanchoLoginHandler.ActiveSessionWindow));
        online.ReconnectRequested = true;
        Assert.True(BanchoLoginHandler.MayReplace(online, "machine-2", now));
        var irc = new OnlinePlayer("u", Presence(2, "q")) { IsIrc = true, LastActivityUtc = now };
        Assert.True(BanchoLoginHandler.MayReplace(irc, "", now));
    }

    [Fact]
    public void WithoutTheCluster_TokensAreAsBefore()
    {
        var registry = new PlayerRegistry();
        var player = registry.Add(Presence(1, "p"));
        Assert.Null(PlayerRegistry.NodeOfToken(player.Token));
        Assert.False(registry.EnqueueToUser(2, [1]));
        Assert.True(registry.EnqueueToUser(1, [1]));
    }
}

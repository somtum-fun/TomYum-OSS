using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using TomYum.Server.Bancho;
using TomYum.Server.Cluster;
using Xunit;

namespace TomYum.Server.Tests.Cluster;

/// <summary>A server channel's !lock is kept in Redis, so a node that starts later is locked too.</summary>
[Collection(RedisFactAttribute.Collection)]
public sealed class ChannelLockClusterTests
{
    private static (ChannelRegistry Channels, PlayerRegistry Players) Node(string id, IConnectionMultiplexer redis)
    {
        var leadership = new ClusterLeadership(new ClusterOptions { Enabled = true, NodeId = id }, TimeProvider.System, NullLogger<ClusterLeadership>.Instance, redis);
        var bus = new ClusterBus(leadership, NullLogger<ClusterBus>.Instance, redis);
        return (new ChannelRegistry { Bus = bus }, new PlayerRegistry { Bus = bus });
    }

    [RedisFact]
    public async Task ANodeStartingLater_IsLockedToo_UntilUnlocked()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable(RedisFactAttribute.EnvVar)!);
        await redis.GetDatabase().KeyDeleteAsync(ChannelLocks.StoreKey);
        var (a, _) = Node("lock-a", redis);

        ChannelLocks.SetServerChannel(a, a.Get("#osu")!, locked: true);
        await redis.GetDatabase().PingAsync(); // the fire-and-forget write has gone through

        var (b, bPlayers) = Node("lock-b", redis);
        ChannelLocks.Listen(b, bPlayers);
        Assert.True(b.Get("#osu")!.Locked);
        Assert.False(b.Get("#english")!.Locked);

        ChannelLocks.SetServerChannel(a, a.Get("#osu")!, locked: false);
        await redis.GetDatabase().PingAsync();
        var (c, cPlayers) = Node("lock-c", redis);
        ChannelLocks.Listen(c, cPlayers);
        Assert.False(c.Get("#osu")!.Locked);
    }
}

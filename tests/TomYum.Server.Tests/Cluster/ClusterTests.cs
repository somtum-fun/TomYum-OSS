using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using TomYum.Server.Cluster;
using Xunit;

namespace TomYum.Server.Tests.Cluster;

/// <summary>Needs Redis in <c>TOMYUM_TEST_REDIS</c> (e.g. <c>127.0.0.1:6379</c>); skipped otherwise.</summary>
public sealed class RedisFactAttribute : FactAttribute
{
    public const string EnvVar = "TOMYUM_TEST_REDIS";

    /// <summary>The test collection of everything that uses these Redis keys.</summary>
    public const string Collection = "cluster-redis";

    public RedisFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvVar)))
            Skip = $"Set {EnvVar} to a throwaway Redis (host:port) to run the cluster tests against Redis.";
    }
}

[Collection(RedisFactAttribute.Collection)] // they share Redis keys: one at a time
public sealed class ClusterTests
{
    private sealed class FakeJob : IHostedService
    {
        public int Starts { get; private set; }

        public int Stops { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Starts++;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Stops++;
            return Task.CompletedTask;
        }
    }

    private static ClusterLeadership Leadership(string node, IConnectionMultiplexer? redis) =>
        new(new ClusterOptions { Enabled = redis is not null, NodeId = node }, TimeProvider.System,
            NullLogger<ClusterLeadership>.Instance, redis);

    [Fact]
    public async Task WithoutTheCluster_ThisNodeAlwaysLeads()
    {
        var leadership = Leadership("a", null);
        Assert.False(leadership.Clustered);
        Assert.True(leadership.IsLeader);
        Assert.True(await leadership.TickAsync());
    }

    private sealed class SlowStartingJob : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            Thread.Sleep(1500); // a job that does its work before it first awaits (the storage backfill did)
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task ALeaderJob_NeverHoldsUpTheServersStart()
    {
        using var wrapper = new LeaderOnlyHostedService(new SlowStartingJob(), Leadership("a", null), NullLogger<LeaderOnlyHostedService>.Instance);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await wrapper.StartAsync(CancellationToken.None);
        Assert.True(watch.ElapsedMilliseconds < 500, $"the host waited {watch.ElapsedMilliseconds} ms for a leader job");
        await wrapper.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task WithoutTheCluster_LeaderJobsRunAndStopWithTheHost()
    {
        var job = new FakeJob();
        using var wrapper = new LeaderOnlyHostedService(job, Leadership("a", null), NullLogger<LeaderOnlyHostedService>.Instance);
        await wrapper.StartAsync(CancellationToken.None);
        for (var i = 0; i < 50 && !wrapper.Running; i++)
            await Task.Delay(20);
        Assert.True(wrapper.Running);
        Assert.Equal(1, job.Starts);

        await wrapper.StopAsync(CancellationToken.None);
        Assert.False(wrapper.Running);
        Assert.Equal(1, job.Stops);
    }

    [Fact]
    public async Task WithoutTheCluster_TheNodeListIsThisNode()
    {
        var leadership = Leadership("solo", null);
        var nodes = new ClusterNodes(new ClusterOptions { NodeId = "solo" }, leadership, TimeProvider.System, NullLogger<ClusterNodes>.Instance);
        nodes.SetCounter("online.stable", 7);
        var all = await nodes.AllAsync();
        Assert.Equal("solo", Assert.Single(all).Id);
        Assert.Equal(7, await nodes.SumAsync("online.stable"));
    }

    [RedisFact]
    public async Task OneNodeLeads_AndAnotherTakesOverWhenItStops()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable(RedisFactAttribute.EnvVar)!);
        await redis.GetDatabase().KeyDeleteAsync(ClusterLeadership.LockKey);
        var a = Leadership("test-a", redis);
        var b = Leadership("test-b", redis);

        Assert.True(await a.TickAsync());
        Assert.False(await b.TickAsync());
        Assert.True(await a.TickAsync()); // renewing keeps it

        await a.StartAsync(CancellationToken.None);
        await a.StopAsync(CancellationToken.None); // hands the lock over
        Assert.False(a.IsLeader);
        Assert.True(await b.TickAsync());

        await b.StopAsync(CancellationToken.None);
        Assert.False(await redis.GetDatabase().KeyExistsAsync(ClusterLeadership.LockKey));
    }

    [RedisFact]
    public async Task NodesReportThemselves_AndCountersAddUp()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable(RedisFactAttribute.EnvVar)!);
        var db = redis.GetDatabase();
        await db.KeyDeleteAsync([ClusterNodes.SetKey, ClusterNodes.NodeKey("test-a"), ClusterNodes.NodeKey("test-b"), ClusterNodes.NodeKey("test-gone")]);
        var la = Leadership("test-a", redis);
        var lb = Leadership("test-b", redis);
        var a = new ClusterNodes(new ClusterOptions { Enabled = true, NodeId = "test-a" }, la, TimeProvider.System, NullLogger<ClusterNodes>.Instance, redis);
        var b = new ClusterNodes(new ClusterOptions { Enabled = true, NodeId = "test-b" }, lb, TimeProvider.System, NullLogger<ClusterNodes>.Instance, redis);
        a.SetCounter("online.stable", 3);
        b.SetCounter("online.stable", 4);
        await a.ReportAsync();
        await b.ReportAsync();
        await db.SetAddAsync(ClusterNodes.SetKey, "test-gone"); // listed, but its report expired

        var all = await a.AllAsync();
        Assert.Equal(["test-a", "test-b"], all.Select(n => n.Id).Order(StringComparer.Ordinal));
        Assert.Equal(7, await a.SumAsync("online.stable"));
        Assert.False(await db.SetContainsAsync(ClusterNodes.SetKey, "test-gone"));

        a.SetCounter("online.stable", 10); // its own value is always current
        Assert.Equal(14, await a.SumAsync("online.stable"));

        await b.StopAsync(CancellationToken.None);
        Assert.Equal(["test-a"], (await a.AllAsync()).Select(n => n.Id));
        await db.KeyDeleteAsync([ClusterNodes.SetKey, ClusterNodes.NodeKey("test-a")]);
    }

    [RedisFact]
    public async Task WithTheCluster_LeaderJobsStartOnceThisNodeLeads()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable(RedisFactAttribute.EnvVar)!);
        await redis.GetDatabase().KeyDeleteAsync(ClusterLeadership.LockKey);
        var leadership = Leadership("test-jobs", redis);
        var job = new FakeJob();
        using var wrapper = new LeaderOnlyHostedService(job, leadership, NullLogger<LeaderOnlyHostedService>.Instance);
        await leadership.StartAsync(CancellationToken.None);
        await wrapper.StartAsync(CancellationToken.None);
        for (var i = 0; i < 100 && !wrapper.Running; i++)
            await Task.Delay(100);
        Assert.True(leadership.IsLeader);
        Assert.True(wrapper.Running);
        Assert.Equal(1, job.Starts);
        await wrapper.StopAsync(CancellationToken.None);
        await leadership.StopAsync(CancellationToken.None);
        Assert.Equal(1, job.Stops);
    }

    private sealed class OtherJob : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public void EveryLeaderJobIsRegistered()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, Leadership("a", null));
        Microsoft.Extensions.DependencyInjection.LoggingServiceCollectionExtensions.AddLogging(services);
        services.AddLeaderHostedService<FakeJob>();
        services.AddLeaderHostedService<OtherJob>();
        using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var jobs = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetServices<IHostedService>(provider)
            .Cast<LeaderOnlyHostedService>().Select(j => j.Inner.GetType()).ToArray();
        Assert.Equal([typeof(FakeJob), typeof(OtherJob)], jobs);
    }
}

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using TomYum.Server.Beatmaps;
using TomYum.Server.Cluster;
using TomYum.Storage;
using Xunit;

namespace TomYum.Server.Tests.Cluster;

/// <summary>Staff-uploaded images reaching every node (docs/scaling.md).</summary>
[Collection(RedisFactAttribute.Collection)]
public sealed class AssetSyncTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tomyum-assets-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private (AssetSync Sync, SharedFiles Shared, string Root) Node(string id, IConnectionMultiplexer redis, HttpClient http)
    {
        var options = new StorageOptions();
        options.Providers["store"] = new StorageProviderOptions { Kind = StorageProviderKind.Local, Bucket = Path.Combine(_root, "store") };
        options.DefaultProviders.Add("store");
        var shared = new SharedFiles(NullLogger<SharedFiles>.Instance, TimeProvider.System, new StorageRouter(options, http));
        var root = Path.Combine(_root, id);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Assets:CachePath"] = root }).Build();
        var store = new AssetStore(configuration, null!);
        var leadership = new ClusterLeadership(new ClusterOptions { Enabled = true, NodeId = id }, TimeProvider.System,
            NullLogger<ClusterLeadership>.Instance, redis);
        return (new AssetSync(shared, store, leadership, TimeProvider.System, NullLogger<AssetSync>.Instance, redis), shared, root);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 150 && !done(); i++)
            await Task.Delay(20);
    }

    [RedisFact]
    public async Task ABadgeSavedOnOneNode_AppearsOnTheOther_AndGoesWhenDeleted()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable(RedisFactAttribute.EnvVar)!);
        await redis.GetDatabase().KeyDeleteAsync(AssetSync.ManifestKey);
        using var http = new HttpClient();
        var a = Node("asset-a", redis, http);
        var b = Node("asset-b", redis, http);
        await a.Shared.StartAsync(CancellationToken.None);
        try
        {
            // B had a badge before the cluster: added at start, and A gets it.
            var old = Path.Combine(b.Root, "profile-badges", "old.png");
            Directory.CreateDirectory(Path.GetDirectoryName(old)!);
            await File.WriteAllBytesAsync(old, [9, 9]);
            await b.Shared.StartAsync(CancellationToken.None);
            await b.Sync.SeedAsync();

            // A saves a new one.
            var badge = Path.Combine(a.Root, "profile-badges", "new.png");
            Directory.CreateDirectory(Path.GetDirectoryName(badge)!);
            await File.WriteAllBytesAsync(badge, [1, 2, 3]);
            a.Sync.Changed("profile-badges/new.png");
            await Until(() => File.Exists(Path.Combine(_root, "store", "assets", "profile-badges", "new.png"))
                && File.Exists(Path.Combine(_root, "store", "assets", "profile-badges", "old.png")));
            await Until(() => redis.GetDatabase().HashExists(AssetSync.ManifestKey, "profile-badges/new.png"));

            await b.Sync.PullAsync();
            await a.Sync.PullAsync();
            Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(Path.Combine(b.Root, "profile-badges", "new.png")));
            Assert.Equal([9, 9], await File.ReadAllBytesAsync(Path.Combine(a.Root, "profile-badges", "old.png")));

            // A deletes it: B's goes too.
            File.Delete(badge);
            a.Sync.Removed("profile-badges/new.png");
            await Until(() => redis.GetDatabase().HashGet(AssetSync.ManifestKey, "profile-badges/new.png") == "-");
            await b.Sync.PullAsync();
            Assert.False(File.Exists(Path.Combine(b.Root, "profile-badges", "new.png")));
        }
        finally
        {
            await a.Shared.StopAsync(CancellationToken.None);
            await b.Shared.StopAsync(CancellationToken.None);
            await redis.GetDatabase().KeyDeleteAsync(AssetSync.ManifestKey);
        }
    }
}

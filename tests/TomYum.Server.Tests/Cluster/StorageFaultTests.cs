using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using TomYum.Server.Cluster;
using TomYum.Storage;
using Xunit;

namespace TomYum.Server.Tests.Cluster;

/// <summary>A slow or failing store (or Redis) never ends a background loop, and never throws into a request.</summary>
public sealed class StorageFaultTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tomyum-storage-fault-" + Guid.NewGuid().ToString("N"));

    public StorageFaultTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private string File(string name, byte[] bytes)
    {
        var path = Path.Combine(_root, name);
        System.IO.File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public async Task AnUploadThatHangs_IsGivenUp_AndTheNextUploadStillGoes()
    {
        var store = new FakeStore { HangOn = "replays/1.osr" };
        var log = new ListLogger<SharedFiles>();
        var files = new SharedFiles(log, TimeProvider.System, new FakeRouter(store)) { UploadDeadline = TimeSpan.FromMilliseconds(200) };
        await files.StartAsync(CancellationToken.None);
        try
        {
            files.Uploaded(AssetType.Replay, "replays/1.osr", File("1.osr", [1]));
            files.Uploaded(AssetType.Replay, "replays/2.osr", File("2.osr", [2]));
            for (var i = 0; i < 250 && !store.Objects.ContainsKey("replays/2.osr"); i++)
                await Task.Delay(20);

            Assert.True(store.Objects.ContainsKey("replays/2.osr"));
            Assert.False(files.ExecuteTask!.IsCompleted); // the worker is still there
            Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("replays/1.osr", StringComparison.Ordinal));
        }
        finally
        {
            await files.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task StoppingDuringAnUpload_EndsQuietly()
    {
        var store = new FakeStore { HangOn = "replays/1.osr" };
        var log = new ListLogger<SharedFiles>();
        var files = new SharedFiles(log, TimeProvider.System, new FakeRouter(store));
        await files.StartAsync(CancellationToken.None);
        files.Uploaded(AssetType.Replay, "replays/1.osr", File("1.osr", [1]));
        for (var i = 0; i < 250 && !store.Hanging; i++)
            await Task.Delay(20);
        Assert.True(store.Hanging);

        await files.StopAsync(CancellationToken.None);

        Assert.True(files.ExecuteTask!.IsCompleted);
        Assert.DoesNotContain(log.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task ReadsFromAStoreThatHangs_AnswerNotHere_WithinTheDeadline()
    {
        var store = new FakeStore { HangReads = true };
        var files = new SharedFiles(NullLogger<SharedFiles>.Instance, TimeProvider.System, new FakeRouter(store)) { ReadDeadline = TimeSpan.FromMilliseconds(200) };
        var missing = Path.Combine(_root, "nowhere", "3.osr");

        var started = DateTime.UtcNow;
        Assert.False(files.Exists(AssetType.Replay, "replays/3.osr", missing));
        Assert.False(files.Fetch(AssetType.Replay, "replays/3.osr", missing));
        Assert.False(await files.FetchAsync(AssetType.Replay, "replays/3.osr", missing));
        Assert.Empty(await files.ExistingAsync(AssetType.Replay, [("replays/3.osr", missing)]));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        Assert.False(System.IO.File.Exists(missing));
        Assert.Empty(Directory.Exists(Path.GetDirectoryName(missing)!) ? Directory.GetFiles(Path.GetDirectoryName(missing)!) : []); // no .part left

        // Not remembered as missing: once the store answers again, the file is found.
        store.HangReads = false;
        store.Objects["replays/3.osr"] = [3];
        Assert.True(files.Exists(AssetType.Replay, "replays/3.osr", missing));
    }

    [Fact]
    public async Task ARedisTimeout_InTheLeaderTick_KeepsTheLoopGoing()
    {
        var redis = DispatchProxy.Create<IConnectionMultiplexer, TimingOutRedis>();
        var leadership = new ClusterLeadership(new ClusterOptions { Enabled = true, NodeId = "fault-test" }, TimeProvider.System,
            NullLogger<ClusterLeadership>.Instance, redis);

        Assert.False(await leadership.TickAsync()); // answered, not thrown
        await leadership.StartAsync(CancellationToken.None);
        await Task.Delay(200);
        Assert.False(leadership.ExecuteTask!.IsCompleted);
        await leadership.StopAsync(CancellationToken.None);
    }

    /// <summary>A Redis whose every command times out the way StackExchange.Redis does (<see cref="RedisTimeoutException"/>).</summary>
    public class TimingOutRedis : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IConnectionMultiplexer.GetDatabase)
                ? DispatchProxy.Create<IDatabase, TimingOutDatabase>()
                : throw new RedisTimeoutException(CommandFlags.None, "Timeout performing PING", CommandStatus.Sent);
    }

    public class TimingOutDatabase : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new RedisTimeoutException(CommandFlags.None, "Timeout performing SET (5000ms)", CommandStatus.Sent);
    }

    private sealed class FakeRouter(IStorageProvider store) : IStorageRouter
    {
        public IStorageProvider? ResolveRead(AssetType assetType) => store;

        public IReadOnlyList<IStorageProvider> ResolveWrite(AssetType assetType) => [store];
    }

    /// <summary>An in-memory store that can hang (until cancelled) on one key's upload, or on every read.</summary>
    private sealed class FakeStore : IStorageProvider
    {
        public ConcurrentDictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);

        public string? HangOn { get; init; }

        public volatile bool HangReads;

        public volatile bool Hanging;

        public string Name => "fake";

        public async Task<StorageObject?> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            await HangIfAsync(HangReads, cancellationToken);
            return Objects.TryGetValue(key, out var bytes) ? new StorageObject(new MemoryStream(bytes), "application/octet-stream", bytes.Length, null) : null;
        }

        public async Task PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken = default)
        {
            await HangIfAsync(key == HangOn, cancellationToken);
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy, cancellationToken);
            Objects[key] = copy.ToArray();
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            Objects.TryRemove(key, out _);
            return Task.CompletedTask;
        }

        public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
        {
            await HangIfAsync(HangReads, cancellationToken);
            return Objects.ContainsKey(key);
        }

        public Task<Uri?> GetPresignedUrlAsync(string key, TimeSpan expiry, CancellationToken cancellationToken = default) => Task.FromResult<Uri?>(null);

        private async Task HangIfAsync(bool hang, CancellationToken cancellationToken)
        {
            if (!hang)
                return;
            Hanging = true;
            await Task.Delay(Timeout.Infinite, cancellationToken); // like a store that never answers: only the deadline ends it
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception)));
    }
}

using Microsoft.Extensions.Logging.Abstractions;
using TomYum.Storage;
using Xunit;

namespace TomYum.Server.Tests.Storage;

public sealed class SharedFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tomyum-shared-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private SharedFiles Node(HttpClient http)
    {
        var options = new StorageOptions();
        options.Providers["store"] = new StorageProviderOptions { Kind = StorageProviderKind.Local, Bucket = Path.Combine(_root, "store") };
        options.DefaultProviders.Add("store");
        return new SharedFiles(NullLogger<SharedFiles>.Instance, TimeProvider.System, new StorageRouter(options, http));
    }

    [Fact]
    public async Task AReplayWrittenOnOneServer_IsSeenAndFetchedOnAnother()
    {
        using var http = new HttpClient();
        var a = Node(http);
        var b = Node(http);
        await a.StartAsync(CancellationToken.None);
        try
        {
            var onA = Path.Combine(_root, "a", "replays", "42.osr");
            var onB = Path.Combine(_root, "b", "replays", "42.osr");
            Directory.CreateDirectory(Path.GetDirectoryName(onA)!);
            await File.WriteAllBytesAsync(onA, [1, 2, 3]);

            Assert.False(b.Exists(AssetType.Replay, "replays/42.osr", onB)); // not uploaded yet (and that miss is remembered)
            a.Uploaded(AssetType.Replay, "replays/42.osr", onA);
            for (var i = 0; i < 250 && !File.Exists(Path.Combine(_root, "store", "replays", "42.osr")); i++)
                await Task.Delay(20);

            var c = Node(http); // a node that hasn't asked before
            Assert.True(c.Exists(AssetType.Replay, "replays/42.osr", onB));
            Assert.False(File.Exists(onB)); // asking doesn't download
            Assert.True(await c.FetchAsync(AssetType.Replay, "replays/42.osr", onB));
            Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(onB));

            // Deleted and written again: the new file stays (deletes and uploads keep their order).
            await a.DeletedAsync(AssetType.Replay, "replays/42.osr");
            await File.WriteAllBytesAsync(onA, [4, 5]);
            a.Uploaded(AssetType.Replay, "replays/42.osr", onA);
            await a.DeletedAsync(AssetType.Replay, "replays/42.osr");
            // The store is briefly empty after the first delete, before the upload and the last delete run: wait for
            // the end state (gone), asked of a fresh node each time, rather than the first moment it's missing.
            var gone = false;
            for (var i = 0; i < 250 && !gone; i++)
            {
                gone = !Node(http).Exists(AssetType.Replay, "replays/42.osr", Path.Combine(_root, "d", "42.osr"));
                if (!gone)
                    await Task.Delay(20);
            }
            Assert.True(gone);
            await File.WriteAllBytesAsync(onA, [6]);
            a.Uploaded(AssetType.Replay, "replays/42.osr", onA);
            // The end state: the last write, whatever the earlier queued upload and delete did on the way.
            var stored = Path.Combine(_root, "store", "replays", "42.osr");
            byte[]? last = null;
            for (var i = 0; i < 250 && last is not [6]; i++)
            {
                try
                {
                    last = File.Exists(stored) ? await File.ReadAllBytesAsync(stored) : null;
                }
                catch (IOException)
                {
                    last = null; // being written
                }
                if (last is not [6])
                    await Task.Delay(20);
            }
            Assert.Equal([6], last);
        }
        finally
        {
            await a.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void WithoutStorage_OnlyTheServersOwnFilesCount()
    {
        var files = new SharedFiles(NullLogger<SharedFiles>.Instance, TimeProvider.System);
        Assert.False(files.Enabled(AssetType.Replay));
        Assert.False(files.Exists(AssetType.Replay, "replays/1.osr", Path.Combine(_root, "none.osr")));
        files.Uploaded(AssetType.Replay, "replays/1.osr", Path.Combine(_root, "none.osr")); // nothing to do
    }
}

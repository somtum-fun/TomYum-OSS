using System.Security.Cryptography;
using StackExchange.Redis;
using TomYum.Server.Beatmaps;
using TomYum.Storage;

namespace TomYum.Server.Cluster;

/// <summary>
/// The images staff upload (profile badges, tournament banners, medal icons: <see cref="AssetStore"/>) on every node
/// (docs/scaling.md). They're files each node serves from its own folder, so the cluster keeps a manifest in Redis
/// (<c>tomyum:assets</c>: path to a hash of the file, or <c>-</c> once deleted) and the files in the object store. A node
/// that saves, renames or deletes one says so here; every node looks at the manifest every <see cref="Every"/> and
/// fetches or deletes what differs. At start a node adds the files it has that the manifest doesn't know yet. Off
/// unless clustered with object storage.
/// </summary>
public sealed class AssetSync : BackgroundService
{
    /// <summary>The manifest.</summary>
    public const string ManifestKey = "tomyum:assets";

    /// <summary>How often each node compares its folder with the manifest.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(15);

    private const string Deleted = "-";

    private readonly SharedFiles _shared;
    private readonly AssetStore _store;
    private readonly ClusterLeadership _leadership;
    private readonly IConnectionMultiplexer? _redis;
    private readonly TimeProvider _time;
    private readonly ILogger<AssetSync> _logger;
    private readonly Dictionary<string, (long Length, DateTime Written, string Hash)> _hashes = new(StringComparer.Ordinal);
    private readonly Lock _hashGate = new();

    /// <summary>The asset sync for this node.</summary>
    public AssetSync(SharedFiles shared, AssetStore store, ClusterLeadership leadership, TimeProvider time, ILogger<AssetSync> logger,
        IConnectionMultiplexer? redis = null)
    {
        _shared = shared;
        _store = store;
        _leadership = leadership;
        _time = time;
        _logger = logger;
        _redis = redis;
    }

    /// <summary>The node's instance, for <see cref="AssetStore"/> (null when it isn't clustered with storage).</summary>
    public static AssetSync? Current { get; set; }

    /// <summary>Whether assets are shared at all.</summary>
    public bool Enabled => _leadership.Clustered && _redis is not null && _shared.Enabled(AssetType.SiteAsset);

    /// <summary>The store's key for <paramref name="relative"/>.</summary>
    public static string Key(string relative) => "assets/" + relative;

    /// <summary><paramref name="relative"/> was written here: stored, and every node fetches it.</summary>
    public void Changed(string relative)
    {
        if (!Enabled)
            return;
        var file = _store.FullPathOf(relative);
        if (HashOf(file) is not { } hash)
            return;
        _shared.Uploaded(AssetType.SiteAsset, Key(relative), file);
        Fire(db => db.HashSetAsync(ManifestKey, relative, hash));
    }

    /// <summary><paramref name="relative"/> was deleted here (or renamed away): every node deletes it.</summary>
    public void Removed(string relative)
    {
        if (!Enabled)
            return;
        _ = _shared.DeletedAsync(AssetType.SiteAsset, Key(relative));
        Fire(db => db.HashSetAsync(ManifestKey, relative, Deleted));
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled)
            return;
        Current = this;
        try
        {
            await SeedAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Assets: couldn't add this node's images to the cluster's list.");
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PullAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Assets: couldn't bring this node's images up to date.");
            }
            try
            {
                await Task.Delay(Every, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    // The images here the manifest doesn't know (a server that had them before it joined a cluster): added and stored.
    internal async Task SeedAsync()
    {
        var db = _redis!.GetDatabase();
        foreach (var relative in LocalFiles())
        {
            if (HashOf(_store.FullPathOf(relative)) is not { } hash)
                continue;
            if (await db.HashSetAsync(ManifestKey, relative, hash, When.NotExists).ConfigureAwait(false))
                _shared.Uploaded(AssetType.SiteAsset, Key(relative), _store.FullPathOf(relative));
        }
    }

    /// <summary>Fetches what changed elsewhere and deletes what was deleted; how many files changed here.</summary>
    internal async Task<int> PullAsync(CancellationToken cancellationToken = default)
    {
        var changed = 0;
        foreach (var entry in await _redis!.GetDatabase().HashGetAllAsync(ManifestKey).ConfigureAwait(false))
        {
            var relative = entry.Name.ToString();
            var stamp = entry.Value.ToString();
            if (!AssetStore.IsManagedPath(relative))
                continue;
            var file = _store.FullPathOf(relative);
            if (stamp == Deleted)
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                    changed++;
                }
                continue;
            }
            if (HashOf(file) == stamp)
                continue;
            // Fetched beside it, then moved over it: the folder never has half a file.
            var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            if (await _shared.FetchAsync(AssetType.SiteAsset, Key(relative), temporary, cancellationToken).ConfigureAwait(false))
            {
                File.Move(temporary, file, overwrite: true);
                changed++;
            }
        }
        if (changed > 0)
            _logger.LogInformation("Assets: {Count} image(s) brought up to date from the cluster.", changed);
        return changed;
    }

    private IEnumerable<string> LocalFiles()
    {
        foreach (var root in AssetStore.Roots)
        {
            var folder = _store.FullPathOf(root);
            if (!Directory.Exists(folder))
                continue;
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".tmp", StringComparison.Ordinal) || file.EndsWith(".part", StringComparison.Ordinal))
                    continue;
                var relative = Path.GetRelativePath(_store.RootDirectory, file).Replace('\\', '/');
                if (AssetStore.IsManagedPath(relative))
                    yield return relative;
            }
        }
    }

    // A file's hash, remembered while its size and time stay the same; null when it isn't there.
    private string? HashOf(string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists)
            return null;
        lock (_hashGate)
        {
            if (_hashes.TryGetValue(file, out var known) && known.Length == info.Length && known.Written == info.LastWriteTimeUtc)
                return known.Hash;
        }
        using var stream = info.OpenRead();
        var hash = Convert.ToHexString(SHA256.HashData(stream))[..32].ToLowerInvariant();
        lock (_hashGate)
            _hashes[file] = (info.Length, info.LastWriteTimeUtc, hash);
        return hash;
    }

    private void Fire(Func<IDatabase, Task> write) =>
        _ = Task.Run(async () =>
        {
            try
            {
                await write(_redis!.GetDatabase()).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                _logger.LogWarning(ex, "Assets: couldn't update the cluster's list.");
            }
        });
}

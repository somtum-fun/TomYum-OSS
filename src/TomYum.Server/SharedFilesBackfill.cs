using StackExchange.Redis;
using TomYum.Storage;

namespace TomYum.Server;

/// <summary>
/// When object storage is turned on for a server that already has files (docs/object-storage.md): the replays,
/// screenshots and custom beatmap files on disk that the store doesn't have yet are uploaded, once (a Redis marker,
/// <c>tomyum:storage:backfilled</c>, naming the stores, keeps later starts from checking every file again). Files
/// written after that are uploaded as they're written (<see cref="SharedFiles"/>).
/// </summary>
public sealed class SharedFilesBackfill : BackgroundService
{
    /// <summary>Set once every file was looked at.</summary>
    public const string DoneKey = "tomyum:storage:backfilled";

    private readonly SharedFiles _shared;
    private readonly IStorageRouter? _router;
    private readonly IConfiguration _configuration;
    private readonly ILogger<SharedFilesBackfill> _logger;
    private readonly IConnectionMultiplexer? _redis;

    /// <summary>The backfill.</summary>
    public SharedFilesBackfill(SharedFiles shared, IConfiguration configuration, ILogger<SharedFilesBackfill> logger,
        IStorageRouter? router = null, IConnectionMultiplexer? redis = null)
    {
        _shared = shared;
        _configuration = configuration;
        _logger = logger;
        _router = router;
        _redis = redis;
    }

    /// <summary>The folders and the store's key for each file in them.</summary>
    private IEnumerable<(AssetType Type, string Folder, Func<string, string> Key)> Folders()
    {
        yield return (AssetType.Replay, Path.GetFullPath(TomYum.Server.Beatmaps.ReplayFiles.Directory(_configuration)),
            relative => "replays/" + relative);
        yield return (AssetType.Screenshot, Path.GetFullPath(_configuration["Screenshots:Path"] is { Length: > 0 } ss ? ss : "data/screenshots"),
            relative => "screenshots/" + relative);
        var custom = Path.GetFullPath(_configuration[TomYum.Server.Beatmaps.CustomBeatmapStore.PathKey] ?? TomYum.Server.Beatmaps.CustomBeatmapStore.DefaultPath);
        yield return (AssetType.BeatmapSet, Path.Combine(custom, "osz"), relative => "custom/osz/" + relative);
        yield return (AssetType.BeatmapMedia, Path.Combine(custom, "bg"), relative => "custom/bg/" + relative);
        yield return (AssetType.BeatmapMedia, Path.Combine(custom, "preview"), relative => "custom/preview/" + relative);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_router is null)
            return;
        // The stores themselves (kind, endpoint, bucket), so another bucket under the same provider name is filled too.
        var marker = string.Join(',', Enum.GetValues<AssetType>().Select(_router.StoreId));
        try
        {
            if (_redis is not null && await _redis.GetDatabase().StringGetAsync(DoneKey).ConfigureAwait(false) == marker)
                return;
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            // Then it looks again; nothing is uploaded twice (each file is asked about first).
        }

        int seen = 0, queued = 0;
        foreach (var (type, folder, key) in Folders())
        {
            if (!_shared.Enabled(type) || !Directory.Exists(folder))
                continue;
            foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                stoppingToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                if (name.EndsWith(".tmp", StringComparison.Ordinal) || name.EndsWith(".part", StringComparison.Ordinal))
                    continue;
                seen++;
                if (seen % 5000 == 0)
                    _logger.LogInformation("Storage backfill: {Seen} file(s) looked at so far, {Queued} to upload.", seen, queued);
                var storeKey = key(Path.GetRelativePath(folder, path).Replace('\\', '/'));
                var stored = _router.ResolveRead(type)!;
                try
                {
                    if (await stored.ExistsAsync(storeKey, stoppingToken).ConfigureAwait(false))
                        continue;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !stoppingToken.IsCancellationRequested))
                {
                    _logger.LogWarning(ex, "Storage backfill: the store can't be asked; trying at the next start.");
                    return;
                }
                _shared.Uploaded(type, storeKey, path);
                queued++;
            }
        }

        _logger.LogInformation("Storage backfill: {Seen} file(s) here, {Queued} uploaded (the rest were stored already).", seen, queued);
        try
        {
            if (_redis is not null)
                await _redis.GetDatabase().StringSetAsync(DoneKey, marker).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            // Then it looks again next time.
        }
    }
}

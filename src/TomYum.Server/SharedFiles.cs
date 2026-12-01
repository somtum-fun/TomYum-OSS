using System.Collections.Concurrent;
using System.Threading.Channels;
using TomYum.Storage;

namespace TomYum.Server;

/// <summary>
/// Replays, screenshots and custom beatmap files in object storage (docs/object-storage.md): the server keeps them in its
/// own folders as before, and an object store (<see cref="IStorageRouter"/>: AWS S3, Cloudflare R2, MinIO, Azure Blob, ...)
/// holds them too. A file written here is uploaded in the background (<see cref="Uploaded"/>); a file the server's folders
/// don't have (a new machine, a cleaned disk) is fetched once when something opens it (<see cref="Fetch"/>); whether one
/// exists in the store is asked once and remembered (<see cref="Exists"/>). Without storage configured, everything is
/// the server's folders, as before.
/// </summary>
public sealed class SharedFiles : BackgroundService
{
    private static readonly TimeSpan MissKept = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan[] Retries = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];

    private readonly IStorageRouter? _router;
    private readonly ILogger<SharedFiles> _logger;
    private readonly TimeProvider _time;
    // Uploads and deletes, in the order they happened (a file deleted and written again ends up written).
    private readonly Channel<(AssetType Type, string Key, string? Path, int Attempt)> _uploads =
        Channel.CreateUnbounded<(AssetType, string, string?, int)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<string, DateTimeOffset> _known = new(StringComparer.Ordinal);
    private long _lastReadWarning;

    /// <summary>How long asking the store about a file (or for its first bytes) may take before it counts as "not there".</summary>
    internal TimeSpan ReadDeadline { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long copying a fetched file down may take.</summary>
    internal TimeSpan CopyDeadline { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How long one upload or delete may take before it's retried later.</summary>
    internal TimeSpan UploadDeadline { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>The server's shared files; <paramref name="router"/> null: none shared.</summary>
    public SharedFiles(ILogger<SharedFiles> logger, TimeProvider time, IStorageRouter? router = null)
    {
        _logger = logger;
        _time = time;
        _router = router;
    }

    /// <summary>The server's instance, for the static helpers (<c>ReplayFiles</c>) that predate it; null in tests.</summary>
    public static SharedFiles? Current { get; set; }

    /// <summary>Whether <paramref name="type"/> is kept in an object store.</summary>
    public bool Enabled(AssetType type) => _router?.ResolveRead(type) is not null;

    /// <summary>Which store <paramref name="type"/> is read from (<see cref="IStorageRouter.StoreId"/>); "-" when none.</summary>
    public string StoreId(AssetType type) => _router?.StoreId(type) ?? "-";

    /// <summary>A file was written here: upload it (in the background, retried).</summary>
    public void Uploaded(AssetType type, string key, string path)
    {
        if (!Enabled(type))
            return;
        _known[Id(type, key)] = DateTimeOffset.MaxValue;
        _uploads.Writer.TryWrite((type, key, path, 0));
    }

    /// <summary>A file was deleted here: delete it everywhere (in order with uploads, in the background).</summary>
    public Task DeletedAsync(AssetType type, string key, CancellationToken cancellationToken = default)
    {
        if (Enabled(type))
        {
            _known.TryRemove(Id(type, key), out _);
            _uploads.Writer.TryWrite((type, key, null, 0));
        }
        return Task.CompletedTask;
    }

    /// <summary>Whether the file is here, or in the store (asked once, then remembered: a miss for a minute).</summary>
    public bool Exists(AssetType type, string key, string path)
    {
        if (File.Exists(path))
            return true;
        if (!Enabled(type))
            return false;
        var id = Id(type, key);
        if (_known.TryGetValue(id, out var until) && (until == DateTimeOffset.MaxValue || until > _time.GetUtcNow()))
            return until == DateTimeOffset.MaxValue;
        // Asked synchronously (older callers), but never for longer than the read deadline.
        using var deadline = new CancellationTokenSource(ReadDeadline);
        try
        {
            var found = _router!.ResolveRead(type)!.ExistsAsync(key, deadline.Token).GetAwaiter().GetResult();
            Remember(id, found);
            return found;
        }
        catch (Exception ex) when (IsStoreFault(ex, CancellationToken.None))
        {
            ReadFailed(ex, key, "ask about");
            return false;
        }
    }

    // The store failed or was too slow: anything but the caller giving up. Never thrown into a request.
    private static bool IsStoreFault(Exception ex, CancellationToken cancellationToken) =>
        ex is HttpRequestException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    // At most one warning a minute, so a slow store doesn't flood the log (each miss still answers "not here").
    private void ReadFailed(Exception ex, string key, string what)
    {
        var now = _time.GetUtcNow().UtcTicks;
        var last = Interlocked.Read(ref _lastReadWarning);
        if (now - last < TimeSpan.TicksPerMinute || Interlocked.CompareExchange(ref _lastReadWarning, now, last) != last)
            return;
        _logger.LogWarning(ex, "Storage: couldn't {What} {Key} (answered \"not here\"; more such failures in the next minute aren't logged).", what, key);
    }

    /// <summary>
    /// Which of <paramref name="files"/> exist, here or in the store, asked of the store all at once (a leaderboard's
    /// replays): what isn't here and isn't remembered is asked in parallel, a few at a time.
    /// </summary>
    public async Task<HashSet<string>> ExistingAsync(AssetType type, IReadOnlyCollection<(string Key, string Path)> files, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        var found = new HashSet<string>(StringComparer.Ordinal);
        var ask = new List<string>();
        var now = _time.GetUtcNow();
        foreach (var (key, path) in files)
        {
            if (File.Exists(path))
                found.Add(key);
            else if (!Enabled(type))
                continue;
            else if (_known.TryGetValue(Id(type, key), out var until) && (until == DateTimeOffset.MaxValue || until > now))
            {
                if (until == DateTimeOffset.MaxValue)
                    found.Add(key);
            }
            else
                ask.Add(key);
        }
        if (ask.Count == 0)
            return found;

        var store = _router!.ResolveRead(type)!;
        using var gate = new SemaphoreSlim(8);
        var answers = await Task.WhenAll(ask.Select(async key =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(ReadDeadline);
                return (key, exists: (bool?)await store.ExistsAsync(key, deadline.Token).ConfigureAwait(false));
            }
            catch (Exception ex) when (IsStoreFault(ex, cancellationToken))
            {
                ReadFailed(ex, key, "ask about");
                return (key, exists: (bool?)null);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);
        foreach (var (key, exists) in answers)
        {
            if (exists is not { } known)
                continue; // not answered: asked again next time
            Remember(Id(type, key), known);
            if (known)
                found.Add(key);
        }
        return found;
    }

    // What exists is remembered; misses for a minute. The memory is bounded: past its limit, misses go first, then all.
    private const int RememberedLimit = 200_000;

    private void Remember(string id, bool exists)
    {
        if (_known.Count >= RememberedLimit)
        {
            foreach (var (key, until) in _known)
                if (until != DateTimeOffset.MaxValue)
                    _known.TryRemove(key, out _);
            if (_known.Count >= RememberedLimit)
                _known.Clear();
        }
        _known[id] = exists ? DateTimeOffset.MaxValue : _time.GetUtcNow() + MissKept;
    }

    /// <summary>The file at <paramref name="path"/>, fetched from the store first if the server's folders don't have it; false when it's nowhere.</summary>
    public bool Fetch(AssetType type, string key, string path) =>
        File.Exists(path) || FetchAsync(type, key, path).GetAwaiter().GetResult(); // bounded: see FetchAsync's deadlines

    /// <summary>The file at <paramref name="path"/>, fetched from the store first if the server's folders don't have it; false when it's nowhere.</summary>
    public async Task<bool> FetchAsync(AssetType type, string key, string path, CancellationToken cancellationToken = default)
    {
        if (File.Exists(path))
            return true;
        if (!Enabled(type) || (_known.TryGetValue(Id(type, key), out var until) && until != DateTimeOffset.MaxValue && until > _time.GetUtcNow()))
            return false;
        string? temporary = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ReadDeadline);
        try
        {
            var stored = await _router!.ResolveRead(type)!.GetAsync(key, deadline.Token).ConfigureAwait(false);
            if (stored is null)
            {
                Remember(Id(type, key), false);
                return false;
            }
            deadline.CancelAfter(CopyDeadline); // it answered: the file itself may take longer
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
            await using (stored.Content.ConfigureAwait(false))
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await stored.Content.CopyToAsync(file, deadline.Token).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
            temporary = null;
            Remember(Id(type, key), true);
            return true;
        }
        catch (Exception ex) when (IsStoreFault(ex, cancellationToken))
        {
            ReadFailed(ex, key, "fetch");
            return false;
        }
        finally
        {
            if (temporary is not null)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await ProbeAsync(stoppingToken).ConfigureAwait(false);
        await foreach (var (type, key, path, attempt) in _uploads.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                foreach (var provider in _router!.ResolveWrite(type))
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    deadline.CancelAfter(UploadDeadline);
                    if (path is null)
                    {
                        await provider.DeleteAsync(key, deadline.Token).ConfigureAwait(false);
                        continue;
                    }
                    await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                    await provider.PutAsync(key, file, "application/octet-stream", deadline.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break; // shutting down: what's left is uploaded by the backfill next start
            }
            catch (Exception ex) // anything else (a slow or failing store, the file gone): retried, never the end of uploads
            {
                if (attempt >= Retries.Length)
                {
                    _logger.LogError(ex, "Storage: gave up uploading {Key}; it's only on this server's disk.", key);
                    continue;
                }
                _logger.LogWarning(ex, "Storage: uploading {Key} failed; trying again.", key);
                _ = Task.Delay(Retries[attempt], _time, stoppingToken)
                    .ContinueWith(_ => _uploads.Writer.TryWrite((type, key, path, attempt + 1)), TaskScheduler.Default);
            }
        }
    }

    // At startup: each store is written to, read and cleaned up once, so a wrong key or bucket shows in the log at once.
    private async Task ProbeAsync(CancellationToken cancellationToken)
    {
        if (_router is null)
            return;
        var providers = Enum.GetValues<AssetType>().SelectMany(t => _router.ResolveWrite(t)).DistinctBy(p => p.Name).ToList();
        foreach (var provider in providers)
        {
            var key = $"tomyum/probe-{Environment.MachineName}.txt";
            try
            {
                await provider.PutAsync(key, new MemoryStream("TomYum checks it can write here."u8.ToArray()), "text/plain", cancellationToken).ConfigureAwait(false);
                var found = await provider.ExistsAsync(key, cancellationToken).ConfigureAwait(false);
                await provider.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
                if (found)
                    _logger.LogInformation("Storage: {Provider} works (written, read and deleted a probe).", provider.Name);
                else
                    _logger.LogError("Storage: {Provider} took a probe but doesn't have it.", provider.Name);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
                || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                _logger.LogError(ex, "Storage: {Provider} can't be used: files stay on this server's disk only until it's fixed.", provider.Name);
            }
        }
    }

    private static string Id(AssetType type, string key) => $"{type}:{key}";
}

using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;

using Microsoft.Extensions.Logging;

namespace TomYum.Performance;

/// <summary>
/// On-disk cache of raw single-difficulty <c>.osu</c> files, keyed by beatmap id.
/// </summary>
/// <remarks>
/// The in-process difficulty cache only holds computed <c>DifficultyAttributes</c>, so without this
/// every distinct (beatmap, ruleset, mods) triple re-downloaded the same <c>.osu</c> from
/// osu.ppy.sh. This caches the source bytes on disk: it survives restarts, is shared across every
/// mods/ruleset combination of the same beatmap, and is the seam that will serve locally-hosted
/// custom beatmaps (id ≥ <c>10000000</c>, ADR-0009) once upload lands — a custom map's <c>.osu</c>
/// dropped into the cache directory is served without ever hitting osu.ppy.sh.
/// </remarks>
public sealed class OsuFileCache
{
    /// <summary>Named <see cref="IHttpClientFactory"/> client used for <c>.osu</c> downloads.</summary>
    public const string HttpClientName = "osu-files";

    private static readonly CompositeFormat DownloadUrl =
        CompositeFormat.Parse("https://osu.ppy.sh/osu/{0}");

    private readonly string _directory;
    private readonly HttpClient _http;
    private readonly ILogger<OsuFileCache> _log;

    // Ids osu.ppy.sh didn't have (404 or empty), not asked for again for a while: a bounded list.
    private const int MaxMissing = 10_000;
    private static readonly TimeSpan MissingRemembered = TimeSpan.FromMinutes(30);
    private readonly ConcurrentDictionary<int, DateTimeOffset> _missing = new();

    // Size cap: past it, the least recently used files go first, down to 90%. Custom maps (ids from
    // Beatmap.CustomIdFloor) are never removed: they can't be downloaded again.
    private const int CustomIdFloor = 10_000_000;
    private static readonly TimeSpan TouchEvery = TimeSpan.FromDays(1);
    private readonly long _maxBytes;
    private long _approxBytes = -1; // -1: not measured yet
    private int _pruning;

    /// <summary>Creates the cache over <paramref name="directory"/>, creating it if absent.</summary>
    /// <param name="directory">Where the <c>{beatmapId}.osu</c> files are kept.</param>
    /// <param name="http">Client for downloads from osu.ppy.sh.</param>
    /// <param name="log">Logger.</param>
    /// <param name="maxBytes">Size cap in bytes; 0 or less = no cap.</param>
    public OsuFileCache(string directory, HttpClient http, ILogger<OsuFileCache> log, long maxBytes = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(log);

        _directory = directory;
        _http = http;
        _log = log;
        _maxBytes = maxBytes;
        Directory.CreateDirectory(_directory);
    }

    /// <summary>Directory holding the cached <c>{beatmapId}.osu</c> files.</summary>
    public string CacheDirectory => _directory;

    /// <summary>
    /// Returns the raw <c>.osu</c> bytes for <paramref name="beatmapId"/>, serving from the disk
    /// cache when present and otherwise downloading from osu.ppy.sh and caching the result.
    /// </summary>
    /// <remarks>
    /// Throws when the download fails (e.g. a custom id not on osu.ppy.sh with no local file); the
    /// caller treats that as "no attributes" → 0 pp, matching the previous direct-download behaviour.
    /// </remarks>
    public async Task<byte[]> GetAsync(int beatmapId, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(_directory, beatmapId.ToString(CultureInfo.InvariantCulture) + ".osu");

        if (File.Exists(path))
        {
            try
            {
                var cached = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                if (cached.Length > 0)
                {
                    MarkUsed(path);
                    return cached;
                }
            }
            catch (IOException ex)
            {
                // A truncated/locked cached file: fall through and re-download rather than fail.
                _log.LogDebug(ex, "osu-cache: reread of {Path} failed; re-downloading", path);
            }
        }

        if (_missing.TryGetValue(beatmapId, out var until) && until > DateTimeOffset.UtcNow)
            throw new OsuFileMissingException(beatmapId, $"osu.ppy.sh didn't have beatmap {beatmapId} a moment ago.");

        var url = string.Format(CultureInfo.InvariantCulture, DownloadUrl, beatmapId);
        byte[] bytes;
        try
        {
            bytes = await _http.GetByteArrayAsync(url, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            RememberMissing(beatmapId);
            throw;
        }
        if (bytes.Length == 0)
        {
            RememberMissing(beatmapId);
            throw new OsuFileMissingException(beatmapId, $"osu.ppy.sh returned an empty .osu for beatmap {beatmapId}.");
        }

        await WriteAtomicAsync(path, bytes, cancellationToken).ConfigureAwait(false);
        _log.LogDebug("osu-cache: downloaded + cached beatmap {BeatmapId} ({Bytes} bytes)", beatmapId, bytes.Length);
        Added(bytes.Length);
        return bytes;
    }

    /// <summary>
    /// Stores a map's file (a custom map the server made itself); later reads serve it instead of
    /// downloading.
    /// </summary>
    public Task StoreAsync(int beatmapId, byte[] bytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        _missing.TryRemove(beatmapId, out _);
        return WriteAtomicAsync(Path.Combine(_directory, beatmapId.ToString(CultureInfo.InvariantCulture) + ".osu"), bytes, cancellationToken);
    }

    /// <summary>
    /// Changes whenever the map's cached file does (its write time; 0 when none), so results computed
    /// from the file can be cached per version: a custom map updated in place gets its new difficulty.
    /// </summary>
    public long Stamp(int beatmapId)
    {
        var path = Path.Combine(_directory, beatmapId.ToString(CultureInfo.InvariantCulture) + ".osu");
        return File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0;
    }

    /// <summary>
    /// Records a read as a use (the file's access time; the write time is <see cref="Stamp"/>'s and stays), at most once a
    /// day per file, so the cap removes what nobody has played for longest.
    /// </summary>
    private void MarkUsed(string path)
    {
        if (_maxBytes <= 0)
            return;
        try
        {
            var now = DateTime.UtcNow;
            if (now - File.GetLastAccessTimeUtc(path) > TouchEvery)
                File.SetLastAccessTimeUtc(path, now);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void Added(long bytes)
    {
        if (_maxBytes <= 0)
            return;
        long total = Interlocked.Read(ref _approxBytes) < 0 ? -1 : Interlocked.Add(ref _approxBytes, bytes);
        if (total < 0 || total > _maxBytes)
            _ = Task.Run(Prune);
    }

    /// <summary>
    /// Measures the cache and, when it's over the cap, removes the least recently used downloaded files (never a custom
    /// map, never a write in progress) until it's at 90%. One at a time; runs off the request path.
    /// </summary>
    public void Prune()
    {
        if (_maxBytes <= 0 || Interlocked.Exchange(ref _pruning, 1) == 1)
            return;
        try
        {
            var files = new DirectoryInfo(_directory).EnumerateFiles("*.osu").ToList();
            long total = files.Sum(f => f.Length);
            if (total > _maxBytes)
            {
                long target = _maxBytes / 10 * 9;
                int removed = 0;
                long freed = 0;
                var candidates = files
                    .Where(f => int.TryParse(Path.GetFileNameWithoutExtension(f.Name), NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id < CustomIdFloor)
                    .OrderBy(f => f.LastAccessTimeUtc > f.LastWriteTimeUtc ? f.LastAccessTimeUtc : f.LastWriteTimeUtc);
                foreach (var file in candidates)
                {
                    if (total <= target)
                        break;
                    try
                    {
                        long length = file.Length;
                        file.Delete();
                        total -= length;
                        freed += length;
                        removed++;
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
                _log.LogInformation("osu-cache: over its {Max} byte cap; removed {Count} least recently used files ({Freed} bytes)", _maxBytes, removed, freed);
            }
            Interlocked.Exchange(ref _approxBytes, total);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "osu-cache: couldn't check the cache's size");
        }
        finally
        {
            Interlocked.Exchange(ref _pruning, 0);
        }
    }

    private void RememberMissing(int beatmapId)
    {
        // Bounded: a flood of made-up ids only starts the list over.
        if (_missing.Count >= MaxMissing)
            _missing.Clear();
        _missing[beatmapId] = DateTimeOffset.UtcNow + MissingRemembered;
    }

    private static async Task WriteAtomicAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        // Write to a unique temp file then move into place, so a concurrent reader never observes a
        // partially-written .osu. Move is atomic on the same volume; overwrite tolerates the race
        // where two callers fetch the same id at once.
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try
                {
                    File.Delete(temp);
                }
                catch (IOException)
                {
                    // Best-effort cleanup; a stray .tmp is harmless and reaped on the next write.
                }
            }
        }
    }
}

/// <summary>
/// osu.ppy.sh has no <c>.osu</c> for a map (an empty answer, or a recent miss remembered): not a server fault, so callers
/// can answer "not found" without logging an error. Still an <see cref="InvalidOperationException"/> for older catches.
/// </summary>
public sealed class OsuFileMissingException(int beatmapId, string message) : InvalidOperationException(message)
{
    /// <summary>The map.</summary>
    public int BeatmapId { get; } = beatmapId;
}

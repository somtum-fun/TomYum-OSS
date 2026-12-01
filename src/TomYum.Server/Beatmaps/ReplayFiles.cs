using System.Globalization;

namespace TomYum.Server.Beatmaps;

/// <summary>Where replays are kept: <c>{Replays:Path}/{scoreId}.osr</c> (default <c>data/replays</c>).</summary>
public static class ReplayFiles
{
    public static string Directory(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration["Replays:Path"] ?? "data/replays";
    }

    /// <summary>The absolute path of score <paramref name="scoreId"/>'s replay (it may not exist).</summary>
    public static string PathFor(IConfiguration configuration, long scoreId) =>
        Path.GetFullPath(Path.Combine(Directory(configuration), string.Create(CultureInfo.InvariantCulture, $"{scoreId}.osr")));

    /// <summary>Score <paramref name="scoreId"/>'s key in the object store (docs/object-storage.md).</summary>
    public static string Key(long scoreId) => string.Create(CultureInfo.InvariantCulture, $"replays/{scoreId}.osr");

    /// <summary>Whether score <paramref name="scoreId"/> has a replay: on disk, or in the object store. Never downloads it.</summary>
    public static bool Exists(IConfiguration configuration, long scoreId) =>
        SharedFiles.Current is { } shared
            ? shared.Exists(TomYum.Storage.AssetType.Replay, Key(scoreId), PathFor(configuration, scoreId))
            : File.Exists(PathFor(configuration, scoreId));

    /// <summary>Which of <paramref name="scoreIds"/> have replays (here, or in the shared store, asked all at once).</summary>
    public static async Task<HashSet<long>> ExistingAsync(IConfiguration configuration, IReadOnlyCollection<long> scoreIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scoreIds);
        if (SharedFiles.Current is not { } shared)
            return scoreIds.Where(id => File.Exists(PathFor(configuration, id))).ToHashSet();
        var found = await shared.ExistingAsync(TomYum.Storage.AssetType.Replay,
            scoreIds.Select(id => (Key(id), PathFor(configuration, id))).ToArray(), cancellationToken).ConfigureAwait(false);
        return scoreIds.Where(id => found.Contains(Key(id))).ToHashSet();
    }

    /// <summary>Score <paramref name="scoreId"/>'s replay file on disk (fetched from the object store if needed), or null.</summary>
    public static async Task<string?> LocalAsync(IConfiguration configuration, long scoreId, CancellationToken cancellationToken = default)
    {
        var path = PathFor(configuration, scoreId);
        var here = SharedFiles.Current is { } shared
            ? await shared.FetchAsync(TomYum.Storage.AssetType.Replay, Key(scoreId), path, cancellationToken).ConfigureAwait(false)
            : File.Exists(path);
        return here ? path : null;
    }

    /// <summary>Score <paramref name="scoreId"/>'s replay file on disk (fetched from the object store if needed), or null.</summary>
    public static string? Local(IConfiguration configuration, long scoreId)
    {
        var path = PathFor(configuration, scoreId);
        var here = SharedFiles.Current is { } shared
            ? shared.Fetch(TomYum.Storage.AssetType.Replay, Key(scoreId), path)
            : File.Exists(path);
        return here ? path : null;
    }

    /// <summary>A replay was written for score <paramref name="scoreId"/>: uploaded to the object store too.</summary>
    public static void Written(IConfiguration configuration, long scoreId) =>
        SharedFiles.Current?.Uploaded(TomYum.Storage.AssetType.Replay, Key(scoreId), PathFor(configuration, scoreId));

    /// <summary>Whether <paramref name="score"/> has a replay, stable or lazer, without fetching it.</summary>
    public static bool Has(IConfiguration configuration, TomYum.Domain.Entities.Score score)
    {
        ArgumentNullException.ThrowIfNull(score);
        if (score.FromLazer)
        {
            if (score.OsuWebScoreId is not { } webId)
                return false;
            if (LazerPathFor(configuration, webId) is { } lazer && File.Exists(lazer))
                return true;
            // Not in the spectator's folder here: maybe in the object store.
            return SharedFiles.Current is { } shared
                && shared.Exists(TomYum.Storage.AssetType.Replay, LazerKey(webId), LazerCachePath(configuration, webId));
        }
        return Exists(configuration, score.Id);
    }

    /// <summary>
    /// A lazer play's complete replay: the spectator's file, or (without it) fetched from the
    /// shared store into <see cref="LazerCachePath"/>; null when it's nowhere.
    /// </summary>
    public static async Task<string?> LazerLocalAsync(IConfiguration configuration, ulong osuWebScoreId, CancellationToken cancellationToken = default)
    {
        if (LazerPathFor(configuration, osuWebScoreId) is { } lazer && File.Exists(lazer))
            return lazer;
        var cached = LazerCachePath(configuration, osuWebScoreId);
        return SharedFiles.Current is { } shared
            && await shared.FetchAsync(TomYum.Storage.AssetType.Replay, LazerKey(osuWebScoreId), cached, cancellationToken).ConfigureAwait(false)
            ? cached
            : null;
    }

    /// <summary>A lazer replay's key in the object store.</summary>
    public static string LazerKey(ulong osuWebScoreId) =>
        string.Create(CultureInfo.InvariantCulture, $"lazer-replays/{osuWebScoreId}");

    /// <summary>Where a lazer replay fetched from the object store is kept.</summary>
    public static string LazerCachePath(IConfiguration configuration, ulong osuWebScoreId) =>
        Path.GetFullPath(Path.Combine(Directory(configuration), "lazer", osuWebScoreId.ToString(CultureInfo.InvariantCulture)));

    /// <summary>
    /// A lazer play's replay as the spectator server saved it (a complete .osr, named by its website
    /// score id, in <c>Replays:LazerPath</c>); null when lazer replays aren't set up here.
    /// </summary>
    public static string? LazerPathFor(IConfiguration configuration, ulong osuWebScoreId)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var directory = configuration["Replays:LazerPath"];
        return string.IsNullOrEmpty(directory) ? null : Path.Combine(directory, osuWebScoreId.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Where <paramref name="score"/>'s replay is, if it has one: TomYum's file for stable plays (the
    /// replay data only: <see cref="ReplayFile.Complete"/> is false), the spectator's for lazer ones.
    /// </summary>
    public static ReplayFile? Find(IConfiguration configuration, TomYum.Domain.Entities.Score score)
    {
        ArgumentNullException.ThrowIfNull(score);
        if (score.FromLazer)
        {
            if (score.OsuWebScoreId is not { } webId)
                return null;
            if (LazerPathFor(configuration, webId) is { } lazer && File.Exists(lazer))
                return new ReplayFile(lazer, Complete: true);
            var cached = LazerCachePath(configuration, webId);
            return SharedFiles.Current is { } shared && shared.Fetch(TomYum.Storage.AssetType.Replay, LazerKey(webId), cached)
                ? new ReplayFile(cached, Complete: true)
                : null;
        }
        return Local(configuration, score.Id) is { } path ? new ReplayFile(path, Complete: false) : null;
    }
}

/// <summary>A replay on disk: a complete .osr, or the replay data only (the header comes from the score).</summary>
public sealed record ReplayFile(string Path, bool Complete);

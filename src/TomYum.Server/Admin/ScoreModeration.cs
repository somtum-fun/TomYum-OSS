using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TomYum.Caching;
using TomYum.Domain.Entities;
using TomYum.Domain.Enums;
using TomYum.Domain.Repositories;
using TomYum.Domain.Services;
using TomYum.Persistence;
using TomYum.Persistence.OsuWeb;

namespace TomYum.Server.Admin;

/// <summary>A score as the GMT panel lists it.</summary>
public sealed record ModeratedScore(
    long Id, int UserId, int BeatmapId, string Beatmap, int Mode, long Score, double Pp, float Accuracy,
    string Grade, int Mods, int MaxCombo, bool Passed, string Status, DateTimeOffset SubmittedAt);

/// <summary>What a removal did.</summary>
public sealed record ScoreRemovalResult(int Removed, IReadOnlyList<int> AffectedModes);

/// <summary>
/// Everything needed to recreate a <see cref="TomYum.Domain.Entities.Score"/> row from a backup, so
/// <see cref="ScoreModeration.RestoreAsync"/> can bring back a score that was removed by mistake.
/// Fields mirror the Score entity 1:1; the caller fills them from a backup SQL dump.
/// </summary>
public sealed record ScoreRestorePayload(
    long Id, int UserId, int BeatmapId, string BeatmapMd5, int Mode,
    long ScoreValue, int MaxCombo,
    int Count300, int Count100, int Count50, int CountMiss, int CountGeki, int CountKatu,
    string Grade, int Mods, bool Perfect, double Pp, bool Passed,
    DateTimeOffset SubmittedAt, bool FromLazer,
    int? LargeTickHits, int? SliderEndHits, bool OffBoard);

/// <summary>What a restore did.</summary>
public sealed record ScoreRestoreResult(long Id, int UserId, int Mode, ulong? OsuWebScoreId);

/// <summary>
/// Staff score removal (GMT panel): delete single scores or wipe a player's scores. Afterwards the
/// next-best score on each affected map becomes the best, the player's stats are recomputed the way
/// score submission computes them, the website copies are deleted (and dropped from its search),
/// replays are deleted, and the action is logged.
/// </summary>
public sealed class ScoreModeration
{
    private readonly TomYumDbContext _db;
    private readonly IStaffLogRepository _log;
    private readonly IConfiguration _configuration;
    private readonly TimeProvider _time;
    private readonly ILogger<ScoreModeration> _logger;
    private readonly OsuWebScoreMirror? _mirror;
    private readonly OsuWebScoreIndexing? _indexing;
    private readonly OsuWeb.OsuWebInterop? _interop;
    private readonly OsuWeb.OsuWebPerformanceSync? _performance;
    private readonly OsuWeb.GlobalRankRefresh? _ranks;

    private Task RecomputeRanksAsync(int mode, CancellationToken cancellationToken)
    {
        if (_ranks is null)
            return _mirror!.RecomputeGlobalRanksAsync(mode, cancellationToken);
        _ranks.MarkDirty(mode);
        return Task.CompletedTask;
    }

    public ScoreModeration(
        TomYumDbContext db,
        IStaffLogRepository log,
        IConfiguration configuration,
        TimeProvider time,
        ILogger<ScoreModeration> logger,
        OsuWebScoreMirror? mirror = null,
        OsuWebScoreIndexing? indexing = null,
        OsuWeb.OsuWebInterop? interop = null,
        OsuWeb.OsuWebPerformanceSync? performance = null,
        OsuWeb.GlobalRankRefresh? ranks = null)
    {
        _ranks = ranks;
        _db = db;
        _log = log;
        _configuration = configuration;
        _time = time;
        _logger = logger;
        _mirror = mirror;
        _indexing = indexing;
        _interop = interop;
        _performance = performance;
    }

    /// <summary>A player's scores, newest first (optionally one mode, or only their bests by pp).</summary>
    public async Task<IReadOnlyList<ModeratedScore>> ListAsync(int userId, int? mode, bool bestOnly, int limit, CancellationToken cancellationToken = default)
    {
        var scores = _db.Scores.AsNoTracking().Where(s => s.UserId == userId);
        if (mode is { } m)
            scores = scores.Where(s => s.Mode == m);
        scores = bestOnly
            ? scores.Where(s => s.Status == ScoreStatus.Best).OrderByDescending(s => s.Pp).ThenByDescending(s => s.ScoreValue)
            : scores.OrderByDescending(s => s.Id);

        var page = await scores.Take(Math.Clamp(limit, 1, 200)).ToListAsync(cancellationToken).ConfigureAwait(false);
        return await DescribeAsync(page, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes one score; null when it doesn't exist, or isn't <paramref name="userId"/>'s when one is given (the
    /// panel checks it may moderate that user, so the score must be theirs).
    /// </summary>
    public async Task<ScoreRemovalResult?> RemoveAsync(long scoreId, int actorId, string? reason, int? userId = null, CancellationToken cancellationToken = default)
    {
        var score = await _db.Scores.AsNoTracking().FirstOrDefaultAsync(s => s.Id == scoreId, cancellationToken).ConfigureAwait(false);
        if (score is null || (userId is { } owner && score.UserId != owner))
            return null;

        var described = (await DescribeAsync([score], cancellationToken).ConfigureAwait(false))[0];
        var result = await RemoveScoresAsync(score.UserId, [score], cancellationToken).ConfigureAwait(false);
        await LogAsync(actorId, "score.remove", score.UserId, Invariant(
            $"Removed score #{score.Id}: {described.Beatmap} ({GameMode.ToShortName(score.Mode)}, {score.ScoreValue:N0} score, {score.Pp:0}pp)"), reason, cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Restores a removed score (and optionally its replay) from a payload the caller got out of a
    /// backup. The score goes back as <see cref="ScoreStatus.Submitted"/> and
    /// <see cref="PromoteNextBestAsync"/> decides whether it beats the player's current best on the
    /// map (score submission uses the same comparison). Stats are rebuilt from the player's bests;
    /// the website copy is written and global ranks for the mode are recomputed.
    ///
    /// Returns null when a score with the same <paramref name="payload"/>.<c>Id</c> already exists —
    /// restoration doesn't overwrite. The replay (if provided) is written at the usual path; the
    /// server picks it up on next read without a reload.
    /// </summary>
    public async Task<ScoreRestoreResult?> RestoreAsync(ScoreRestorePayload payload, byte[]? replay, int actorId, string? reason, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Id <= 0 || payload.UserId <= 0 || payload.BeatmapId <= 0 || string.IsNullOrEmpty(payload.BeatmapMd5))
            return null;

        if (await _db.Scores.AsNoTracking().AnyAsync(s => s.Id == payload.Id, cancellationToken).ConfigureAwait(false))
            return null;

        var restored = new Score
        {
            Id = payload.Id,
            UserId = payload.UserId,
            BeatmapId = payload.BeatmapId,
            BeatmapMd5 = payload.BeatmapMd5,
            Mode = payload.Mode,
            ScoreValue = payload.ScoreValue,
            MaxCombo = payload.MaxCombo,
            Count300 = payload.Count300,
            Count100 = payload.Count100,
            Count50 = payload.Count50,
            CountMiss = payload.CountMiss,
            CountGeki = payload.CountGeki,
            CountKatu = payload.CountKatu,
            Grade = payload.Grade,
            Mods = payload.Mods,
            Perfect = payload.Perfect,
            Pp = payload.Pp,
            Passed = payload.Passed,
            // PromoteNextBestAsync below picks the right score as Best; a restored row goes in as
            // Submitted so the comparison with the existing current best is clean (not two Bests).
            Status = ScoreStatus.Submitted,
            SubmittedAt = payload.SubmittedAt,
            FromLazer = payload.FromLazer,
            OsuWebScoreId = null,
            PpHeld = false,
            LargeTickHits = payload.LargeTickHits,
            SliderEndHits = payload.SliderEndHits,
            OffBoard = payload.OffBoard,
        };

        _db.Scores.Add(restored);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _db.Entry(restored).State = EntityState.Detached;

        if (replay is { Length: > 0 } && !restored.FromLazer)
        {
            try
            {
                var directory = _configuration["Replays:Path"] ?? "data/replays";
                Directory.CreateDirectory(directory);
                await File.WriteAllBytesAsync(Path.Combine(directory, $"{restored.Id}.osr"), replay, cancellationToken).ConfigureAwait(false);
                TomYum.Server.Beatmaps.ReplayFiles.Written(_configuration, restored.Id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Restored score {ScoreId} but couldn't write its replay.", restored.Id);
            }
        }

        // Make the right score the current best on the map (restored vs. whatever was promoted after
        // the removal). PromoteNextBestAsync picks by pp on Relax/Autopilot boards, score otherwise.
        if (restored.Passed && !restored.OffBoard)
        {
            // Demote any current Best for this user/map/mode so the next-best picker can choose anew.
            var currentBest = await _db.Scores.FirstOrDefaultAsync(
                s => s.UserId == restored.UserId && s.BeatmapMd5 == restored.BeatmapMd5 && s.Mode == restored.Mode && s.Status == ScoreStatus.Best,
                cancellationToken).ConfigureAwait(false);
            if (currentBest is not null)
            {
                currentBest.Status = ScoreStatus.Submitted;
                await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                _db.Entry(currentBest).State = EntityState.Detached;
            }
            await PromoteNextBestAsync(restored.UserId, restored.BeatmapMd5, restored.Mode, cancellationToken).ConfigureAwait(false);
        }

        // Stats: rebuild pp/accuracy/ranked score from the player's bests, then add this restored
        // play's totals (RecomputeStatsAsync does the subtraction half for RemoveAsync; this is the
        // mirror operation for restore).
        var stats = await _db.UserStats.FirstOrDefaultAsync(s => s.UserId == restored.UserId && s.Mode == restored.Mode, cancellationToken).ConfigureAwait(false);
        if (stats is not null)
        {
            await BestScoreStats.ApplyAsync(_db, stats, cancellationToken).ConfigureAwait(false);
            stats.TotalScore += restored.ScoreValue;
            stats.PlayCount += 1;
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            _db.Entry(stats).State = EntityState.Detached;
        }

        // Mirror the score + the player's stats to osu-web and recompute global ranks.
        ulong? mirroredId = null;
        if (_mirror is not null && OsuWebScores.IsMirrored(restored.Mode))
        {
            try
            {
                mirroredId = await _mirror.WriteScoreAsync(restored, hasReplay: replay is { Length: > 0 } && !restored.FromLazer, cancellationToken).ConfigureAwait(false);
                await _mirror.WriteStatsAsync(restored.UserId, restored.Mode, cancellationToken).ConfigureAwait(false);
                if (_performance is { Enabled: true })
                    await _performance.ApplyAsync(restored.UserId, restored.Mode, recompute: true, cancellationToken).ConfigureAwait(false);
                await RecomputeRanksAsync(restored.Mode, cancellationToken).ConfigureAwait(false);
                if (_performance is { Enabled: true })
                    await _performance.RefreshPresenceAsync(restored.UserId, restored.Mode, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Restored score {ScoreId} of user {UserId} but updating osu-web failed.", restored.Id, restored.UserId);
            }
        }

        var described = (await DescribeAsync([restored], cancellationToken).ConfigureAwait(false))[0];
        await LogAsync(actorId, "score.restore", restored.UserId, Invariant(
            $"Restored score #{restored.Id}: {described.Beatmap} ({GameMode.ToShortName(restored.Mode)}, {restored.ScoreValue:N0} score, {restored.Pp:0}pp){(replay is { Length: > 0 } ? $" with replay ({replay.Length:N0} B)" : " (no replay)")}"),
            reason, cancellationToken).ConfigureAwait(false);
        return new ScoreRestoreResult(restored.Id, restored.UserId, restored.Mode, mirroredId);
    }

    /// <summary>
    /// Removes a player's scores (in one mode, or all modes); with <paramref name="after"/>, only those set
    /// after it (a rollback): their earlier plays become their bests again.
    /// </summary>
    public async Task<ScoreRemovalResult> WipeAsync(int userId, int? mode, int actorId, string? reason, DateTimeOffset? after = null, CancellationToken cancellationToken = default)
    {
        var scores = _db.Scores.AsNoTracking().Where(s => s.UserId == userId);
        if (mode is { } m)
            scores = scores.Where(s => s.Mode == m);
        if (after is { } since)
            scores = scores.Where(s => s.SubmittedAt > since);
        var all = await scores.ToListAsync(cancellationToken).ConfigureAwait(false);

        var result = await RemoveScoresAsync(userId, all, cancellationToken).ConfigureAwait(false);
        var which = mode is { } wiped ? GameMode.ToShortName(wiped) : "all modes";
        var summary = after is { } rolledBack
            ? Invariant($"Rolled back to {rolledBack:yyyy-MM-dd HH:mm} UTC: removed {result.Removed} score(s) ({which})")
            : Invariant($"Wiped {result.Removed} score(s) ({which})");
        await LogAsync(actorId, after is null ? "user.wipe_scores" : "user.rollback", userId, summary, reason, cancellationToken)
            .ConfigureAwait(false);
        return result;
    }

    private async Task<ScoreRemovalResult> RemoveScoresAsync(int userId, List<Score> scores, CancellationToken cancellationToken)
    {
        if (scores.Count == 0)
            return new ScoreRemovalResult(0, []);

        var ids = scores.Select(s => s.Id).ToList();
        foreach (var chunk in ids.Chunk(500))
            await _db.Scores.Where(s => chunk.Contains(s.Id)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);

        // A removed best leaves its map without one: the next-best remaining score takes over.
        foreach (var map in scores.Where(s => s.Status == ScoreStatus.Best).Select(s => (s.BeatmapMd5, s.Mode)).Distinct())
            await PromoteNextBestAsync(userId, map.BeatmapMd5, map.Mode, cancellationToken).ConfigureAwait(false);

        var modes = scores.Select(s => s.Mode).Distinct().Order().ToList();
        foreach (var mode in modes)
        {
            var removed = scores.Where(s => s.Mode == mode).ToList();
            await RecomputeStatsAsync(userId, mode, removed.Count, removed.Sum(s => s.ScoreValue), cancellationToken).ConfigureAwait(false);
        }

        await RemoveFromWebsiteAsync(userId, ids, modes, cancellationToken).ConfigureAwait(false);
        DeleteReplays(ids);
        return new ScoreRemovalResult(ids.Count, modes);
    }

    /// <summary>Makes the best remaining passed score on the map the player's best (pp first on relax/autopilot boards, score otherwise).</summary>
    private async Task PromoteNextBestAsync(int userId, string md5, int mode, CancellationToken cancellationToken)
    {
        var candidates = _db.Scores.Where(s => s.UserId == userId && s.BeatmapMd5 == md5 && s.Mode == mode && s.Status == ScoreStatus.Submitted && s.Passed && !s.OffBoard);
        var next = await (GameMode.UsesPpLeaderboard(mode)
                ? candidates.OrderByDescending(s => s.Pp > 0 ? s.Pp : s.BoardPp).ThenByDescending(s => s.ScoreValue)
                : candidates.OrderByDescending(s => s.ScoreValue))
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (next is null)
            return;

        next.Status = ScoreStatus.Best;
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _db.Entry(next).State = EntityState.Detached;
    }

    /// <summary>Stats after removing scores: pp/accuracy/ranked score from the remaining bests, totals minus what was removed.</summary>
    private async Task RecomputeStatsAsync(int userId, int mode, int removedCount, long removedScore, CancellationToken cancellationToken)
    {
        var stats = await _db.UserStats.FirstOrDefaultAsync(s => s.UserId == userId && s.Mode == mode, cancellationToken).ConfigureAwait(false);
        if (stats is null)
            return;

        await BestScoreStats.ApplyAsync(_db, stats, cancellationToken).ConfigureAwait(false);
        stats.TotalScore = Math.Max(0, stats.TotalScore - removedScore);
        stats.PlayCount = Math.Max(0, stats.PlayCount - removedCount);

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _db.Entry(stats).State = EntityState.Detached;
    }

    private async Task RemoveFromWebsiteAsync(int userId, List<long> scoreIds, List<int> modes, CancellationToken cancellationToken)
    {
        if (_mirror is null)
            return;

        try
        {
            var deleted = await _mirror.DeleteScoresAsync(scoreIds, cancellationToken).ConfigureAwait(false);
            foreach (var mode in modes.Where(OsuWebScores.IsMirrored))
            {
                await _mirror.WriteStatsAsync(userId, mode, cancellationToken).ConfigureAwait(false);
                // With ppy's processor the total combines stable and lazer: redo it without the removed scores.
                if (_performance is { Enabled: true })
                    await _performance.ApplyAsync(userId, mode, recompute: true, cancellationToken).ConfigureAwait(false);
                await RecomputeRanksAsync(mode, cancellationToken).ConfigureAwait(false);
                if (_performance is { Enabled: true })
                    await _performance.RefreshPresenceAsync(userId, mode, cancellationToken).ConfigureAwait(false);
            }
            if (_indexing is not null)
                await _indexing.QueueAsync(deleted).ConfigureAwait(false);
            if (_interop is { IsConfigured: true } && await _mirror.GetCountryAsync(userId, cancellationToken).ConfigureAwait(false) is { Length: > 0 } country)
                await _interop.RecalculateCountryAsync(country, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The game's copy is gone either way; the website catches up on the next score.
            _logger.LogWarning(ex, "Removed {Count} score(s) of user {UserId} but updating osu-web failed.", scoreIds.Count, userId);
        }
    }

    private void DeleteReplays(IEnumerable<long> scoreIds)
    {
        var directory = _configuration["Replays:Path"] ?? "data/replays";
        foreach (var id in scoreIds)
        {
            var path = Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"{id}.osr"));
            _ = SharedFiles.Current?.DeletedAsync(TomYum.Storage.AssetType.Replay, TomYum.Server.Beatmaps.ReplayFiles.Key(id));
            try
            {
                File.Delete(path);
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Couldn't delete replay {Path}.", path);
            }
        }
    }

    private async Task<IReadOnlyList<ModeratedScore>> DescribeAsync(IReadOnlyList<Score> scores, CancellationToken cancellationToken)
    {
        var beatmapIds = scores.Select(s => s.BeatmapId).Distinct().ToList();
        var beatmaps = await _db.Beatmaps.AsNoTracking().Where(b => beatmapIds.Contains(b.Id))
            .ToDictionaryAsync(b => b.Id, b => b.FullName, cancellationToken).ConfigureAwait(false);

        return scores.Select(s => new ModeratedScore(
            s.Id, s.UserId, s.BeatmapId, beatmaps.GetValueOrDefault(s.BeatmapId) ?? Invariant($"beatmap #{s.BeatmapId}"),
            s.Mode, s.ScoreValue, s.Pp,
            (float)AccuracyCalculator.Compute(GameMode.AsVanilla(s.Mode), s.Count300, s.Count100, s.Count50, s.CountGeki, s.CountKatu, s.CountMiss),
            s.Grade, s.Mods, s.MaxCombo, s.Passed,
            s.Status switch { ScoreStatus.Best => "best", ScoreStatus.Submitted => "submitted", _ => "failed" },
            s.SubmittedAt)).ToList();
    }

    private async Task LogAsync(int actorId, string action, int userId, string summary, string? reason, CancellationToken cancellationToken)
    {
        var text = string.IsNullOrWhiteSpace(reason) ? summary : $"{summary}. Reason: {reason.Trim()}";
        await _log.AddAsync(new StaffLogEntry
        {
            CreatedAt = _time.GetUtcNow().UtcDateTime,
            ActorId = actorId,
            Action = action,
            TargetId = userId,
            Summary = text.Length > 512 ? text[..512] : text,
        }, cancellationToken).ConfigureAwait(false);
    }

    private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}

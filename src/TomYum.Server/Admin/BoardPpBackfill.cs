using Microsoft.EntityFrameworkCore;
using TomYum.Domain.Enums;
using TomYum.Persistence;

namespace TomYum.Server.Admin;

/// <summary>
/// Relax/Autopilot plays on loved and qualified maps from before <see cref="TomYum.Domain.Entities.Score.BoardPp"/> (or
/// whose pp couldn't be worked out then) get it, so those maps' boards rank them by pp. Runs once when the server starts,
/// on one node; each map goes through <see cref="ScoreRecalculation"/> as when its status changes (bests picked again).
/// </summary>
public sealed class BoardPpBackfill(IServiceScopeFactory scopes, ILogger<BoardPpBackfill> logger) : BackgroundService
{
    private const int MapsPerBatch = 50;

    /// <summary>Fills the missing board pp; returns how many plays changed.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        List<string> md5s;
        await using (var scope = scopes.CreateAsyncScope())
        {
            if (scope.ServiceProvider.GetService<TomYumDbContext>() is not { } db)
                return 0;
            md5s = await db.Scores.AsNoTracking()
                .Where(s => s.Mode >= GameMode.RelaxOffset && s.Passed && !s.OffBoard && s.Pp == 0 && s.BoardPp == 0
                            && db.Beatmaps.Any(b => b.Md5 == s.BeatmapMd5 && (b.Status == RankedStatus.Loved || b.Status == RankedStatus.Qualified)))
                .Select(s => s.BeatmapMd5).Distinct()
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }
        if (md5s.Count == 0)
            return 0;

        var changed = 0;
        foreach (var chunk in md5s.Chunk(MapsPerBatch))
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TomYumDbContext>();
            var beatmaps = await db.Beatmaps.AsNoTracking().Where(b => chunk.Contains(b.Md5)).ToListAsync(cancellationToken).ConfigureAwait(false);
            var result = await scope.ServiceProvider.GetRequiredService<ScoreRecalculation>().RecalculateAsync(beatmaps, cancellationToken).ConfigureAwait(false);
            changed += result.Changed;
        }
        logger.LogInformation("Board pp: worked out for {Changed} Relax/Autopilot play(s) on {Maps} loved/qualified map(s).", changed, md5s.Count);
        return changed;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RunAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Board pp: the backfill failed.");
        }
    }
}

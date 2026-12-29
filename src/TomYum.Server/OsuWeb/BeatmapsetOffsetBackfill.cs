using Microsoft.EntityFrameworkCore;
using TomYum.Domain.Entities;
using TomYum.Persistence.OsuWeb;
using TomYum.Server.Beatmaps;

namespace TomYum.Server.OsuWeb;

/// <summary>
/// Once, in the background: fills in <c>osu_beatmapsets.offset</c> for osu! sets already on the website that have a
/// non-zero online audio offset upstream (e.g. legacy MP3 encoder-delay adjustments), which imports didn't bring before.
/// Asks the lookup mirrors one set a second in ascending id order (so older 2007–2014 sets are checked first) without
/// overwriting any non-zero offset already set by staff. Done when <c>osu_counts</c> has <see cref="DoneName"/>; a
/// restart carries on from <see cref="CursorName"/>.
/// </summary>
public sealed class BeatmapsetOffsetBackfill(IServiceScopeFactory scopes, ILogger<BeatmapsetOffsetBackfill> logger) : BackgroundService
{
    public const string DoneName = "tomyum_beatmapset_offset_v1";

    public const string CursorName = "tomyum_beatmapset_offset_v1_cursor";

    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    /// <summary>Runs unless done; returns how many sets received a non-zero offset (null: skipped).</summary>
    public async Task<int?> RunAsync(CancellationToken cancellationToken = default)
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<OsuWebDbContext>();
        var mirror = services.GetRequiredService<BeatmapMirror>();
        if (await db.Database.SqlQuery<long>($"SELECT COUNT(*) AS Value FROM osu_counts WHERE name = {DoneName}")
                .SingleAsync(cancellationToken).ConfigureAwait(false) > 0)
            return null;

        var floor = (uint)Beatmap.CustomIdFloor;
        var cursor = (await db.Database.SqlQuery<long>($"SELECT CAST(count AS SIGNED) AS Value FROM osu_counts WHERE name = {CursorName}")
            .ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        var updated = 0;
        var retrySeconds = 15;
        while (true)
        {
            var sets = await db.Beatmapsets.AsNoTracking()
                .Where(s => s.BeatmapsetId < floor && s.BeatmapsetId > cursor && s.Offset == 0)
                .OrderBy(s => s.BeatmapsetId)
                .Select(s => (int)s.BeatmapsetId)
                .Take(50)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            if (sets.Count == 0)
                break;

            foreach (var setId in sets)
            {
                try
                {
                    using (var json = await mirror.GetSetForBackfillAsync(setId, cancellationToken).ConfigureAwait(false))
                    {
                        if (json?.RootElement is { ValueKind: System.Text.Json.JsonValueKind.Object } set
                            && set.TryGetProperty("offset", out var offProp)
                            && offProp.ValueKind == System.Text.Json.JsonValueKind.Number
                            && offProp.TryGetInt32(out var rawOffset)
                            && rawOffset != 0)
                        {
                            var clamped = (short)Math.Clamp(rawOffset, short.MinValue, short.MaxValue);
                            var rows = await db.Database.ExecuteSqlInterpolatedAsync(
                                    $"UPDATE osu_beatmapsets SET `offset` = {clamped} WHERE beatmapset_id = {setId} AND `offset` = 0",
                                    cancellationToken)
                                .ConfigureAwait(false);
                            if (rows > 0)
                            {
                                updated++;
                                await OsuWebBeatmapsetUpdates.QueueAsync(db, setId, cancellationToken).ConfigureAwait(false);
                            }
                        }
                    }

                }
                catch (HttpRequestException ex)
                {
                    logger.LogWarning(ex, "Offset backfill paused at set {SetId}. Retrying in {Seconds}s.", setId, retrySeconds);
                    await Task.Delay(TimeSpan.FromSeconds(retrySeconds), cancellationToken).ConfigureAwait(false);
                    retrySeconds = Math.Min(300, retrySeconds * 2);
                    break;
                }

                cursor = setId;
                retrySeconds = 15;
                await Task.Delay(Pause, cancellationToken).ConfigureAwait(false);
            }

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO osu_counts (name, count) VALUES ({CursorName}, {cursor}) ON DUPLICATE KEY UPDATE count = VALUES(count)",
                cancellationToken).ConfigureAwait(false);
        }

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO osu_counts (name, count) VALUES ({DoneName}, 1) ON DUPLICATE KEY UPDATE count = 1",
            cancellationToken).ConfigureAwait(false);
        return updated;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let startup (and the website) settle first.
        await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken).ConfigureAwait(false);
        try
        {
            if (await RunAsync(stoppingToken).ConfigureAwait(false) is { } updated)
                logger.LogInformation("Beatmap online offsets: {Count} beatmap set(s) updated with non-zero online offset.", updated);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Beatmap online offsets backfill failed; it carries on at the next start.");
        }
    }
}

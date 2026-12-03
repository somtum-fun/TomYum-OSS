using Microsoft.EntityFrameworkCore;
using TomYum.Domain.Entities;
using TomYum.Persistence.OsuWeb;
using TomYum.Server.Beatmaps;

namespace TomYum.Server.OsuWeb;

/// <summary>
/// Once, in the background: marks the osu! sets already on the website that osu! marks as explicit (<c>nsfw</c>), which
/// imports didn't bring before, so the website asks before showing them. Asks the lookup mirrors (as imports do) one set
/// a second, after players' lookups; re-indexes each set it marks. Done when <c>osu_counts</c> has <see cref="DoneName"/>;
/// a restart carries on from <see cref="CursorName"/>.
/// </summary>
public sealed class BeatmapsetNsfwBackfill(IServiceScopeFactory scopes, ILogger<BeatmapsetNsfwBackfill> logger) : BackgroundService
{
    public const string DoneName = "tomyum_beatmapset_nsfw_v1";

    public const string CursorName = "tomyum_beatmapset_nsfw_v1_cursor";

    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    /// <summary>Runs unless done; returns how many sets were marked (null: skipped).</summary>
    public async Task<int?> RunAsync(CancellationToken cancellationToken = default)
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<OsuWebDbContext>();
        var mirror = services.GetRequiredService<BeatmapMirror>();
        var interop = services.GetService<OsuWebInterop>();
        if (await db.Database.SqlQuery<long>($"SELECT COUNT(*) AS Value FROM osu_counts WHERE name = {DoneName}")
                .SingleAsync(cancellationToken).ConfigureAwait(false) > 0)
            return null;

        // osu!'s sets only (custom sets aren't on osu!), not yet marked, in id order from where the last run stopped.
        var floor = (uint)Beatmap.CustomIdFloor;
        var cursor = (await db.Database.SqlQuery<long>($"SELECT CAST(count AS SIGNED) AS Value FROM osu_counts WHERE name = {CursorName}")
            .ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        var sets = await db.Beatmapsets.AsNoTracking().Where(s => s.BeatmapsetId < floor && s.BeatmapsetId > cursor && !s.Nsfw)
            .OrderBy(s => s.BeatmapsetId).Select(s => (int)s.BeatmapsetId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Explicit-content marks: checking {Count} beatmap set(s) with the mirrors (from set {Cursor}).", sets.Count, cursor);

        var marked = 0;
        var done = 0;
        foreach (var setId in sets)
        {
            using (var json = await mirror.GetSetJsonAsync(setId, cancellationToken).ConfigureAwait(false))
            {
                if (json?.RootElement is { ValueKind: System.Text.Json.JsonValueKind.Object } set
                    && set.TryGetProperty("nsfw", out var nsfw) && nsfw.ValueKind == System.Text.Json.JsonValueKind.True)
                {
                    await db.Database.ExecuteSqlAsync($"UPDATE osu_beatmapsets SET nsfw = 1 WHERE beatmapset_id = {setId}", cancellationToken)
                        .ConfigureAwait(false);
                    marked++;
                    if (interop is { IsConfigured: true })
                    {
                        try
                        {
                            await interop.IndexBeatmapsetAsync(setId, cancellationToken).ConfigureAwait(false);
                        }
                        catch (HttpRequestException ex)
                        {
                            logger.LogWarning(ex, "Re-indexing explicit beatmap set {SetId} failed.", setId);
                        }
                    }
                }
            }

            if (++done % 50 == 0)
            {
                await db.Database.ExecuteSqlAsync(
                    $"INSERT INTO osu_counts (name, count) VALUES ({CursorName}, {setId}) ON DUPLICATE KEY UPDATE count = VALUES(count)", cancellationToken).ConfigureAwait(false);
            }
            await Task.Delay(Pause, cancellationToken).ConfigureAwait(false);
        }

        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO osu_counts (name, count) VALUES ({DoneName}, 1) ON DUPLICATE KEY UPDATE count = 1", cancellationToken).ConfigureAwait(false);
        return marked;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let startup (and the website) settle first.
        await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken).ConfigureAwait(false);
        try
        {
            if (await RunAsync(stoppingToken).ConfigureAwait(false) is { } marked)
                logger.LogInformation("Explicit-content marks: {Count} beatmap set(s) marked as explicit.", marked);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Explicit-content marks failed; it carries on at the next start.");
        }
    }
}

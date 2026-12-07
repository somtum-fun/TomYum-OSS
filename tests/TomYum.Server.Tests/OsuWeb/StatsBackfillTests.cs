using Microsoft.Extensions.Logging.Abstractions;

using TomYum.Domain.Entities;
using TomYum.Domain.Enums;
using TomYum.Persistence.OsuWeb;
using TomYum.Server.Admin;
using Xunit;

namespace TomYum.Server.Tests.OsuWeb;

/// <summary>StatsBackfill: players imported with pp but no play count, total or ranked score get them from their scores.</summary>
public sealed class StatsBackfillTests : OsuWebDatabaseTest
{
    private static readonly OsuWebMirrorOptions Processor = new() { ScoreProcessor = true };

    [MySqlFact]
    public async Task ImportedPlayers_GetTheirCounters_PpStays_AndASecondRunChangesNothing()
    {
        await using var tomyum = await NewTomYumContextAsync();
        var user = (await new OsuWebUserRepository(NewOsuWebContext()).AddAsync(new User
        {
            Username = "Imported", SafeName = "imported", Email = "imported@example.com", PasswordBcrypt = "x", Country = "th",
        })).Id;
        // What the import left: pp and accuracy, no counters, and no TomYum stats row.
        await ExecuteAsync($"""
            INSERT INTO osu_user_stats (user_id, accuracy_total, accuracy_count, accuracy, playcount, ranked_score, total_score,
              x_rank_count, s_rank_count, a_rank_count, `rank`, level, rank_score, rank_score_index, accuracy_new)
            VALUES ({user}, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 9995, 0, 98.5)
            """);
        void Add(int mode, long value, int status, bool fromLazer = false) => tomyum.Scores.Add(new Score
        {
            UserId = user, BeatmapMd5 = Guid.NewGuid().ToString("N"), Mode = mode, ScoreValue = value, Grade = "A", Passed = true,
            Status = status, SubmittedAt = DateTimeOffset.UtcNow, FromLazer = fromLazer,
        });
        Add(0, 1_000_000, ScoreStatus.Best);
        Add(0, 400_000, ScoreStatus.Submitted);
        Add(0, 2_000_000, ScoreStatus.Best);
        Add(0, 9_000_000, ScoreStatus.Best, fromLazer: true);   // counted by ppy's processor, not here
        Add(GameMode.RelaxOffset, 300_000, ScoreStatus.Best);    // Relax lives only in TomYum
        await tomyum.SaveChangesAsync();
        tomyum.ChangeTracker.Clear();

        var mirror = new OsuWebScoreMirror(tomyum, NewOsuWebContext(), Processor);
        await mirror.EnsureLinkTableAsync();
        StatsBackfill New() => new(NewTomYumContext(), NewOsuWebContext(), new OsuWebScoreMirror(NewTomYumContext(), NewOsuWebContext(), Processor),
            NullLogger<StatsBackfill>.Instance);

        var dry = await New().RunAsync(apply: false, default);
        Assert.Equal(0L, await ScalarAsync<long>($"SELECT playcount FROM osu_user_stats WHERE user_id = {user}")); // a dry run writes nothing
        var osu = Assert.Single(dry, r => r.UserId == user && r.Mode == 0);
        Assert.Equal((true, 3, 3_400_000L, 3_000_000L), (osu.NewRow, osu.PlayCount, osu.TotalScore, osu.RankedScore));
        Assert.Contains(dry, r => r.UserId == user && r.Mode == GameMode.RelaxOffset && r.PlayCount == 1);

        await New().RunAsync(apply: true, default);
        Assert.Equal(3L, await ScalarAsync<long>($"SELECT playcount FROM osu_user_stats WHERE user_id = {user}"));
        Assert.Equal(3_400_000L, await ScalarAsync<long>($"SELECT total_score FROM osu_user_stats WHERE user_id = {user}"));
        Assert.Equal(3_000_000L, await ScalarAsync<long>($"SELECT ranked_score FROM osu_user_stats WHERE user_id = {user}"));
        Assert.Equal(OsuWebScores.Level(3_400_000), await ScalarAsync<double>($"SELECT level FROM osu_user_stats WHERE user_id = {user}"), 3);
        Assert.Equal(9995f, await ScalarAsync<float>($"SELECT rank_score FROM osu_user_stats WHERE user_id = {user}"), 1); // pp untouched
        var relax = await NewTomYumContext().UserStats.FindAsync(user, GameMode.RelaxOffset);
        Assert.Equal((1, 300_000L), (relax!.PlayCount, relax.TotalScore));

        // Again: nobody left to fill in, and the website's row stays.
        Assert.DoesNotContain(await New().RunAsync(apply: true, default), r => r.UserId == user);
        Assert.Equal(3L, await ScalarAsync<long>($"SELECT playcount FROM osu_user_stats WHERE user_id = {user}"));
    }
}

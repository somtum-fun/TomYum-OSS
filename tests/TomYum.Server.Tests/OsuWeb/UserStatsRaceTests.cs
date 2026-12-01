using Microsoft.EntityFrameworkCore;
using TomYum.Persistence.Repositories;
using Xunit;

namespace TomYum.Server.Tests.OsuWeb;

/// <summary>A player's first scores in a mode arriving at once both find their stats row, instead of one failing.</summary>
public sealed class UserStatsRaceTests : OsuWebDatabaseTest
{
    [MySqlFact]
    public async Task ConcurrentFirstScores_ShareOneStatsRow()
    {
        await using var tomyum = await NewTomYumContextAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            await using var db = NewTomYumContext();
            return await new UserStatsRepository(db).GetOrCreateAsync(42, 0);
        }));

        Assert.All(results, s => Assert.Equal((42, 0), (s.UserId, s.Mode)));
        Assert.Equal(1, await tomyum.UserStats.AsNoTracking().CountAsync(s => s.UserId == 42 && s.Mode == 0));
    }

    [MySqlFact]
    public async Task ConcurrentAwardsOfOneMedal_AddItOnce_WithoutAFailure()
    {
        await using var tomyum = await NewTomYumContextAsync();
        var added = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            await using var db = NewTomYumContext();
            return await new UserAchievementRepository(db).AddAsync(42, 55, DateTime.UtcNow);
        }));

        Assert.Equal(1, added.Count(a => a));
        Assert.Equal(1, await tomyum.UserAchievements.AsNoTracking().CountAsync(a => a.UserId == 42 && a.AchievementId == 55));
    }
}

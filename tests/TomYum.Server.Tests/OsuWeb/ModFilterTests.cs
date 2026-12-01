using System.Globalization;
using TomYum.Domain.Entities;
using TomYum.Domain.Enums;
using TomYum.Persistence.OsuWeb;
using Xunit;

namespace TomYum.Server.Tests.OsuWeb;

/// <summary>"Only plays with these mods" on a map's leaderboard and a player's bests, filtered before the grouping.</summary>
public sealed class ModFilterTests : OsuWebDatabaseTest
{
    [MySqlFact]
    public async Task OnlyPlaysWithAllTheMods_AreCounted_BeforeEachPlayersBestIsPicked()
    {
        await NewTomYumContextAsync();
        var users = new OsuWebUserRepository(NewOsuWebContext());
        var alpha = (await users.AddAsync(NewUser("Alpha"))).Id;
        var bravo = (await users.AddAsync(NewUser("Bravo"))).Id;
        await new OsuWebBeatmapMirror(NewOsuWebContext()).WriteAsync(new Beatmap { Id = 300, SetId = 30, Md5 = "m", Status = RankedStatus.Ranked, OsuApiStatus = 1, Version = "X", Artist = "A", Title = "T", Creator = "M" });

        await InsertAsync(alpha, 900_000, 300, """[{"acronym":"HD"}]""");            // Alpha's best, without FL
        var alphaFl = await InsertAsync(alpha, 700_000, 200, """[{"acronym":"FL"},{"acronym":"HD"}]""");
        var bravoFlTd = await InsertAsync(bravo, 800_000, 250, """[{"acronym":"TD"},{"acronym":"FL"}]""");
        await InsertAsync(bravo, 600_000, 150, """[{"acronym":"EZ"}]""");

        var community = new OsuWebCommunity(NewOsuWebContext());
        Assert.Equal(2, (await community.GetBeatmapLeaderboardAsync(300, 0, 10, default)).Count); // unfiltered as before
        Assert.Equal([bravoFlTd, alphaFl], (await community.GetBeatmapLeaderboardAsync(300, 0, 10, ["FL"])).Select(s => s.ScoreId));
        Assert.Equal([bravoFlTd], (await community.GetBeatmapLeaderboardAsync(300, 0, 10, ["FL", "TD"])).Select(s => s.ScoreId));
        Assert.Empty(await community.GetBeatmapLeaderboardAsync(300, 0, 10, ["DR"]));

        Assert.Equal([alphaFl], (await community.GetBestAsync(alpha, 0, 10, ["FL"])).Select(s => s.ScoreId));
        Assert.Equal(300.0, (await community.GetBestAsync(alpha, 0, 10, default)).Single().Pp!.Value, 0);
        await Assert.ThrowsAsync<ArgumentException>(() => community.GetBestAsync(alpha, 0, 10, ["FL'); DROP TABLE scores; --"]));
        await Assert.ThrowsAsync<ArgumentException>(() => community.GetBestAsync(alpha, 0, 10, ["EZ", "FL", "TD", "HD", "HR", "DT", "NF"]));
    }

    private async Task<ulong> InsertAsync(int userId, uint total, double pp, string mods)
    {
        var data = "{\"mods\":" + mods + ",\"statistics\":{\"great\":300}}";
        await ExecuteAsync(
            "INSERT INTO scores (user_id, ruleset_id, beatmap_id, preserve, ranked, `rank`, passed, accuracy, max_combo, total_score, data, pp, ended_at) "
            + string.Create(CultureInfo.InvariantCulture, $"VALUES ({userId}, 0, 300, 1, 1, 'S', 1, 0.97, 400, {total}, '{data}', {pp}, UTC_TIMESTAMP())"));
        return await ScalarAsync<ulong>("SELECT MAX(id) FROM scores");
    }

    private static User NewUser(string name) => new()
    {
        Username = name,
        SafeName = User.MakeSafeName(name),
        Email = $"{name.ToLowerInvariant()}@x.dev",
        PasswordBcrypt = "x",
        Country = "nl",
    };
}

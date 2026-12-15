using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TomYum.Bancho;
using TomYum.Domain.Entities;
using TomYum.Domain.Enums;
using TomYum.Domain.Repositories;
using TomYum.Performance;
using TomYum.Persistence.OsuWeb;
using TomYum.Persistence.Repositories;
using TomYum.Server.Bancho;
using TomYum.Server.OsuWeb;
using Xunit;

namespace TomYum.Server.Tests.OsuWeb;

/// <summary>Lazer's Relax and Autopilot plays on TomYum's relax/autopilot leaderboards.</summary>
public sealed class LazerRelaxTests : OsuWebDatabaseTest
{
    [Theory]
    [InlineData(0, """{"statistics":{"great":300,"ok":10,"meh":2,"miss":1}}""", 300, 10, 2, 1, 0)]
    [InlineData(2, """{"statistics":{"great":200,"large_tick_hit":30,"small_tick_hit":90,"small_tick_miss":4,"miss":2,"large_tick_miss":1}}""", 200, 30, 90, 3, 4)]
    public void LazerStatistics_BecomeStableCounts(int ruleset, string data, int n300, int n100, int n50, int miss, int katu)
    {
        var counts = LazerRelaxImport.Counts(ruleset, data);
        Assert.Equal((n300, n100, n50, miss, katu), (counts.N300, counts.N100, counts.N50, counts.NMiss, counts.NKatu));
    }

    [Fact]
    public void SliderHits_AreLazersOwn_ButNotWithClassic()
    {
        Assert.Equal((12, 30), LazerRelaxImport.SliderHits(0, """{"mods":[{"acronym":"AP"}],"statistics":{"great":300,"large_tick_hit":12,"slider_tail_hit":30}}"""));
        Assert.Null(LazerRelaxImport.SliderHits(0, """{"mods":[{"acronym":"RX"},{"acronym":"CL"}],"statistics":{"large_tick_hit":12}}"""));
        Assert.Null(LazerRelaxImport.SliderHits(1, """{"mods":[{"acronym":"RX"}]}"""));
    }

    [Fact]
    public void Mods_AreTheStableOnes() =>
        Assert.Equal(Mods.Relax | Mods.Hidden, LazerRelaxImport.LegacyMods("""{"mods":[{"acronym":"RX"},{"acronym":"HD"},{"acronym":"CL"},{"acronym":"DA","settings":{"approach_rate":5}}]}"""));

    [Theory]
    [InlineData("""{"mods":[{"acronym":"DT","settings":{"speed_change":1.6}},{"acronym":"HD"},{"acronym":"RX"}]}""", 1.6)]
    [InlineData("""{"mods":[{"acronym":"HT","settings":{"speed_change":0.6}},{"acronym":"RX"}]}""", 0.6)]
    [InlineData("""{"mods":[{"acronym":"DT"},{"acronym":"RX"}]}""", null)]
    [InlineData("""{"mods":[{"acronym":"RX"}]}""", null)]
    public void SpeedChange_IsTheRateModsOwn(string data, double? speed) =>
        Assert.Equal(speed, LazerRelaxImport.SpeedChange(data));

    [Theory]
    [InlineData("""{"mods":[{"acronym":"RX","settings":{"perfect_timing":true}}]}""", true)]
    [InlineData("""{"mods":[{"acronym":"HD"},{"acronym":"RX","settings":{"perfect_timing":true}}]}""", true)]
    [InlineData("""{"mods":[{"acronym":"rx","settings":{"perfect_timing":"true"}}]}""", true)]
    [InlineData("""[{"acronym":"RX","settings":{"perfect_timing":true}}]""", true)]
    [InlineData("""{"mods":[{"acronym":"RX","settings":{"perfect_timing":false}}]}""", false)]
    [InlineData("""{"mods":[{"acronym":"RX"}]}""", false)]
    [InlineData("""{"mods":[{"acronym":"AP"}]}""", false)]
    public void HasUnrankedRelaxSettings_FlagsPerfectTimingOnly(string data, bool expected)
    {
        Assert.Equal(expected, LazerRelaxImport.HasUnrankedRelaxSettings(data));
        Assert.Equal(expected, LazerScoreJson.HasUnrankedRelaxSettings(data));
    }

    [Fact]
    public async Task RoutingCalculator_And_PpIfRanked_GiveNothingForPerfectTimingRelax()
    {
        var fixedBackend = new FixedPp();
        var registry = new FixedBackendRegistry(fixedBackend);
        var router = new RoutingPerformanceCalculator(new PerformanceOptions(), registry, NullLogger<RoutingPerformanceCalculator>.Instance);

        var unrankedScore = """{"mods":[{"acronym":"RX","settings":{"perfect_timing":true}}],"statistics":{"great":300},"maximum_statistics":{"great":300}}""";
        var request = new PerformanceRequest(100, 0, (int)Mods.Relax, 400, 300, 0, 0, 0, 0, 0, Passed: true, Lazer: true, LazerScore: unrankedScore);
        Assert.Equal(0.0, await router.CalculateAsync(request));
        Assert.Null(await router.PartialAsync(request));

        var score = new Score { BeatmapId = 100, Mode = GameMode.RelaxOffset, Mods = (int)Mods.Relax, Passed = true, FromLazer = true, LazerScore = unrankedScore };
        Assert.Null(TomYum.Server.Admin.PpIfRanked.For(score));
    }

    [Fact]
    public void Pp_FollowsTheRateModsOwnSpeed()
    {
        // DT at 1.6x is worked out at 1.6x, not DT's usual 1.5x (the legacy bits only say "DT").
        var mods = OfficialPerformanceCalculator.WithSpeed(OfficialPerformanceCalculator.StableMods(new osu.Game.Rulesets.Osu.OsuRuleset(), (int)Mods.DoubleTime), 1.6);
        Assert.Equal(1.6, mods.OfType<osu.Game.Rulesets.Mods.ModRateAdjust>().Single().SpeedChange.Value);

        var usual = OfficialPerformanceCalculator.WithSpeed(OfficialPerformanceCalculator.StableMods(new osu.Game.Rulesets.Osu.OsuRuleset(), (int)Mods.DoubleTime), null);
        Assert.Equal(1.5, usual.OfType<osu.Game.Rulesets.Mods.ModRateAdjust>().Single().SpeedChange.Value);
    }

    [MySqlFact]
    public async Task RelaxPlays_GetRelaxPp_AndARelaxBest()
    {
        await NewTomYumContextAsync();
        var player = (await new OsuWebUserRepository(NewOsuWebContext()).AddAsync(new User
        {
            Username = "Player", SafeName = "player", Email = "p@x.dev", PasswordBcrypt = "x", Country = "nl",
        })).Id;
        var osuWeb = NewOsuWebContext();
        await new OsuWebMirroringBeatmapRepository(new BeatmapRepository(NewTomYumContext()), new OsuWebBeatmapMirror(osuWeb), osuWeb).UpsertAsync(new Beatmap
        {
            Id = 100, SetId = 10, Md5 = "md5-100", Status = RankedStatus.Ranked, OsuApiStatus = 1, Version = "Hard", Artist = "A", Title = "T", Creator = "M",
        });

        var calculator = new FixedPp();
        var services = new ServiceCollection()
            .AddScoped(_ => new OsuWebLazerRelax(NewOsuWebContext()))
            .AddScoped<IBeatmapRepository>(_ => new BeatmapRepository(NewTomYumContext()))
            .AddScoped<IScoreRepository>(_ => new ScoreRepository(NewTomYumContext()))
            .AddScoped<IUserStatsRepository>(_ => new UserStatsRepository(NewTomYumContext()))
            .AddSingleton<IPerformanceCalculator>(calculator)
            .BuildServiceProvider();
        var import = new LazerRelaxImport(services.GetRequiredService<IServiceScopeFactory>(), new PlayerRegistry(), NullLogger<LazerRelaxImport>.Instance);
        Assert.Equal(0, await import.TickAsync()); // starts at the newest score

        await InsertLazerAsync(player, """{"mods":[{"acronym":"HD"}],"statistics":{"great":300}}""", passed: true); // no RX: the website's
        await InsertLazerAsync(player, """{"mods":[{"acronym":"RX","settings":{"perfect_timing":true}}],"statistics":{"great":300}}""", passed: true, ranked: true, pp: 999); // unranked RX setting: forced unranked + pp NULL & skipped
        await InsertLazerAsync(player, """{"mods":[{"acronym":"RX"}],"statistics":{"great":290,"ok":10}}""", passed: true);
        await InsertLazerAsync(player, """{"mods":[{"acronym":"RX"}],"statistics":{"great":50,"miss":3}}""", passed: false);
        await InsertLazerAsync(player, """{"mods":[{"acronym":"AP"}],"statistics":{"great":300}}""", passed: true);
        Assert.Equal(3, await import.TickAsync());
        Assert.Equal(0, await import.TickAsync()); // not taken twice

        var scores = new ScoreRepository(NewTomYumContext());
        var best = await scores.GetPersonalBestAsync(player, "md5-100", GameMode.RelaxOffset);
        Assert.NotNull(best);
        Assert.Equal((123.0, 290, 10, (int)Mods.Relax), (best!.Pp, best.Count300, best.Count100, best.Mods));
        Assert.True(best.FromLazer);   // shown as a lazer play (no Classic mod)
        Assert.True(calculator.LastLazer);

        // The website shows the play's pp, unranked so it never counts toward vanilla totals.
        var row = await NewOsuWebContext().Scores.AsNoTracking().SingleAsync(s => s.Id == best.OsuWebScoreId);
        Assert.Equal((123f, false), (row.Pp, row.Ranked));

        // And the perfect_timing RX play was forced to ranked = 0 and pp = NULL on osu-web, excluded from RX boards/totals.
        var unrankedRow = await NewOsuWebContext().Scores.AsNoTracking().SingleAsync(s => s.Data.Contains("perfect_timing"));
        Assert.Equal(((float?)null, false), (unrankedRow.Pp, unrankedRow.Ranked));

        // Autopilot: its own leaderboard and stats.
        var autopilot = await scores.GetPersonalBestAsync(player, "md5-100", GameMode.AutopilotOffset);
        Assert.Equal(((int)Mods.Autopilot, true), (autopilot!.Mods, autopilot.FromLazer));
        Assert.Equal(1, (await new UserStatsRepository(NewTomYumContext()).GetAsync(player, GameMode.AutopilotOffset))!.PlayCount);

        var stats = await new UserStatsRepository(NewTomYumContext()).GetAsync(player, GameMode.RelaxOffset);
        Assert.Equal(2, stats!.PlayCount);
        Assert.InRange(stats.Pp, 123, 124); // the play, plus osu!'s small bonus for the number of plays
        Assert.Null(await new UserStatsRepository(NewTomYumContext()).GetAsync(player, 0)); // vanilla untouched
    }

    private Task InsertLazerAsync(int userId, string data, bool passed, bool ranked = false, double? pp = null) => ExecuteAsync($$"""
        INSERT INTO scores (user_id, ruleset_id, beatmap_id, preserve, ranked, `rank`, passed, accuracy, max_combo, total_score, data, pp, ended_at)
        VALUES ({{userId}}, 0, 100, 1, {{(ranked ? 1 : 0)}}, '{{(passed ? "S" : "F")}}', {{(passed ? 1 : 0)}}, 0.98, 400, 900000, '{{data}}', {{(pp is { } p ? p.ToString(System.Globalization.CultureInfo.InvariantCulture) : "NULL")}}, UTC_TIMESTAMP())
        """);

    private sealed class FixedBackendRegistry(IPerformanceCalculator backend) : IPerformanceBackendRegistry
    {
        public IPerformanceCalculator Resolve(string name) => backend;
    }

    private sealed class FixedPp : IPerformanceCalculator
    {
        public bool LastLazer { get; private set; }

        public Task<double> CalculateAsync(PerformanceRequest request, CancellationToken cancellationToken = default)
        {
            LastLazer = request.Lazer;
            return Task.FromResult(123.0);
        }
    }
}

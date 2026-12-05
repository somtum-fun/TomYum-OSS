using System.Globalization;
using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TomYum.Bancho;
using TomYum.Domain.Entities;
using TomYum.Domain.Enums;
using TomYum.Domain.Repositories;
using TomYum.Domain.Services;
using TomYum.Performance;
using TomYum.Persistence;
using TomYum.Persistence.OsuWeb;
using TomYum.Persistence.Repositories;
using TomYum.Server.Admin;
using TomYum.Server.Bancho;
using TomYum.Server.Beatmaps;
using TomYum.Server.Tests.OsuWeb;
using Xunit;

namespace TomYum.Server.Tests.Beatmaps;

/// <summary>
/// Unit tests (no external database required) for <see cref="AiMapDetector"/>, upload auto-marking,
/// and status change guards (<see cref="BeatmapStatusChanger"/>, <see cref="MapCommands"/>, <see cref="AdminEndpoints"/>).
/// </summary>
public sealed class AiMapDetectorTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "tomyum-ai-unit-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Theory]
    [InlineData("osu!dreamer", null, null, null, null, "osu!dreamer")]
    [InlineData("Mapper", "osu!dreamer model", null, null, null, "osu!dreamer")]
    [InlineData("Mapper", "Hard", "jpop osu_dreamer anime", null, null, "osu!dreamer")]
    [InlineData("Mapper", "Hard", null, "osudreamer", null, "osu!dreamer")]
    [InlineData("Mapperatorinator", "Insane", null, null, null, "Mapperatorinator")]
    [InlineData("Mapper", "Hard", "cfg_scale=2.0 temperature=0.9", null, null, "Mapperatorinator")]
    [InlineData("Mapper", "Hard", "lookback=16 timing_leniency=5 seed=42", null, null, "Mapperatorinator")]
    [InlineData("Mapper", "Hard", "lookahead=8 in_context=1 descriptors=jump negative_descriptors=stream mapper_id=55", null, null, "Mapperatorinator")]
    [InlineData("Mapper", "Hard", null, null, "Generated with cfg_scale=1.5 and mapper_id=1234", "Mapperatorinator")]
    [InlineData("Melokai", "Normal", null, null, null, "Melokai")]
    [InlineData("Mapper", "Normal", null, null, "made with DanceGAI v2", "DanceGAI")]
    [InlineData("Mapper", "Normal", "rock suno pop", null, null, "Suno")]
    [InlineData("Mapper", "Normal", "sunoai", null, null, "Suno")]
    [InlineData("Mapper", "Normal", null, "https://suno.ai/song/1234", null, "Suno")]
    [InlineData("Mapper", "Normal", "electronic udio synth", null, null, "Udio")]
    [InlineData("Mapper", "Normal", null, "https://www.udio.com/songs/abcd", null, "Udio")]
    public void AiMapDetector_FindsGeneratorMarks(
        string? creator, string? version, string? tags, string? source, string? comment, string expectedTool)
    {
        var hit = AiMapDetector.Detect(
            creator,
            version is null ? null : [version],
            tags,
            source,
            comment is null ? null : [comment]);

        Assert.NotNull(hit);
        Assert.StartsWith(expectedTool, hit, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Mapper", "Insane", "anime opening pop", "Original", "Background and Video events")]
    [InlineData("Mapper", "Normal", "audio", "audio", null)]
    [InlineData("Mapper", "Normal", "studio", "studio", null)]
    [InlineData("Mapper", "Normal", "claudio", "claudio", null)]
    [InlineData("Mapper", "Normal", "tsuno", "tsuno", null)]
    [InlineData("Mapper", "Normal", "fl_studio audio_edit sunohara", "https://audio.com/track/1", null)]
    [InlineData("Mapper", "Normal", "flstudio.com", "https://studio.com/song", null)]
    [InlineData("Mapper", "Normal", "seed=1", null, null)]
    [InlineData("Mapper", "Normal", "seed=1 seed=2", null, null)]
    [InlineData("Mapper", "Normal", "timing_temperature=0.8", null, null)]
    [InlineData("Mapper", "Normal", "negative_descriptors=jump", null, null)]
    [InlineData("Mapper", "Normal", "high temperature room", "temperature", "temperature is warm")]
    public void AiMapDetector_NeverFalsePositivesOnNormalWordsOrSingleKey(
        string? creator, string? version, string? tags, string? source, string? comment)
    {
        var hit = AiMapDetector.Detect(
            creator,
            version is null ? null : [version],
            tags,
            source,
            comment is null ? null : [comment]);

        Assert.Null(hit);
    }

    [Fact]
    public void AiMapDetector_ReadsOsuFileCommentsAcrossDifficulties()
    {
        var clean = OsuFileText.Parse(Encoding.UTF8.GetBytes(AiBeatmapTestHelpers.Osu("Normal", tags: "audio studio claudio tsuno")));
        Assert.Null(AiMapDetector.Detect([clean]));

        var commented = OsuFileText.Parse(Encoding.UTF8.GetBytes(
            "// cfg_scale=2.5\n// temperature=0.85\n" + AiBeatmapTestHelpers.Osu("Insane")));
        var hit = AiMapDetector.Detect([clean, commented]);
        Assert.Equal("Mapperatorinator (generator settings in comments)", hit);
    }

    [Fact]
    public async Task Upload_AutoMarksAiDetails_AndSticksWhenTagsAreStripped()
    {
        var repository = new InMemoryBeatmapRepository();
        var users = new InMemoryUserRepository();
        var store = new CustomBeatmapStore(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [CustomBeatmapStore.PathKey] = Path.Combine(_directory, "beatmaps") })
            .Build());
        var files = new OsuFileCache(Path.Combine(_directory, "osu"), new HttpClient(new AiBeatmapTestHelpers.NoHttp()), NullLogger<OsuFileCache>.Instance);
        var importer = new CustomBeatmapImporter(repository, users, store, files, TimeProvider.System, NullLogger<CustomBeatmapImporter>.Instance);

        var uploaded = await importer.ImportAsync(AiBeatmapTestHelpers.Osz(("Normal", "suno pop", "Original")), uploaderId: 5);
        Assert.True((await repository.GetByIdAsync(uploaded.Difficulties[0].BeatmapId))!.Details?.AiGenerated);

        // Re-uploading with stripped tags keeps AiGenerated = true on both existing and newly added difficulties.
        var reuploaded = await importer.ImportAsync(
            AiBeatmapTestHelpers.Osz(("Normal", "clean tags", "Original"), ("Hard", "clean tags", "Original")),
            uploaderId: 5,
            updateSetId: uploaded.SetId);
        foreach (var diff in reuploaded.Difficulties)
            Assert.True((await repository.GetByIdAsync(diff.BeatmapId))!.Details?.AiGenerated);
    }

    [Fact]
    public async Task BeatmapStatusChanger_MapCommands_AndAdminEndpoint_BlockRankQualifyLoveOnAiSets_AndAllowApprovedOrPending()
    {
        var repository = new InMemoryBeatmapRepository();
        await repository.UpsertAsync(new Beatmap
        {
            Id = 10000000,
            SetId = 10000000,
            Md5 = new string('a', 32),
            Artist = "Artist",
            Title = "Song",
            Version = "Hard",
            Creator = "Mapper",
            Status = RankedStatus.Pending,
            Details = new BeatmapDetails { AiGenerated = true },
        });
        var users = new InMemoryUserRepository();
        users.Add(new User { Id = 2, Username = "Admin", SafeName = "admin", Privileges = UserPrivileges.Administrator });

        var beatmapService = new BeatmapService(new AiBeatmapTestHelpers.NoMapsApi());
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(beatmapService)
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IBeatmapRepository>(repository)
            .AddSingleton<IStaffLogRepository>(new NoOpStaffLog())
            .AddSingleton<IUserRepository>(users)
            .AddScoped<BeatmapStatusChanger>()
            .BuildServiceProvider();

        using var scope = services.CreateScope();
        var changer = scope.ServiceProvider.GetRequiredService<BeatmapStatusChanger>();

        foreach (var forbidden in new[] { RankedStatus.Qualified, RankedStatus.Ranked, RankedStatus.Loved })
        {
            var ex = await Assert.ThrowsAsync<BeatmapStatusException>(() => changer.ChangeAsync(10000000, forbidden, null, actorId: 2));
            Assert.Equal(BeatmapStatusChanger.AiStatusRefusal, ex.Message);
        }

        // Admin endpoint returns 422 for qualify/rank/love and 200 OK for approved/pending/graveyard.
        var adminCtx = new DefaultHttpContext();
        adminCtx.Request.Headers["X-Actor-Id"] = "2";
        foreach (var status in new[] { "qualified", "ranked", "loved" })
        {
            var res = await AdminEndpoints.ChangeStatusAsync(10000000, new StatusChangeRequest(status, null), changer, adminCtx, CancellationToken.None);
            Assert.Equal(StatusCodes.Status422UnprocessableEntity, ((IStatusCodeHttpResult)res).StatusCode);
        }

        var approvedRes = await AdminEndpoints.ChangeStatusAsync(10000000, new StatusChangeRequest("approved", null), changer, adminCtx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)approvedRes).StatusCode);
        Assert.Equal(RankedStatus.Approved, (await repository.GetByIdAsync(10000000))!.Status);

        // !map command refuses qualify/rank/love and allows approve/unrank/pending/graveyard.
        var npStore = new NowPlayingStore();
        npStore.Set(2, new NowPlaying(10000000, 10000000, 0, Mods.None));
        var mapCommands = new MapCommands(
            services.GetRequiredService<IServiceScopeFactory>(),
            beatmapService,
            npStore,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [BanchoHosts.DomainConfigKey] = "test.local" }).Build());
        var caller = new PlayerRegistry().Add(new BanchoPresence { UserId = 2, Username = "Admin" });

        foreach (var cmd in new[] { "qualify", "rank", "love" })
            Assert.Equal(BeatmapStatusChanger.AiStatusRefusal, await mapCommands.RunAsync(caller, [cmd]));

        Assert.Contains("→ pending.", await mapCommands.RunAsync(caller, ["unrank"]), StringComparison.Ordinal);
        Assert.Contains("→ approved.", await mapCommands.RunAsync(caller, ["approve"]), StringComparison.Ordinal);
        Assert.Equal(RankedStatus.Approved, (await repository.GetByIdAsync(10000000))!.Status);
        await repository.SetStatusAsync(10000000, RankedStatus.Qualified);
        Assert.Contains("→ pending.", await mapCommands.RunAsync(caller, ["graveyard"]), StringComparison.Ordinal);

        var ok = await AdminEndpoints.ChangeStatusAsync(10000000, new StatusChangeRequest("graveyard", null), changer, adminCtx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)ok).StatusCode);
    }

    private sealed class InMemoryBeatmapRepository : IBeatmapRepository
    {
        private readonly Dictionary<int, Beatmap> _maps = [];

        public Task<Beatmap?> GetByMd5Async(string md5, CancellationToken cancellationToken = default) =>
            Task.FromResult(_maps.Values.FirstOrDefault(b => b.Md5 == md5));

        public Task<Beatmap?> GetByIdAsync(int id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_maps.GetValueOrDefault(id));

        public Task<IReadOnlyList<Beatmap>> GetBySetAsync(int setId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Beatmap>>(_maps.Values.Where(b => b.SetId == setId).ToList());

        public Task<bool> SetStatusAsync(int beatmapId, RankedStatus status, CancellationToken cancellationToken = default)
        {
            if (!_maps.TryGetValue(beatmapId, out var map))
                return Task.FromResult(false);
            map.Status = status;
            map.StatusFrozen = true;
            return Task.FromResult(true);
        }

        public Task<bool> UnfreezeStatusAsync(int beatmapId, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task UpsertAsync(Beatmap beatmap, CancellationToken cancellationToken = default)
        {
            if (_maps.TryGetValue(beatmap.Id, out var existing)
                && existing.Details?.AiGenerated == true
                && beatmap.Details is { AiGenerated: null })
            {
                beatmap.Details.AiGenerated = true;
            }
            _maps[beatmap.Id] = beatmap;
            return Task.CompletedTask;
        }

        public Task<int> ReserveCustomSetIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_maps.Count == 0 ? Beatmap.CustomIdFloor : _maps.Values.Max(b => b.SetId) + 1);

        public Task<int> ReserveCustomBeatmapIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_maps.Count == 0 ? Beatmap.CustomIdFloor : _maps.Keys.Max() + 1);
    }

    private sealed class InMemoryUserRepository : IUserRepository
    {
        private readonly Dictionary<int, User> _users = [];

        public void Add(User user) => _users[user.Id] = user;

        public Task<User?> GetByIdAsync(int id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_users.GetValueOrDefault(id));

        public Task<User?> GetByUsernameAsync(string username, CancellationToken cancellationToken = default) =>
            Task.FromResult(_users.Values.FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase)));

        public Task<User?> GetBySafeNameAsync(string safeName, CancellationToken cancellationToken = default) =>
            Task.FromResult(_users.Values.FirstOrDefault(u => u.SafeName == safeName));

        public Task<bool> SafeNameExistsAsync(string safeName, CancellationToken cancellationToken = default) =>
            Task.FromResult(_users.Values.Any(u => u.SafeName == safeName));

        public Task<bool> EmailExistsAsync(string email, CancellationToken cancellationToken = default) =>
            Task.FromResult(_users.Values.Any(u => string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase)));

        public Task<User> AddAsync(User user, CancellationToken cancellationToken = default)
        {
            _users[user.Id] = user;
            return Task.FromResult(user);
        }

        public Task<User> UpdateAsync(User user, CancellationToken cancellationToken = default)
        {
            _users[user.Id] = user;
            return Task.FromResult(user);
        }

        public Task UpdateCountryAsync(int userId, string country, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoOpStaffLog : IStaffLogRepository
    {
        public Task AddAsync(StaffLogEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<StaffLogEntry>> ListAsync(StaffLogQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<StaffLogEntry>>([]);
    }
}

/// <summary>
/// MySQL integration tests against TomYum and osu-web schemas: mirroring <c>ai_generated</c>,
/// <c>beatmapset_events.type = 'ai_toggle'</c>, <c>!map</c> guards, and <c>osu!direct</c> default hiding.
/// </summary>
public sealed class AiBeatmapDatabaseTests : OsuWebDatabaseTest, IDisposable
{
    private const string PasswordMd5 = "5f4dcc3b5aa765d61d8327deb882cf99";
    private static readonly BcryptPasswordHasher Passwords = new();
    private static readonly string PasswordHash = Passwords.HashPassword(PasswordMd5);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "tomyum-ai-db-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [MySqlFact]
    public async Task Upload_AutoMarksAiSet_SticksOnCleanReupload_AndRespectsWebsiteUnmark()
    {
        await using var tomyum = await NewTomYumContextAsync();
        var users = new OsuWebUserRepository(NewOsuWebContext());
        var mapper = await users.AddAsync(NewUser("Mapper"));
        var (importer, repository, _) = NewImporter(tomyum, users);

        // Upload 1: Mapperatorinator settings in tags -> auto-marked on both TomYum and osu-web.
        var uploaded = await importer.ImportAsync(
            AiBeatmapTestHelpers.Osz(("Hard", "cfg_scale=2.0 temperature=0.9", "Original")),
            mapper.Id);

        var stored = await repository.GetByIdAsync(uploaded.Difficulties[0].BeatmapId);
        Assert.True(stored!.Details?.AiGenerated);
        Assert.Equal(1, await ScalarAsync<int>(AiBeatmapTestHelpers.Invariant($"SELECT ai_generated FROM osu_beatmapsets WHERE beatmapset_id = {uploaded.SetId}")));

        // Upload 2: Mapper strips the tags -> sticky rule keeps ai_generated = 1!
        var stripped = await importer.ImportAsync(
            AiBeatmapTestHelpers.Osz(("Hard", "clean pop", "Original"), ("Insane", "clean pop", "Original")),
            mapper.Id,
            updateSetId: uploaded.SetId);
        foreach (var diff in stripped.Difficulties)
            Assert.True((await repository.GetByIdAsync(diff.BeatmapId))!.Details?.AiGenerated);
        Assert.Equal(1, await ScalarAsync<int>(AiBeatmapTestHelpers.Invariant($"SELECT ai_generated FROM osu_beatmapsets WHERE beatmapset_id = {uploaded.SetId}")));

        // NAT+ unmarks it on osu-web (recording ai_toggle in beatmapset_events), then mapper re-uploads clean .osz: stays 0.
        await ExecuteAsync(AiBeatmapTestHelpers.Invariant($"UPDATE osu_beatmapsets SET ai_generated = 0 WHERE beatmapset_id = {uploaded.SetId}"));
        await ExecuteAsync(AiBeatmapTestHelpers.Invariant($"INSERT INTO beatmapset_events (beatmapset_id, user_id, type, created_at) VALUES ({uploaded.SetId}, {mapper.Id}, 'ai_toggle', UTC_TIMESTAMP())"));

        await importer.ImportAsync(
            AiBeatmapTestHelpers.Osz(("Hard", "clean pop", "Original"), ("Insane", "clean pop", "Original")),
            mapper.Id,
            updateSetId: uploaded.SetId);
        Assert.Equal(0, await ScalarAsync<int>(AiBeatmapTestHelpers.Invariant($"SELECT ai_generated FROM osu_beatmapsets WHERE beatmapset_id = {uploaded.SetId}")));

        // Re-uploading an .osz that still carries AI markers (Suno in source) re-marks it!
        await importer.ImportAsync(
            AiBeatmapTestHelpers.Osz(("Hard", "clean pop", "suno.ai")),
            mapper.Id,
            updateSetId: uploaded.SetId);
        Assert.Equal(1, await ScalarAsync<int>(AiBeatmapTestHelpers.Invariant($"SELECT ai_generated FROM osu_beatmapsets WHERE beatmapset_id = {uploaded.SetId}")));
    }

    [MySqlFact]
    public async Task EditorSubmission_AutoMarksAiSetOnOsuWeb()
    {
        await using var tomyum = await NewTomYumContextAsync();
        var users = new OsuWebUserRepository(NewOsuWebContext());
        var mapper = await users.AddAsync(NewUser("Mapper"));
        var (importer, repository, store) = NewImporter(tomyum, users);
        var sets = new CustomBeatmapSetRepository(NewTomYumContext());
        var submissions = new BeatmapSubmissions(sets, repository, store, importer, new RestrictedUsers(), TimeProvider.System, new OsuWebCustomSets(NewOsuWebContext()));

        var reserved = await submissions.ReserveAsync(mapper, null, [null], CustomBeatmapSet.Pending, strictIds: true);
        var osuBytes = Encoding.UTF8.GetBytes(AiBeatmapTestHelpers.Osu("Insane", tags: "udio electronic", beatmapId: reserved.BeatmapIds[0], setId: reserved.SetId));
        await submissions.UploadAsync(mapper, reserved.SetId, AiBeatmapTestHelpers.Zip(("Insane.osu", osuBytes), ("audio.mp3", [1, 2, 3])), "osu!(lazer)");

        Assert.Equal(1, await ScalarAsync<int>(AiBeatmapTestHelpers.Invariant($"SELECT ai_generated FROM osu_beatmapsets WHERE beatmapset_id = {reserved.SetId}")));
        Assert.True((await repository.GetByIdAsync(reserved.BeatmapIds[0]))!.Details?.AiGenerated);
    }

    [MySqlFact]
    public async Task StatusChanges_RefuseQualifyRankAndLoveOnAiSets_WhileAllowingApproveForBnAndNat()
    {
        await using var tomyum = await NewTomYumContextAsync();
        var users = new OsuWebUserRepository(NewOsuWebContext());
        var nat = await users.AddAsync(NewUser("NatMember"));
        var fullBn = await users.AddAsync(NewUser("FullBnMember"));
        await ExecuteAsync(AiBeatmapTestHelpers.Invariant($"INSERT INTO phpbb_user_group (group_id, user_id, group_leader, user_pending) SELECT group_id, {nat.Id}, 0, 0 FROM phpbb_groups WHERE identifier = 'nat'"));
        await ExecuteAsync(AiBeatmapTestHelpers.Invariant($"INSERT INTO phpbb_user_group (group_id, user_id, group_leader, user_pending) SELECT group_id, {fullBn.Id}, 0, 0 FROM phpbb_groups WHERE identifier = 'bng'"));

        var (importer, repository, _) = NewImporter(tomyum, users);
        var aiSet = await importer.ImportAsync(AiBeatmapTestHelpers.Osz(("Insane", "osu_dreamer", "Original")), nat.Id);
        var aiMapId = aiSet.Difficulties[0].BeatmapId;

        var beatmapService = new BeatmapService(new AiBeatmapTestHelpers.NoMapsApi());
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(beatmapService)
            .AddSingleton(TimeProvider.System)
            .AddScoped(_ => NewTomYumContext())
            .AddScoped(_ => NewOsuWebContext())
            .AddScoped<IBeatmapRepository>(sp => new OsuWebMirroringBeatmapRepository(
                new BeatmapRepository(sp.GetRequiredService<TomYumDbContext>()),
                new OsuWebBeatmapMirror(sp.GetRequiredService<OsuWebDbContext>()),
                sp.GetRequiredService<OsuWebDbContext>()))
            .AddScoped<IStaffLogRepository>(sp => new StaffLogRepository(sp.GetRequiredService<TomYumDbContext>()))
            .AddScoped<IUserRepository>(_ => new OsuWebUserRepository(NewOsuWebContext()))
            .AddScoped(_ => new OsuWebCommunity(NewOsuWebContext()))
            .AddScoped(sp => new BeatmapStatusChanger(
                beatmapService,
                sp.GetRequiredService<IBeatmapRepository>(),
                sp.GetRequiredService<IStaffLogRepository>(),
                TimeProvider.System,
                NullLogger<BeatmapStatusChanger>.Instance,
                osuWeb: sp.GetRequiredService<OsuWebDbContext>()))
            .BuildServiceProvider();

        var npStore = new NowPlayingStore();
        npStore.Set(nat.Id, new NowPlaying(aiMapId, aiSet.SetId, 0, Mods.None));
        npStore.Set(fullBn.Id, new NowPlaying(aiMapId, aiSet.SetId, 0, Mods.None));
        var mapCommands = new MapCommands(
            services.GetRequiredService<IServiceScopeFactory>(),
            beatmapService,
            npStore,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [BanchoHosts.DomainConfigKey] = "test.local" }).Build());
        var registry = new PlayerRegistry();
        var caller = registry.Add(new BanchoPresence { UserId = nat.Id, Username = nat.Username });
        var bnCaller = registry.Add(new BanchoPresence { UserId = fullBn.Id, Username = fullBn.Username });

        foreach (var command in new[] { "qualify", "rank", "love" })
            Assert.Equal(BeatmapStatusChanger.AiStatusRefusal, await mapCommands.RunAsync(caller, [command]));
        Assert.StartsWith("Only the NAT and admins rank directly.", await mapCommands.RunAsync(bnCaller, ["rank"]));

        using (var scope = services.CreateScope())
        {
            var changer = scope.ServiceProvider.GetRequiredService<BeatmapStatusChanger>();
            foreach (var forbidden in new[] { RankedStatus.Qualified, RankedStatus.Ranked, RankedStatus.Loved })
            {
                var ex = await Assert.ThrowsAsync<BeatmapStatusException>(() => changer.ChangeAsync(aiSet.SetId, forbidden, null, nat.Id));
                Assert.Equal(BeatmapStatusChanger.AiStatusRefusal, ex.Message);
            }
        }

        // Full BNs and NAT may grant Approved status to AI-generated beatmaps (maximum status).
        Assert.Contains("→ approved.", await mapCommands.RunAsync(bnCaller, ["approve"]), StringComparison.Ordinal);
        Assert.Equal(RankedStatus.Approved, (await repository.GetByIdAsync(aiMapId))!.Status);
        Assert.Equal(2, await ScalarAsync<int>(AiBeatmapTestHelpers.Invariant($"SELECT approved FROM osu_beatmapsets WHERE beatmapset_id = {aiSet.SetId}")));

        // Unranking / graveyarding an AI map still succeeds.
        Assert.Contains("→ pending.", await mapCommands.RunAsync(caller, ["unrank"]), StringComparison.Ordinal);
        await repository.SetStatusAsync(aiMapId, RankedStatus.Qualified);
        Assert.Contains("→ pending.", await mapCommands.RunAsync(caller, ["graveyard"]), StringComparison.Ordinal);
        Assert.Equal(RankedStatus.Pending, (await repository.GetByIdAsync(aiMapId))!.Status);

        // Once NAT+ unmarks ai_generated on osu-web, qualifying succeeds (while Full BN direct approve on human map is refused).
        await ExecuteAsync(AiBeatmapTestHelpers.Invariant($"UPDATE osu_beatmapsets SET ai_generated = 0 WHERE beatmapset_id = {aiSet.SetId}"));
        Assert.StartsWith("Only the NAT and admins rank directly.", await mapCommands.RunAsync(bnCaller, ["approve"]));
        Assert.Contains("→ qualified.", await mapCommands.RunAsync(caller, ["qualify"]), StringComparison.Ordinal);
    }

    [MySqlFact]
    public async Task DirectSearch_HidesAiSetsByDefault_UnlessAuthenticatedUserOptsIn()
    {
        await using var tomyum = await NewTomYumContextAsync();
        var users = new OsuWebUserRepository(NewOsuWebContext());
        var viewer = await users.AddAsync(NewUser("Viewer"));
        var optInViewer = await users.AddAsync(NewUser("OptInViewer"));
        await ExecuteAsync(AiBeatmapTestHelpers.Invariant($"INSERT INTO user_profile_customizations (user_id, options) VALUES ({viewer.Id}, '{{\"beatmapset_show_ai\":false}}')"));
        await ExecuteAsync(AiBeatmapTestHelpers.Invariant($"INSERT INTO user_profile_customizations (user_id, options) VALUES ({optInViewer.Id}, '{{\"beatmapset_show_ai\":true}}')"));

        var (importer, _, _) = NewImporter(tomyum, users);
        var normalSet = await importer.ImportAsync(AiBeatmapTestHelpers.Osz(("Normal", "rock pop", "Original")), viewer.Id);
        var aiSet = await importer.ImportAsync(AiBeatmapTestHelpers.Osz(("Hard", "mapperatorinator", "Original")), viewer.Id);

        var services = new ServiceCollection()
            .AddScoped(_ => NewTomYumContext())
            .AddScoped(_ => NewOsuWebContext())
            .AddScoped(_ => new OsuWebCustomSets(NewOsuWebContext()))
            .AddScoped<IUserRepository>(_ => new OsuWebUserRepository(NewOsuWebContext()))
            .AddSingleton<IPasswordHasher>(Passwords)
            .BuildServiceProvider();
        using var catalog = new CustomBeatmapCatalog(services.GetRequiredService<IServiceScopeFactory>());
        var options = Options.Create(new DirectOptions());
        var noHttp = new AiBeatmapTestHelpers.NoHttp();

        async Task<string> SearchAsync(string query)
        {
            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.QueryString = new QueryString("?" + query);
            var result = Assert.IsType<ContentHttpResult>(await DirectEndpoints.HandleSearchAsync(
                context, noHttp, options, catalog, new PlayerRegistry(), CancellationToken.None));
            return result.ResponseContent!.ReplaceLineEndings("\n");
        }

        // Unauthenticated -> hides AI set, shows normal set.
        var unauth = await SearchAsync("q=Song&r=4&m=-1&p=0");
        Assert.Contains(AiBeatmapTestHelpers.Invariant($"{normalSet.SetId}.osz|"), unauth, StringComparison.Ordinal);
        Assert.DoesNotContain(AiBeatmapTestHelpers.Invariant($"{aiSet.SetId}.osz|"), unauth, StringComparison.Ordinal);

        // Authenticated user with beatmapset_show_ai = false -> still hidden.
        var defaultUser = await SearchAsync($"u=Viewer&h={PasswordMd5}&q=Song&r=4&m=-1&p=0");
        Assert.Contains(AiBeatmapTestHelpers.Invariant($"{normalSet.SetId}.osz|"), defaultUser, StringComparison.Ordinal);
        Assert.DoesNotContain(AiBeatmapTestHelpers.Invariant($"{aiSet.SetId}.osz|"), defaultUser, StringComparison.Ordinal);

        // Opt-in user with wrong password -> not authenticated, still hidden.
        var badPassword = await SearchAsync("u=OptInViewer&h=00000000000000000000000000000000&q=Song&r=4&m=-1&p=0");
        Assert.DoesNotContain(AiBeatmapTestHelpers.Invariant($"{aiSet.SetId}.osz|"), badPassword, StringComparison.Ordinal);

        // Authenticated user with beatmapset_show_ai = true -> sees both sets!
        var optedIn = await SearchAsync($"u=OptInViewer&h={PasswordMd5}&q=Song&r=4&m=-1&p=0");
        Assert.Contains(AiBeatmapTestHelpers.Invariant($"{normalSet.SetId}.osz|"), optedIn, StringComparison.Ordinal);
        Assert.Contains(AiBeatmapTestHelpers.Invariant($"{aiSet.SetId}.osz|"), optedIn, StringComparison.Ordinal);
    }

    private (CustomBeatmapImporter Importer, IBeatmapRepository Repository, CustomBeatmapStore Store) NewImporter(TomYumDbContext tomyum, IUserRepository users)
    {
        var osuWeb = NewOsuWebContext();
        var repository = new OsuWebMirroringBeatmapRepository(new BeatmapRepository(tomyum), new OsuWebBeatmapMirror(osuWeb), osuWeb);
        var store = new CustomBeatmapStore(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [CustomBeatmapStore.PathKey] = Path.Combine(_directory, "beatmaps") })
            .Build());
        var files = new OsuFileCache(Path.Combine(_directory, "osu"), new HttpClient(new AiBeatmapTestHelpers.NoHttp()), NullLogger<OsuFileCache>.Instance);
        var calculator = new OfficialPerformanceCalculator(files, new MemoryCache(new MemoryCacheOptions()), NullLogger<OfficialPerformanceCalculator>.Instance);
        var importer = new CustomBeatmapImporter(
            repository,
            users,
            store,
            files,
            TimeProvider.System,
            NullLogger<CustomBeatmapImporter>.Instance,
            calculator,
            website: new OsuWebCustomSets(NewOsuWebContext()),
            sets: new CustomBeatmapSetRepository(NewTomYumContext()));
        return (importer, repository, store);
    }

    private static User NewUser(string name) => new()
    {
        Username = name,
        SafeName = User.MakeSafeName(name),
        Email = $"{name.ToLowerInvariant()}@x.dev",
        PasswordBcrypt = PasswordHash,
        Country = "nl",
    };
}

internal static class AiBeatmapTestHelpers
{
    public static byte[] Osz(params (string Version, string Tags, string Source)[] difficulties) =>
        Zip([.. difficulties.Select((d, i) => (d.Version + ".osu", Encoding.UTF8.GetBytes(Osu(d.Version, tags: d.Tags, source: d.Source, shift: i * 50)))),
             ("audio.mp3", new byte[] { 0xFF, 0xFB, 0x90, 0x00 })]);

    public static byte[] Zip(params (string Name, byte[] Bytes)[] entries)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in entries)
            {
                using var stream = archive.CreateEntry(name).Open();
                stream.Write(bytes);
            }
        }
        return output.ToArray();
    }

    public static string Osu(string version, string tags = "test words", string source = "", int shift = 0, int beatmapId = 0, int setId = -1)
    {
        var objects = new StringBuilder();
        for (var i = 0; i < 10; i++)
            objects.Append(Invariant($"{64 + (i % 4) * 128},192,{1000 + shift + i * 250},1,0,0:0:0:0:\n"));
        return $"""
            osu file format v14

            [General]
            AudioFilename: audio.mp3
            PreviewTime: 1000
            Mode: 0

            [Metadata]
            Title:Song
            Artist:Artist
            Creator:Mapper
            Version:{version}
            Source:{source}
            Tags:{tags}
            BeatmapID:{beatmapId.ToString(CultureInfo.InvariantCulture)}
            BeatmapSetID:{setId.ToString(CultureInfo.InvariantCulture)}

            [Difficulty]
            HPDrainRate:5
            CircleSize:4
            OverallDifficulty:8
            ApproachRate:9
            SliderMultiplier:1.4
            SliderTickRate:1

            [Events]
            //Background and Video events
            //Break Periods

            [TimingPoints]
            0,500,4,2,0,50,1,0

            [HitObjects]
            {objects}
            """.ReplaceLineEndings("\n");
    }

    public static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);

    public sealed class NoHttp : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
    }

    public sealed class NoMapsApi : IOsuApiClient
    {
        public bool SupportsSince => false;

        public Task<Beatmap?> GetByMd5Async(string md5, CancellationToken cancellationToken = default) => Task.FromResult<Beatmap?>(null);

        public Task<IReadOnlyList<Beatmap>> GetSetAsync(int setId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Beatmap>>([]);

        public Task<IReadOnlyList<Beatmap>> GetSinceAsync(DateTimeOffset since, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Beatmap>>([]);
    }
}

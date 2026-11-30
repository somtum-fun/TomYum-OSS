using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Configuration;
using TomYum.Bancho;
using TomYum.Domain.Entities;
using TomYum.Domain.Enums;
using TomYum.Domain.Repositories;
using TomYum.Domain.Services;
using TomYum.Server.Bancho;
using TomYum.Server.Beatmaps;
using Xunit;

namespace TomYum.Server.Tests.Beatmaps;

/// <summary>A leaderboard asks for its players' names (and countries) at once, not a player at a time.</summary>
public sealed class LeaderboardQueryTests
{
    private const string Md5 = "fedcba9876543210fedcba9876543210";

    [Theory]
    [InlineData("1")] // global
    [InlineData("4")] // country: a 1,000-deep board filtered by the viewer's country
    public async Task ABoardOfFiftyOfflinePlayers_AsksForTheirNamesOnce(string tab)
    {
        var inner = new InMemoryUserRepository();
        var hasher = new BcryptPasswordHasher();
        var viewer = await inner.AddAsync(new User { Username = "Viewer", SafeName = "viewer", Email = "v@x.dev", Country = "nl", PasswordBcrypt = "x" });
        var scores = new InMemoryScoreRepository();
        var players = new List<User>();
        for (var i = 0; i < 120; i++)
        {
            var player = await inner.AddAsync(new User
            {
                Username = $"Player{i}", SafeName = $"player{i}", Email = $"p{i}@x.dev", Country = i % 2 == 0 ? "nl" : "de", PasswordBcrypt = "x",
            });
            players.Add(player);
            await scores.AddAsync(new Score
            {
                UserId = player.Id, BeatmapId = 1, BeatmapMd5 = Md5, Mode = 0, ScoreValue = 1_000_000 - i, Grade = "A", Passed = true,
                Status = ScoreStatus.Best, SubmittedAt = DateTimeOffset.UtcNow,
            });
        }
        var users = CountingUsers.Wrap(inner, out var calls);

        var context = new DefaultHttpContext();
        context.Request.QueryString = QueryString.Create(new Dictionary<string, string?>
        {
            ["c"] = Md5, ["m"] = "0", ["mods"] = "0", ["v"] = tab, ["vv"] = "4", ["us"] = "Viewer", ["ha"] = "unused",
        });
        var result = await WebEndpoints.HandleGetScoresAsync(context, new ConfigurationBuilder().Build(), new BeatmapService(new OneMap()), scores, users,
            new PlayerRegistry(), hasher, new RestrictedUsers(), CancellationToken.None);
        var lines = ((ContentHttpResult)result).ResponseContent!.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        // Header, offset, title, rating, then 50 rows with the right names (country tab: only the Dutch players).
        var rows = lines.Skip(4).ToArray();
        Assert.Equal(50, rows.Length);
        var expected = (tab == "4" ? players.Where(p => p.Country == "nl") : players).Take(50).Select(p => p.Username).ToArray();
        Assert.Equal(expected, rows.Select(r => r.Split('|')[1]).ToArray());

        Assert.Equal(tab == "4" ? 2 : 1, calls.GetValueOrDefault(nameof(IUserRepository.GetNamesAsync))); // country: countries, then names
        Assert.True(calls.GetValueOrDefault(nameof(IUserRepository.GetByIdAsync)) <= 1, $"GetByIdAsync ran {calls.GetValueOrDefault(nameof(IUserRepository.GetByIdAsync))} times");
    }

    [Fact]
    public async Task OnlinePlayers_AreNamedFromTheirSessions()
    {
        var inner = new InMemoryUserRepository();
        var online = await inner.AddAsync(new User { Username = "Online", SafeName = "online", Email = "o@x.dev", Country = "nl", PasswordBcrypt = "x" });
        var scores = new InMemoryScoreRepository();
        await scores.AddAsync(new Score { UserId = online.Id, BeatmapId = 1, BeatmapMd5 = Md5, Mode = 0, ScoreValue = 5, Grade = "A", Passed = true, Status = ScoreStatus.Best, SubmittedAt = DateTimeOffset.UtcNow });
        var registry = new PlayerRegistry();
        registry.Add(new BanchoPresence { UserId = online.Id, Username = "OnlineNow" });
        var users = CountingUsers.Wrap(inner, out var calls);

        var context = new DefaultHttpContext();
        context.Request.QueryString = QueryString.Create(new Dictionary<string, string?> { ["c"] = Md5, ["m"] = "0", ["mods"] = "0", ["vv"] = "4" });
        var result = await WebEndpoints.HandleGetScoresAsync(context, new ConfigurationBuilder().Build(), new BeatmapService(new OneMap()), scores, users,
            registry, new BcryptPasswordHasher(), new RestrictedUsers(), CancellationToken.None);

        Assert.Contains("|OnlineNow|", ((ContentHttpResult)result).ResponseContent!, StringComparison.Ordinal);
        Assert.Equal(0, calls.GetValueOrDefault(nameof(IUserRepository.GetNamesAsync)));
    }

    /// <summary>An <see cref="IUserRepository"/> that counts its calls by member name.</summary>
    public class CountingUsers : DispatchProxy
    {
        private IUserRepository _inner = null!;
        private ConcurrentDictionary<string, int> _calls = null!;

        public static IUserRepository Wrap(IUserRepository inner, out ConcurrentDictionary<string, int> calls)
        {
            var proxy = Create<IUserRepository, CountingUsers>();
            var counting = (CountingUsers)(object)proxy;
            counting._inner = inner;
            counting._calls = calls = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            _calls.AddOrUpdate(targetMethod.Name, 1, (_, n) => n + 1);
            return targetMethod.Invoke(_inner, args);
        }
    }

    private sealed class OneMap : IOsuApiClient
    {
        public bool SupportsSince => false;

        public Task<Beatmap?> GetByMd5Async(string md5, CancellationToken cancellationToken = default) =>
            Task.FromResult<Beatmap?>(md5 == Md5
                ? new Beatmap { Id = 1, SetId = 1, Md5 = Md5, Status = RankedStatus.Ranked, Artist = "A", Title = "T", Version = "V", Creator = "C" }
                : null);

        public Task<IReadOnlyList<Beatmap>> GetSetAsync(int setId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Beatmap>>([]);

        public Task<IReadOnlyList<Beatmap>> GetSinceAsync(DateTimeOffset since, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Beatmap>>([]);
    }
}

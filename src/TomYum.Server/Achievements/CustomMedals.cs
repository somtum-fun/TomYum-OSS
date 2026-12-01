using System.Globalization;
using System.Text.Json;
using TomYum.Bancho;
using TomYum.Domain.Enums;
using TomYum.Domain.Repositories;
using TomYum.Persistence.OsuWeb;
using TomYum.Server.OsuWeb;

namespace TomYum.Server.Achievements;

/// <summary>
/// Custom medals: made by players on the website, approved by the medal team, and awarded here
/// (stable plays at submission, lazer plays after ppy's processor). Each has an unlock rule in
/// bancho.py's condition language (<see cref="MedalRule"/>) over one play, so medals made on bancho.py
/// keep working. A play can earn them when it passed, isn't autoplay, and the player isn't restricted,
/// on a map whose status the medal allows (ranked, approved, qualified and loved unless it says
/// otherwise). Relax and autopilot plays count, as on bancho.py; a rule can leave them out
/// (<c>not score.mods &amp; 128</c>). Only new plays count: approving a medal gives it to nobody.
/// </summary>
public sealed class CustomMedals : IDisposable
{
    /// <summary>How long the approved medals are kept before they're read again.</summary>
    public static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(1);

    /// <summary>Statuses a medal can be earned on unless it says (bancho.py's numbers: ranked, approved, qualified, loved).</summary>
    public static readonly IReadOnlySet<int> DefaultStatuses = new HashSet<int> { 2, 3, 4, 5 };

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<CustomMedals> _logger;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private IReadOnlyList<CustomMedal> _medals = [];
    private DateTime _readAt = DateTime.MinValue;

    /// <summary>A custom medal ready to judge plays.</summary>
    /// <param name="Medal">Its id, icon, name and description (as the built-in medals').</param>
    /// <param name="Rule">Its unlock rule.</param>
    /// <param name="Statuses">Map statuses it can be earned on.</param>
    public sealed record CustomMedal(Medal Medal, MedalRule Rule, IReadOnlySet<int> Statuses);

    public CustomMedals(IServiceScopeFactory scopes, ILogger<CustomMedals> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    /// <summary>Whether a play can earn custom medals at all (its map's status is checked per medal).</summary>
    /// <param name="passed">The play passed.</param>
    /// <param name="mods">Its mods.</param>
    /// <param name="restricted">The player is restricted.</param>
    /// <returns>True when it can.</returns>
    public static bool CanEarn(bool passed, Mods mods, bool restricted) =>
        passed && !restricted && (mods & Mods.Autoplay) == 0;

    /// <summary>The map statuses a medal's setting allows (its default for an empty or unreadable one).</summary>
    /// <param name="setting">Comma-separated status numbers, or null.</param>
    /// <returns>The statuses.</returns>
    public static IReadOnlySet<int> ParseStatuses(string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting))
            return DefaultStatuses;
        var statuses = new HashSet<int>();
        foreach (var part in setting.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var status))
                statuses.Add(status);
        }

        return statuses.Count > 0 ? statuses : DefaultStatuses;
    }

    /// <summary>The approved medals, read again when they're over a minute old.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The medals (the last ones read when the website can't be read).</returns>
    public async Task<IReadOnlyList<CustomMedal>> AllAsync(CancellationToken cancellationToken = default)
    {
        if (DateTime.UtcNow - _readAt < CacheDuration)
            return _medals;

        await _refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (DateTime.UtcNow - _readAt < CacheDuration)
                return _medals;

            await using var scope = _scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<OsuWebCustomMedals>() is not { } store)
                return _medals = [];

            var medals = new List<CustomMedal>();
            foreach (var row in await store.ApprovedAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!MedalRule.TryParse(row.Rule, out var rule, out var error))
                {
                    _logger.LogWarning("Custom medal {Id} ({Name}) has a rule TomYum can't read ({Error}); it's skipped.", row.AchievementId, row.Name, error);
                    continue;
                }

                var medal = new Medal(row.AchievementId, row.Slug, row.Name, row.Description, _ => false);
                medals.Add(new CustomMedal(medal, rule!, ParseStatuses(row.AllowedStatuses)));
            }

            _medals = medals;
            _readAt = DateTime.UtcNow;
            return medals;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Keep the last list; try again in a minute.
            _logger.LogWarning(ex, "Reading the custom medals failed; using the last ones read.");
            _readAt = DateTime.UtcNow;
            return _medals;
        }
        finally
        {
            _refresh.Release();
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _refresh.Dispose();

    /// <summary>Reads the medals again on the next play (after one is approved or changed).</summary>
    public void Invalidate() => _readAt = DateTime.MinValue;

    /// <summary>The medals changed (another of the cluster's nodes was told): read them again.</summary>
    public const string RefreshKind = "medals.refresh";

    /// <summary>
    /// Judges a stable play and records the medals it earns. The map's facts the play doesn't carry
    /// (BPM, CS, AR …) come from the website's copy of the map.
    /// </summary>
    /// <param name="achievements">TomYum's unlocks.</param>
    /// <param name="userId">The player.</param>
    /// <param name="play">The play (its map from TomYum's record of it).</param>
    /// <param name="stars">The play's star rating with its mods, asked for only when a medal could use it.</param>
    /// <param name="unlockedAt">When.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The medals newly earned.</returns>
    public async Task<IReadOnlyList<Medal>> AwardAsync(
        IUserAchievementRepository achievements,
        int userId,
        MedalPlay play,
        Func<CancellationToken, Task<double?>> stars,
        DateTime unlockedAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(achievements);
        ArgumentNullException.ThrowIfNull(play);
        ArgumentNullException.ThrowIfNull(stars);

        var medals = (await AllAsync(cancellationToken).ConfigureAwait(false))
            .Where(m => m.Statuses.Contains(play.Beatmap.Status))
            .ToList();
        if (medals.Count == 0)
            return [];

        var unlocked = await achievements.GetUnlockedIdsAsync(userId, cancellationToken).ConfigureAwait(false);
        medals.RemoveAll(m => unlocked.Contains(m.Medal.Id));
        if (medals.Count == 0)
            return [];

        var full = await CompleteAsync(play, await stars(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        var earned = new List<Medal>();
        foreach (var medal in medals.Where(m => Earns(m, full)))
        {
            if (await achievements.AddAsync(userId, medal.Medal.Id, unlockedAt, cancellationToken).ConfigureAwait(false))
                earned.Add(medal.Medal);
        }

        return earned;
    }

    /// <summary>
    /// Judges lazer plays the website has just processed (the website's own scores, not stable
    /// copies) and unlocks what they earn there and in TomYum. Returns how many medals were given.
    /// </summary>
    /// <param name="services">The round's scope.</param>
    /// <param name="scoreIds">The processed website scores.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>How many medals were given.</returns>
    public async Task<int> CheckLazerAsync(IServiceProvider services, IReadOnlyCollection<ulong> scoreIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(scoreIds);

        var medals = await AllAsync(cancellationToken).ConfigureAwait(false);
        if (medals.Count == 0 || scoreIds.Count == 0)
            return 0;
        if (services.GetService<OsuWebCustomMedals>() is not { } store
            || services.GetService<IUserAchievementRepository>() is not { } achievements
            || services.GetService<IUserRepository>() is not { } users)
            return 0;

        var given = 0;
        foreach (var score in await store.LazerScoresAsync(scoreIds, cancellationToken).ConfigureAwait(false))
        {
            var facts = LazerMedalJudge.Read(score.Data, (int)score.MaxCombo);
            if (!CanEarn(score.Passed, facts.Mods, restricted: false))
                continue;
            var user = await users.GetByIdAsync((int)score.UserId, cancellationToken).ConfigureAwait(false);
            if (user is null || user.IsRestricted)
                continue;

            var map = await store.BeatmapAsync((int)score.BeatmapId, cancellationToken).ConfigureAwait(false);
            var status = map is null ? 0 : StatusFromWebsite(map.Approved);
            var candidates = medals.Where(m => m.Statuses.Contains(status)).ToList();
            if (candidates.Count == 0)
                continue;
            var unlocked = await achievements.GetUnlockedIdsAsync(user.Id, cancellationToken).ConfigureAwait(false);
            candidates.RemoveAll(m => unlocked.Contains(m.Medal.Id));
            if (candidates.Count == 0)
                continue;

            var play = LazerPlay(score, facts, map, status);
            var earned = new List<Medal>();
            foreach (var medal in candidates.Where(m => Earns(m, play)))
            {
                if (await achievements.AddAsync(user.Id, medal.Medal.Id, DateTime.UtcNow, cancellationToken).ConfigureAwait(false))
                    earned.Add(medal.Medal);
            }

            if (earned.Count > 0 && services.GetService<OsuWebSync>() is { } sync)
            {
                await sync.MedalsUnlockedAsync(user.Id, earned, (int)score.BeatmapId, cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("Custom medals for {User} (lazer score {ScoreId}): {Medals}.", user.Username, score.ScoreId, string.Join(", ", earned.Select(m => m.Name)));
            }

            given += earned.Count;
        }

        return given;
    }

    /// <summary>Whether <paramref name="play"/> earns <paramref name="medal"/>; a rule that fails is logged and not met, so one bad medal can't stop the others.</summary>
    /// <param name="medal">The medal.</param>
    /// <param name="play">The play.</param>
    /// <returns>True when the play earns it.</returns>
    internal bool Earns(CustomMedal medal, MedalPlay play)
    {
        try
        {
            return medal.Rule.Matches(play);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Custom medal {Id} ({Name})'s rule failed on a play; it's skipped.", medal.Medal.Id, medal.Medal.Name);
            return false;
        }
    }

    /// <summary>bancho.py's status number for the website's (graveyard -2, wip -1, pending 0, ranked 1, approved 2, qualified 3, loved 4).</summary>
    /// <param name="approved">The website's status.</param>
    /// <returns>Pending 0, ranked 2, approved 3, qualified 4, loved 5.</returns>
    public static int StatusFromWebsite(int approved) => approved switch
    {
        1 => (int)RankedStatus.Ranked,
        2 => (int)RankedStatus.Approved,
        3 => (int)RankedStatus.Qualified,
        4 => (int)RankedStatus.Loved,
        _ => (int)RankedStatus.Pending,
    };

    /// <summary>A lazer play as a rule sees it (counts from the score's statistics, lazer's names).</summary>
    internal static MedalPlay LazerPlay(CustomMedalLazerScore score, LazerMedalFacts facts, CustomMedalBeatmap? map, int status)
    {
        ArgumentNullException.ThrowIfNull(score);
        ArgumentNullException.ThrowIfNull(facts);
        var counts = Statistics(score.Data);
        var mods = (long)facts.Mods;
        return new MedalPlay
        {
            Id = (long)score.ScoreId,
            Mods = mods,
            StarRating = map?.Stars ?? 0,
            Perfect = facts.FullCombo,
            MaxCombo = (int)score.MaxCombo,
            Pp = score.Pp,
            Accuracy = score.Accuracy * 100,
            Score = score.TotalScore,
            Count300 = counts.GetValueOrDefault("great"),
            Count100 = counts.GetValueOrDefault("ok"),
            Count50 = counts.GetValueOrDefault("meh"),
            CountMiss = counts.GetValueOrDefault("miss"),
            CountGeki = counts.GetValueOrDefault("perfect"),
            CountKatu = counts.GetValueOrDefault("good"),
            Grade = MedalPlay.GradeNumber(score.Grade),
            Passed = score.Passed,
            TimeElapsed = score.ElapsedSeconds * 1000,
            ModeVn = score.Ruleset,
            Mode = MedalPlay.ModeNumber(score.Ruleset, mods),
            Beatmap = map is null ? new MedalPlayBeatmap { Id = score.BeatmapId, Status = status } : Beatmap(map, status, fallback: null),
        };
    }

    private async Task<MedalPlay> CompleteAsync(MedalPlay play, double? stars, CancellationToken cancellationToken)
    {
        CustomMedalBeatmap? map = null;
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<OsuWebCustomMedals>() is { } store)
                map = await store.BeatmapAsync((int)play.Beatmap.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Reading map {BeatmapId} for custom medals failed; judging with what TomYum has.", play.Beatmap.Id);
        }

        return new MedalPlay
        {
            Id = play.Id,
            Mods = play.Mods,
            StarRating = stars ?? play.StarRating,
            Perfect = play.Perfect,
            MaxCombo = play.MaxCombo,
            Pp = play.Pp,
            Accuracy = play.Accuracy,
            Score = play.Score,
            Count300 = play.Count300,
            Count100 = play.Count100,
            Count50 = play.Count50,
            CountMiss = play.CountMiss,
            CountGeki = play.CountGeki,
            CountKatu = play.CountKatu,
            Grade = play.Grade,
            Passed = play.Passed,
            TimeElapsed = play.TimeElapsed,
            Rank = play.Rank,
            ModeVn = play.ModeVn,
            Mode = play.Mode,
            Beatmap = map is null ? play.Beatmap : Beatmap(map, play.Beatmap.Status, play.Beatmap),
        };
    }

    // The website's facts, with TomYum's status for a stable play (TomYum decides it there).
    private static MedalPlayBeatmap Beatmap(CustomMedalBeatmap map, int status, MedalPlayBeatmap? fallback) => new()
    {
        Id = map.BeatmapId,
        SetId = map.SetId,
        Artist = Pick(map.Artist, fallback?.Artist),
        Title = Pick(map.Title, fallback?.Title),
        Version = Pick(map.Version, fallback?.Version),
        Creator = Pick(map.Creator, fallback?.Creator),
        Status = status,
        Mode = map.Mode,
        Bpm = map.Bpm,
        Cs = map.Cs,
        Od = map.Od,
        Ar = map.Ar,
        Hp = map.Hp,
        Diff = map.Stars > 0 ? map.Stars : fallback?.Diff ?? 0,
        TotalLength = map.TotalLength > 0 ? map.TotalLength : fallback?.TotalLength ?? 0,
        IsDan = fallback?.IsDan ?? false,
    };

    private static string Pick(string value, string? fallback) => string.IsNullOrEmpty(value) ? fallback ?? string.Empty : value;

    private static Dictionary<string, int> Statistics(string? data)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(data))
            return counts;
        try
        {
            using var document = JsonDocument.Parse(data);
            if (document.RootElement.TryGetProperty("statistics", out var statistics) && statistics.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in statistics.EnumerateObject())
                {
                    if (property.Value.TryGetInt32(out var count))
                        counts[property.Name] = count;
                }
            }
        }
        catch (JsonException)
        {
            // No counts: rules on them see 0.
        }

        return counts;
    }
}

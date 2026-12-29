using System.Globalization;
using System.Net;
using System.Text.Json;
using TomYum.Domain.Entities;
using TomYum.Domain.Enums;

namespace TomYum.Server.Beatmaps;

/// <summary>Settings for the beatmap mirror asked before osu!'s API (section <c>Mirror</c>).</summary>
public sealed class MirrorOptions
{
    public const string SectionName = "Mirror";

    /// <summary>Whether map lookups ask the mirror first (default yes).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>A mirror with osu!'s v2 answers at <c>api/v2/b|s|md5/…</c> (catboy.best's API).</summary>
    public string Url { get; set; } = "https://catboy.best/";

    /// <summary>How many requests a minute this server makes to it.</summary>
    public int RequestsPerMinute { get; set; } = 120;

    /// <summary>
    /// How the server introduces itself; defaults to naming its website (catboy.best refuses
    /// anonymous clients, and ones whose link doesn't lead anywhere public).
    /// </summary>
    public string? UserAgent { get; set; }
}

/// <summary>
/// Map lookups from a beatmap mirror (catboy.best): the same data as osu!'s API v2, without using this
/// server's osu! API allowance, so imports (every map lazer asks about), stable's unknown maps and
/// map details mostly never reach osu!. Anything it doesn't know or can't answer right now comes back
/// null (or empty), and callers ask osu! instead (<see cref="MirrorFirstOsuApiClient"/>).
/// </summary>
/// <remarks>
/// catboy.best (Mino) allows 1200 units a minute (a lookup is 1) and bans for going over it again and
/// again (20 429s), for crawling metadata and for being used as a mirror. So: lookups only when a
/// player or staff need a map, at most <see cref="MirrorOptions.RequestsPerMinute"/> a minute; after a
/// 429 nothing until its Retry-After, after a 403 nothing for an hour; and jobs that go through many
/// sets (bulk imports, backfills) use osu! instead (<see cref="Bypass"/>).
/// </remarks>
public sealed class BeatmapMirror
{
    private readonly HttpClient _http;
    private readonly MirrorOptions _options;
    private readonly BeatmapMirrorPool _pool;
    private readonly ILogger<BeatmapMirror> _logger;

    public BeatmapMirror(HttpClient http, MirrorOptions options, BeatmapMirrorPool pool, ILogger<BeatmapMirror> logger)
    {
        _http = http;
        _options = options;
        _pool = pool;
        _logger = logger;
    }

    /// <summary>The DI key of the mirror's own pace.</summary>
    public const string PaceKey = "mirror";

    /// <summary>The server's introduction: <see cref="MirrorOptions.UserAgent"/>, else one naming <paramref name="site"/>.</summary>
    public static string UserAgentFor(MirrorOptions options, string site)
    {
        ArgumentNullException.ThrowIfNull(options);
        return string.IsNullOrWhiteSpace(options.UserAgent) ? $"TomYum/0.1 (osu! private server; +{site})" : options.UserAgent;
    }

    public bool IsEnabled => _options.Enabled;

    private static readonly AsyncLocal<bool> Bypassed = new();

    /// <summary>
    /// Until disposed, lookups on this flow skip the mirror (and go to osu!): for jobs that go through
    /// many sets, which the mirror counts as crawling.
    /// </summary>
    public static IDisposable Bypass()
    {
        var previous = Bypassed.Value;
        Bypassed.Value = true;
        return new Restore(previous);
    }

    private sealed class Restore(bool previous) : IDisposable
    {
        public void Dispose() => Bypassed.Value = previous;
    }

    public async Task<Beatmap?> GetByIdAsync(int beatmapId, CancellationToken cancellationToken = default)
    {
        if (beatmapId <= 0)
            return null;
        using var json = await GetAsync($"api/v2/b/{beatmapId}", cancellationToken).ConfigureAwait(false);
        return json is null ? null : await ParseOrFetchSetAsync(json.RootElement, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Beatmap?> GetByMd5Async(string md5, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(md5) || md5.Length != 32 || !md5.All(char.IsAsciiHexDigit))
            return null;
        using var json = await GetAsync($"api/v2/md5/{md5.ToLowerInvariant()}", cancellationToken).ConfigureAwait(false);
        if (json is null)
            return null;
        var map = await ParseOrFetchSetAsync(json.RootElement, cancellationToken).ConfigureAwait(false);
        return map is not null && string.Equals(map.Md5, md5, StringComparison.OrdinalIgnoreCase) ? map : null;
    }

    private async Task<Beatmap?> ParseOrFetchSetAsync(JsonElement map, CancellationToken cancellationToken)
    {
        if (ParseBeatmapWithSet(map) is { } withSet)
            return withSet;

        // Mirrors like osu.direct return flat difficulty JSON on /api/v2/b/{id} and /api/v2/md5/{md5}
        // without a nested set/beatmapset object; follow up on /api/v2/s/{setId} so artist/title/creator aren't blank.
        if (Int(map, "id") is > 0 and var id && Int(map, "beatmapset_id") is > 0 and var setId)
        {
            var setMaps = await GetSetAsync(setId, cancellationToken).ConfigureAwait(false);
            return setMaps.FirstOrDefault(b => b.Id == id);
        }
        return null;
    }

    public async Task<IReadOnlyList<Beatmap>> GetSetAsync(int setId, CancellationToken cancellationToken = default)
    {
        if (setId <= 0)
            return [];
        using var json = await GetAsync($"api/v2/s/{setId}", cancellationToken).ConfigureAwait(false);
        return json is null ? [] : ParseSet(json.RootElement);
    }

    /// <summary>The set as osu!'s API v2 describes it (nominators, featured artist track, …); null when unknown.</summary>
    public Task<JsonDocument?> GetSetJsonAsync(int setId, CancellationToken cancellationToken = default) =>
        setId <= 0 ? Task.FromResult<JsonDocument?>(null) : GetAsync($"api/v2/s/{setId}", cancellationToken);

    // Backfills can advance past a 404, but must resume after a transient outage.
    internal Task<JsonDocument?> GetSetForBackfillAsync(int setId, CancellationToken cancellationToken) =>
        GetAsync($"api/v2/s/{setId}", cancellationToken, requireAnswer: true);

    /// <summary>Every difficulty of a v2 beatmapset.</summary>
    internal static IReadOnlyList<Beatmap> ParseSet(JsonElement set) =>
        set.TryGetProperty("beatmaps", out var maps) && maps.ValueKind == JsonValueKind.Array
            ? [.. maps.EnumerateArray().Select(map => Parse(map, set)).Where(b => b.Id > 0 && b.SetId > 0)]
            : [];

    /// <summary>A v2 beatmap carrying its set (<c>set</c> or <c>beatmapset</c>).</summary>
    internal static Beatmap? ParseBeatmapWithSet(JsonElement map)
    {
        var set = map.TryGetProperty("set", out var s) && s.ValueKind == JsonValueKind.Object ? s
            : map.TryGetProperty("beatmapset", out var b) && b.ValueKind == JsonValueKind.Object ? b
            : default;
        if (set.ValueKind != JsonValueKind.Object)
            return null;
        var beatmap = Parse(map, set);
        return beatmap.Id > 0 && beatmap.SetId > 0 ? beatmap : null;
    }

    /// <summary>A v2 beatmap as this server's <see cref="Beatmap"/> (what the v1 API gave).</summary>
    internal static Beatmap Parse(JsonElement map, JsonElement set)
    {
        var ranked = Int(map, "ranked") ?? Int(set, "ranked") ?? 0;
        return new Beatmap
        {
            Md5 = String(map, "checksum") ?? string.Empty,
            Id = Int(map, "id") ?? 0,
            SetId = Int(map, "beatmapset_id") ?? Int(set, "id") ?? 0,
            Artist = String(set, "artist") ?? string.Empty,
            Title = String(set, "title") ?? string.Empty,
            Version = String(map, "version") ?? string.Empty,
            Creator = String(set, "creator") ?? string.Empty,
            Status = RankedStatusExtensions.FromOsuApi(ranked),
            OsuApiStatus = ranked,
            Mode = Int(map, "mode_int") ?? 0,
            StarRating = Double(map, "difficulty_rating") ?? 0,
            TotalLength = Int(map, "total_length") ?? 0,
            MaxCombo = Int(map, "max_combo") ?? 0,
            LastUpdate = Date(map, "last_updated") ?? Date(set, "last_updated") ?? DateTimeOffset.MinValue,
            Details = new BeatmapDetails
            {
                CircleSize = Float(map, "cs"),
                ApproachRate = Float(map, "ar"),
                OverallDifficulty = Float(map, "accuracy"),
                DrainRate = Float(map, "drain"),
                Bpm = Float(map, "bpm"),
                HitLength = Int(map, "hit_length"),
                CountCircles = Int(map, "count_circles"),
                CountSliders = Int(map, "count_sliders"),
                CountSpinners = Int(map, "count_spinners"),
                GenreId = Int(set, "genre_id") is > 0 and var genre ? genre : null,
                LanguageId = Int(set, "language_id") is > 0 and var language ? language : null,
                Source = String(set, "source"),
                Tags = String(set, "tags"),
                Video = Bool(set, "video"),
                Nsfw = Bool(set, "nsfw"),
                Storyboard = Bool(set, "storyboard"),
                ApprovedDate = Date(set, "ranked_date"),
                Offset = Int(set, "offset") is { } offset ? (short)Math.Clamp(offset, short.MinValue, short.MaxValue) : null,
                PackTags = set.ValueKind == JsonValueKind.Object && set.TryGetProperty("pack_tags", out var packs) && packs.ValueKind == JsonValueKind.Array
                    ? [.. packs.EnumerateArray().Select(p => p.GetString()).OfType<string>()]
                    : null,
            },
        };
    }

    // The first mirror that answers, by priority (BeatmapMirrorPool): one that refused, said "too many" or failed is
    // passed over for the next. A 404 is an answer (it doesn't know the map): osu! is asked instead.
    private async Task<JsonDocument?> GetAsync(string path, CancellationToken cancellationToken, bool requireAnswer = false)
    {
        if (Bypassed.Value)
        {
            if (requireAnswer)
                throw new HttpRequestException("Mirror lookup suspended.");
            return null;
        }
        foreach (var mirror in await _pool.LookupMirrorsAsync(cancellationToken).ConfigureAwait(false))
        {
            var pace = _pool.PaceFor(mirror);
            if (pace.IsPaused)
                continue;
            try
            {
                await pace.WaitAsync(cancellationToken).ConfigureAwait(false);
                using var response = await _http.GetAsync(new Uri(mirror.BaseUri, path), cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound)
                    return null;
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    // Each 429 is a warning (20 get the server banned at catboy.best): stop until it says.
                    var until = RetryAt(response) ?? DateTimeOffset.UtcNow.AddMinutes(1);
                    pace.Pause(until);
                    _pool.Report(mirror, "429 too many requests", until);
                    _logger.LogWarning("Beatmap mirror {Mirror}: too many requests; not asking it again until {Until:u}.", mirror.Name, until);
                    continue;
                }
                if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    var until = DateTimeOffset.UtcNow.AddHours(1);
                    pace.Pause(until);
                    _pool.Report(mirror, "403 refused", until);
                    _logger.LogWarning("Beatmap mirror {Mirror}: refused (403) for {Path}; not asking it for an hour.", mirror.Name, path);
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                {
                    _pool.Report(mirror, $"{(int)response.StatusCode} for {path}");
                    _logger.LogInformation("Beatmap mirror {Mirror}: {Status} for {Path}; trying the next.", mirror.Name, (int)response.StatusCode, path);
                    continue;
                }
                return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
            {
                _pool.Report(mirror, $"{ex.GetType().Name} for {path}");
                _logger.LogInformation(ex, "Beatmap mirror {Mirror}: {Path} failed; trying the next.", mirror.Name, path);
            }
        }
        if (requireAnswer)
            throw new HttpRequestException("No lookup mirror available.");
        return null;
    }

    internal static DateTimeOffset? RetryAt(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.Headers.RetryAfter is { } retry)
        {
            if (retry.Date is { } date)
                return date;
            if (retry.Delta is { } delta)
                return DateTimeOffset.UtcNow + delta;
        }
        return response.Headers.TryGetValues("Retry-After", out var values)
               && DateTimeOffset.TryParse(values.FirstOrDefault(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : null;
    }

    private static JsonElement? Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

    private static string? String(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static int? Int(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;

    private static double? Double(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.Number } value ? value.GetDouble() : null;

    private static float? Float(JsonElement element, string name) => Double(element, name) is { } number ? (float)number : null;

    private static bool? Bool(JsonElement element, string name) =>
        Property(element, name) is { } value && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    private static DateTimeOffset? Date(JsonElement element, string name) =>
        String(element, name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null;
}

/// <summary>
/// The osu! API client the server uses: the beatmap mirror first, osu!'s own API (through the shared
/// <see cref="OsuApiBudget"/>) for what the mirror doesn't know. Listing newly ranked maps stays with
/// osu! (the mirror has no such listing).
/// </summary>
public sealed class MirrorFirstOsuApiClient : IOsuApiClient
{
    private readonly BeatmapMirror _mirror;
    private readonly OsuApiClient _osu;

    public MirrorFirstOsuApiClient(BeatmapMirror mirror, OsuApiClient osu)
    {
        _mirror = mirror;
        _osu = osu;
    }

    public async Task<Beatmap?> GetByMd5Async(string md5, CancellationToken cancellationToken = default) =>
        await _mirror.GetByMd5Async(md5, cancellationToken).ConfigureAwait(false)
        ?? await _osu.GetByMd5Async(md5, cancellationToken).ConfigureAwait(false);

    public async Task<Beatmap?> GetByIdAsync(int beatmapId, CancellationToken cancellationToken = default) =>
        await _mirror.GetByIdAsync(beatmapId, cancellationToken).ConfigureAwait(false)
        ?? await _osu.GetByIdAsync(beatmapId, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<Beatmap>> GetSetAsync(int setId, CancellationToken cancellationToken = default) =>
        await _mirror.GetSetAsync(setId, cancellationToken).ConfigureAwait(false) is { Count: > 0 } fromMirror
            ? fromMirror
            : await _osu.GetSetAsync(setId, cancellationToken).ConfigureAwait(false);

    public Task<IReadOnlyList<Beatmap>> GetSinceAsync(DateTimeOffset since, CancellationToken cancellationToken = default) =>
        _osu.GetSinceAsync(since, cancellationToken);

    public bool SupportsSince => _osu.SupportsSince;
}

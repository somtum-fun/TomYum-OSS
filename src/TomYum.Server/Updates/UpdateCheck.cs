using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using StackExchange.Redis;
using TomYum.Plugins.Abstractions;
using TomYum.Server.Bancho;
using TomYum.Server.Plugins;

namespace TomYum.Server.Updates;

/// <summary>
/// The update check (section <c>Updates</c>): whether a newer TomYum release is out. Only GitHub is asked, for the
/// repository's latest release; nothing about this server is sent (the request names TomYum and its version, as
/// GitHub requires a User-Agent).
/// </summary>
public sealed class UpdateCheckOptions
{
    public const string SectionName = "Updates";

    /// <summary>Whether to look for new releases (default yes). False: GitHub is never contacted.</summary>
    public bool Check { get; set; } = true;

    /// <summary>Hours between checks (default 24; at least 1).</summary>
    public double IntervalHours { get; set; } = 24;

    /// <summary>The GitHub repository releases come from (<c>owner/name</c>).</summary>
    public string Repository { get; set; } = "somtum-fun/TomYum-OSS";
}

/// <summary>A release found on GitHub.</summary>
public sealed record UpdateRelease(string Version, string Url, bool IsSecurity, DateTimeOffset? PublishedAt);

/// <summary>
/// What the website's admin panel reads (Redis <see cref="UpdateChecker.AvailableKey"/>, JSON) while a newer release
/// is out; the key is removed once the server runs it.
/// </summary>
public sealed record UpdateNotice(string Current, string Latest, string Url, bool Security, DateTimeOffset? PublishedAt, DateTimeOffset CheckedAt);

/// <summary>
/// Looks for a newer TomYum release once a day (<see cref="UpdateCheckOptions"/>). When one is out: a warning in the
/// log, a notice in Redis for the website's admin panel, and <see cref="UpdateAvailableEvent"/> for plugins, once per
/// release. The first check waits a minute after startup; a failure (GitHub down, rate limited, offline) is logged at
/// debug level and never affects anything else.
/// </summary>
public sealed class UpdateChecker : BackgroundService
{
    /// <summary>The named HttpClient.</summary>
    public const string HttpClientName = "Updates";

    /// <summary>Redis: the <see cref="UpdateNotice"/> while a newer release is out.</summary>
    public const string AvailableKey = "tomyum:updates:available";

    /// <summary>Redis: the release last announced, so a restart doesn't announce it again.</summary>
    public const string AnnouncedKey = "tomyum:updates:announced";

    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(1);

    private readonly UpdateCheckOptions _options;
    private readonly IHttpClientFactory _http;
    private readonly string _currentVersion;
    private readonly IEventBus? _events;
    private readonly IConnectionMultiplexer? _redis;
    private readonly TimeProvider _time;
    private readonly ILogger<UpdateChecker> _logger;

    private string? _etag;
    private UpdateRelease? _lastRelease;
    private string? _announcedHere;
    private DateTimeOffset _notBefore;

    public UpdateChecker(UpdateCheckOptions options, IHttpClientFactory http, TomYumVersion version, TimeProvider time,
        ILogger<UpdateChecker> logger, IEventBus? events = null, IConnectionMultiplexer? redis = null)
        : this(options, http, version.Display, time, logger, events, redis)
    {
    }

    /// <summary>With the running version given (tests: the test host's own version isn't TomYum's).</summary>
    internal UpdateChecker(UpdateCheckOptions options, IHttpClientFactory http, string currentVersion, TimeProvider time,
        ILogger<UpdateChecker> logger, IEventBus? events = null, IConnectionMultiplexer? redis = null)
    {
        _options = options;
        _http = http;
        _currentVersion = currentVersion;
        _time = time;
        _logger = logger;
        _events = events;
        _redis = redis;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Check)
            return;

        var every = TimeSpan.FromHours(Math.Max(1, _options.IntervalHours));

        try
        {
            await Task.Delay(FirstCheckDelay, _time, stoppingToken).ConfigureAwait(false);

            while (!stoppingToken.IsCancellationRequested)
            {
                await CheckOnceAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(every, _time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// One check: asks GitHub, compares, and tells whoever should know. Returns the newer release, or null when this
    /// server is up to date or the answer couldn't be had. Never throws (except for cancellation).
    /// </summary>
    public async Task<UpdateRelease?> CheckOnceAsync(CancellationToken cancellationToken = default)
    {
        if (_time.GetUtcNow() < _notBefore)
            return null;

        UpdateRelease? latest;

        try
        {
            latest = await FetchLatestAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Update check: couldn't ask GitHub ({Message}).", ex.Message);
            return null;
        }

        if (latest is null)
            return null;

        var current = _currentVersion;

        if (!SemVersion.TryParse(latest.Version, out var latestVersion) || !SemVersion.TryParse(current, out var currentVersion)
            || latestVersion.CompareTo(currentVersion) <= 0)
        {
            await ClearNoticeAsync().ConfigureAwait(false);
            return null;
        }

        await AnnounceAsync(current, latest, cancellationToken).ConfigureAwait(false);
        return latest;
    }

    private async Task AnnounceAsync(string current, UpdateRelease latest, CancellationToken cancellationToken)
    {
        var notice = new UpdateNotice(current, latest.Version, latest.Url, latest.IsSecurity, latest.PublishedAt, _time.GetUtcNow());

        try
        {
            if (_redis is not null)
                await _redis.GetDatabase().StringSetAsync(AvailableKey, JsonSerializer.Serialize(notice, JsonOptions)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Update check: couldn't store the notice in Redis.");
        }

        if (await AlreadyAnnouncedAsync(latest.Version).ConfigureAwait(false))
            return;

        if (latest.IsSecurity)
        {
            _logger.LogWarning("TomYum {Latest} is out and fixes a SECURITY problem (this server runs {Current}): update soon. {Url}",
                latest.Version, current, latest.Url);
        }
        else
            _logger.LogWarning("TomYum {Latest} is out (this server runs {Current}): {Url}", latest.Version, current, latest.Url);

        if (_events is not null)
        {
            try
            {
                await _events.PublishAsync(new UpdateAvailableEvent(current, latest.Version, latest.Url, latest.IsSecurity, latest.PublishedAt),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Update check: a plugin failed on the update event.");
            }
        }
    }

    // Once per release: across restarts with Redis, once per process without it.
    private async Task<bool> AlreadyAnnouncedAsync(string version)
    {
        if (_announcedHere == version)
            return true;

        _announcedHere = version;

        if (_redis is null)
            return false;

        try
        {
            var previous = await _redis.GetDatabase().StringGetSetAsync(AnnouncedKey, version).ConfigureAwait(false);
            return previous == version;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Update check: couldn't read the last announced release from Redis.");
            return false;
        }
    }

    private async Task ClearNoticeAsync()
    {
        if (_redis is null)
            return;

        try
        {
            await _redis.GetDatabase().KeyDeleteAsync(AvailableKey).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Update check: couldn't clear the notice in Redis.");
        }
    }

    // GitHub's latest release (drafts and pre-releases are left out by GitHub); while a repository has no releases,
    // the highest version tag.
    private async Task<UpdateRelease?> FetchLatestAsync(CancellationToken cancellationToken)
    {
        var client = _http.CreateClient(HttpClientName);
        var repository = _options.Repository.Trim().Trim('/');

        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repository}/releases/latest");
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("TomYum", SafeVersion(_currentVersion)));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        if (_etag is not null)
            request.Headers.TryAddWithoutValidation("If-None-Match", _etag);

        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotModified)
            return _lastRelease;

        if (IsRateLimited(response))
        {
            _notBefore = RateLimitReset(response) ?? _time.GetUtcNow().AddHours(1);
            _logger.LogDebug("Update check: GitHub's rate limit is reached; next try after {NotBefore:u}.", _notBefore);
            return null;
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
            return await LatestTagAsync(client, repository, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogDebug("Update check: GitHub answered {Status}.", (int)response.StatusCode);
            return null;
        }

        // Sent back as GitHub gave it: a 304 then costs nothing against the rate limit.
        _etag = response.Headers.ETag?.ToString();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;

        var tag = root.TryGetProperty("tag_name", out var tagName) ? tagName.GetString() : null;
        if (string.IsNullOrWhiteSpace(tag))
            return null;

        var name = root.TryGetProperty("name", out var n) ? n.GetString() : null;
        var body = root.TryGetProperty("body", out var b) ? b.GetString() : null;
        var url = root.TryGetProperty("html_url", out var u) && u.GetString() is { Length: > 0 } link
            ? link
            : $"https://github.com/{repository}/releases";
        DateTimeOffset? published = root.TryGetProperty("published_at", out var p) && p.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(p.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : null;

        _lastRelease = new UpdateRelease(VersionOf(tag), url, IsSecurityRelease(name, body), published);
        return _lastRelease;
    }

    private async Task<UpdateRelease?> LatestTagAsync(HttpClient client, string repository, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repository}/tags?per_page=50");
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("TomYum", SafeVersion(_currentVersion)));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (IsRateLimited(response))
        {
            _notBefore = RateLimitReset(response) ?? _time.GetUtcNow().AddHours(1);
            return null;
        }

        if (!response.IsSuccessStatusCode)
            return null;

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

        SemVersion? best = null;
        string? bestTag = null;

        foreach (var item in json.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("name", out var nameElement) && nameElement.GetString() is { } tag
                && SemVersion.TryParse(VersionOf(tag), out var version) && version.Prerelease.Length == 0
                && (best is null || version.CompareTo(best) > 0))
            {
                best = version;
                bestTag = tag;
            }
        }

        return bestTag is null
            ? null
            : new UpdateRelease(VersionOf(bestTag), $"https://github.com/{repository}/blob/main/CHANGELOG.md", false, null);
    }

    /// <summary>A release is a security one when its title says <c>[security]</c> or its notes have a Security section.</summary>
    public static bool IsSecurityRelease(string? name, string? body) =>
        (name ?? string.Empty).Contains("[security]", StringComparison.OrdinalIgnoreCase)
        || (body ?? string.Empty).Split('\n').Any(line => line.TrimStart().StartsWith('#')
                                                          && line.TrimStart('#', ' ', '\t').TrimEnd().Equals("Security", StringComparison.OrdinalIgnoreCase));

    /// <summary><c>v1.0.3</c> → <c>1.0.3</c>.</summary>
    public static string VersionOf(string tag) =>
        tag.Length > 1 && (tag[0] == 'v' || tag[0] == 'V') && char.IsAsciiDigit(tag[1]) ? tag[1..] : tag;

    private static bool IsRateLimited(HttpResponseMessage response) =>
        (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        && response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.FirstOrDefault() == "0";

    private static DateTimeOffset? RateLimitReset(HttpResponseMessage response) =>
        response.Headers.TryGetValues("X-RateLimit-Reset", out var values)
        && long.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;

    // The version as a User-Agent product token allows it (letters, digits, dots and dashes; no "+commit").
    private static string SafeVersion(string version) =>
        new string(version.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-').ToArray()) is { Length: > 0 } v ? v : "0";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}

/// <summary>A Semantic Versioning 2.0 version, enough to compare releases (build metadata ignored).</summary>
public sealed class SemVersion
{
    public int Major { get; }

    public int Minor { get; }

    public int Patch { get; }

    /// <summary>The pre-release part (<c>dev</c>, <c>rc.1</c>), empty for a release.</summary>
    public string Prerelease { get; }

    private SemVersion(int major, int minor, int patch, string prerelease)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        Prerelease = prerelease;
    }

    public static bool TryParse(string? text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SemVersion? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var core = text.Trim();
        var plus = core.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0)
            core = core[..plus];

        var prerelease = string.Empty;
        var dash = core.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0)
        {
            prerelease = core[(dash + 1)..];
            core = core[..dash];
        }

        var parts = core.Split('.');
        if (parts.Length is < 1 or > 3)
            return false;

        var numbers = new int[3];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
                return false;
        }

        version = new SemVersion(numbers[0], numbers[1], numbers[2], prerelease);
        return true;
    }

    /// <summary>Negative when this is older than <paramref name="other"/>, positive when newer, 0 when the same.</summary>
    public int CompareTo(SemVersion? other)
    {
        if (other is null)
            return 1;

        var byNumbers = (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch));
        if (byNumbers != 0)
            return byNumbers;

        // A release is newer than any pre-release of the same version (1.0.0 > 1.0.0-dev).
        if (Prerelease.Length == 0 || other.Prerelease.Length == 0)
            return other.Prerelease.Length.CompareTo(Prerelease.Length) switch { > 0 => 1, < 0 => -1, _ => 0 };

        var mine = Prerelease.Split('.');
        var theirs = other.Prerelease.Split('.');
        for (var i = 0; i < Math.Min(mine.Length, theirs.Length); i++)
        {
            var aNumeric = int.TryParse(mine[i], NumberStyles.None, CultureInfo.InvariantCulture, out var a);
            var bNumeric = int.TryParse(theirs[i], NumberStyles.None, CultureInfo.InvariantCulture, out var b);
            var result = (aNumeric, bNumeric) switch
            {
                (true, true) => a.CompareTo(b),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(mine[i], theirs[i]),
            };
            if (result != 0)
                return Math.Sign(result);
        }

        return mine.Length.CompareTo(theirs.Length);
    }

    public override string ToString() => Prerelease.Length == 0 ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{Prerelease}";
}

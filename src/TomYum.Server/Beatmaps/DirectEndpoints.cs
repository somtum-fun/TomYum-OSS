using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TomYum.Bancho;
using TomYum.Domain.Entities;
using TomYum.Domain.Repositories;
using TomYum.Domain.Services;
using TomYum.Persistence.OsuWeb;
using TomYum.Server.Bancho;

namespace TomYum.Server.Beatmaps;

/// <summary>
/// osu!Direct in-game beatmap browser endpoints. Proxies search and set-info requests to a
/// mino.pw-compatible beatmap mirror and redirects downloads to that mirror. All three
/// responses use the pipe-delimited plain-text format the osu!stable client expects.
/// Custom (uploaded) sets are served from this server instead (<see cref="CustomBeatmapStore"/>).
/// </summary>
public static partial class DirectEndpoints
{
    // Named HttpClient key used throughout this class.
    internal const string HttpClientName = "BeatmapMirror";

    public static void MapDirect(this IEndpointRouteBuilder app, params string[] hosts)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet("/web/osu-search.php", HandleSearchAsync)
            .RequireHost(hosts);

        app.MapGet("/web/osu-search-set.php", HandleSearchSetAsync)
            .RequireHost(hosts);

        // Download redirect — no host restriction so clients that hit the osu. subdomain
        // for /d/ still get the redirect. If the deployment needs host filtering, add hosts.
        // "/d/123n" is the set without its video (builds from b699 on).
        app.MapGet("/d/{setId}", HandleDownloadForClientAsync)
            .RequireRateLimiting(AddressLimits.Downloads);

        // One difficulty's .osu file, like osu.ppy.sh/osu/{id}: ppy's score processor reads maps
        // from here (BEATMAP_DOWNLOAD_PATH), so custom maps (whose files are only in TomYum's
        // .osu cache) get pp too. It's called by the compose service name (http://server:8080), so
        // only such internal hosts get an answer (IsInternalCaller): every id asked for is fetched
        // from osu! and kept, which nobody outside should be able to make the server do.
        app.MapGet("/osu/{beatmapId:int}", HandleOsuFileAsync);

        // Custom sets' covers, where the website links them (Caddy sends these paths here; the
        // official sets' covers are on ppy's asset server).
        app.MapGet("/uploads/default/beatmaps/{setId:int}/covers/{file}", HandleCover);
        // …and their audio preview (the website's player; the fork links custom sets here).
        app.MapGet("/uploads/default/beatmaps/{setId:int}/preview.mp3", (int setId, CustomBeatmapStore store, HttpContext context) =>
        {
            if (setId < Beatmap.CustomIdFloor || store.PreviewPath(setId) is not { } path)
                return Results.NotFound();
            NoCache(context);
            return Results.File(path, "audio/mpeg", enableRangeProcessing: true);
        });
    }

    internal static IResult HandleCover(int setId, string file, CustomBeatmapStore store)
    {
        if (setId < Beatmap.CustomIdFloor || !file.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
            return Results.NotFound();
        var size = file[..^4];
        var path = size is "raw" or "fullsize" ? store.BackgroundPath(setId) : store.CoverPath(setId, size);
        return path is null ? Results.NotFound() : Results.File(path, ContentTypeOf(path));
    }

    private static string ContentTypeOf(string path) =>
        path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";

    /// <summary>
    /// Whether a request came directly from the server's own network: a loopback or private peer
    /// (not proxied through Caddy/Cloudflare), targeting a one-word compose host or private IP.
    /// </summary>
    internal static bool IsInternalCaller(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Headers.ContainsKey("CF-Connecting-IP")
            || request.Headers.ContainsKey("X-Forwarded-For")
            || request.Headers.ContainsKey("X-Real-IP")
            || request.Headers.ContainsKey("Forwarded"))
        {
            return false;
        }
        if (request.HttpContext.Connection.RemoteIpAddress is { } remote && !LoginIps.IsPrivate(remote))
            return false;
        var host = request.Host.Host;
        if (host.Length == 0)
            return false;
        if (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address))
            return !Admin.BadgeImages.IsPublic(address);
        return !host.Contains('.', StringComparison.Ordinal);
    }

    internal static async Task<IResult> HandleOsuFileAsync(HttpContext context, int beatmapId, TomYum.Performance.OsuFileCache files, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (beatmapId <= 0 || !IsInternalCaller(context.Request))
            return Results.NotFound();

        try
        {
            var bytes = await files.GetAsync(beatmapId, cancellationToken).ConfigureAwait(false);
            return Results.File(bytes, "text/plain; charset=utf-8", $"{beatmapId}.osu");
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            // Neither cached (a custom map) nor on osu.ppy.sh.
            return Results.NotFound();
        }
    }

    /// <summary>
    /// Maps a catch-all proxy for the <c>b.</c> subdomain onto <paramref name="hosts"/>.
    /// osu!stable requests thumbnails (<c>/thumb/{id}[l].jpg</c>), audio previews
    /// (<c>/preview/{id}.mp3</c>), and potentially other beatmap assets from this host.
    /// We forward every path straight to ppy's CDN (<c>b.ppy.sh</c>), mirroring the
    /// approach used by bancho.py's <c>map.py</c> domain.
    /// </summary>
    public static void MapBeatmapAssets(this IEndpointRouteBuilder app, params string[] hosts)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet("/{**path}", HandleBeatmapAsset)
            .RequireHost(hosts);
    }

    // ── /web/osu-search.php ────────────────────────────────────────────────────────────────

    internal static async Task<IResult> HandleSearchAsync(
        HttpContext context,
        IHttpClientFactory factory,
        IOptions<DirectOptions> opts,
        CustomBeatmapCatalog custom,
        PlayerRegistry players,
        CancellationToken cancellationToken)
    {
        var cfg = opts.Value;
        var withoutMania = HasNoMania(context.Request, players, await ElsewhereAsync(context.Request, players, cancellationToken).ConfigureAwait(false));

        // Query params the osu! client sends:
        //   r = status filter (0=ranked, 2=pending, 3=qualified, 4=all, 5=graveyard, 7=ranked (played), 8=loved)
        //   q = search text ("Newest", "Top Rated", "Most Played" are the tabs, not text; the
        //       client writes them with '+', which arrives here as a space)
        //   m = mode (-1=all, 0=osu!, 1=taiko, 2=catch, 3=mania)
        //   p = page number (0-indexed; 100 results per page)
        if (!int.TryParse(context.Request.Query["r"].ToString(), out var directStatus))
            directStatus = 4; // all
        var query = context.Request.Query["q"].ToString();
        var isTab = IsTab(query);
        if (!int.TryParse(context.Request.Query["m"].ToString(), out var mode))
            mode = -1;
        if (!int.TryParse(context.Request.Query["p"].ToString(), out var page))
            page = 0;
        page = Math.Clamp(page, 0, 1000);

        var qs = new StringBuilder("?amount=100&offset=");
        qs.Append((page * 100).ToString(CultureInfo.InvariantCulture));

        if (!isTab)
        {
            qs.Append("&query=");
            qs.Append(Uri.EscapeDataString(query));
        }

        if (mode != -1)
        {
            qs.Append("&mode=");
            qs.Append(mode.ToString(CultureInfo.InvariantCulture));
        }

        var mirrorStatus = ToMirrorStatus(directStatus);
        if (mirrorStatus is not null)
        {
            qs.Append("&status=");
            qs.Append(mirrorStatus.Value.ToString(CultureInfo.InvariantCulture));
        }

        var showAi = await ShowsAiAsync(context, custom, cancellationToken).ConfigureAwait(false);

        // Like the game's beatmap listing (the website's): only the sets this server has, its own and the osu! ones it
        // has imported, not the whole mirror's. 100 a page; 101 tells the client there are more.
        IReadOnlyList<CustomSet> local = await custom.SearchAsync(isTab ? null : query, mode == -1 ? null : mode, mirrorStatus, 101,
            includeImported: true, skip: page * 100, showAi: showAi, cancellationToken: cancellationToken).ConfigureAwait(false);
        var more = local.Count > 100;
        local = local.Take(100).ToList();
        if (withoutMania)
            local = local.Where(set => !IsManiaOnly(set.Maps.Select(b => b.Mode))).ToList();

        // Their maps' difficulty settings come from their .osu files: fetched for those not kept here yet.
        await custom.FetchMissingFilesAsync(local, TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);

        var lines = new StringBuilder();
        lines.AppendLine((more ? 101 : local.Count).ToString(CultureInfo.InvariantCulture));
        foreach (var set in local)
            lines.AppendLine(custom.ToDirectLine(set));
        return Results.Text(lines.ToString(), "text/plain");
    }

    private static readonly BcryptPasswordHasher DefaultPasswordHasher = new();

    /// <summary>
    /// Whether the authenticated osu!direct caller opted in to AI-generated beatmaps on the website
    /// (<c>user_profile_customizations.options.beatmapset_show_ai = true</c>).
    /// </summary>
    private static async Task<bool> ShowsAiAsync(HttpContext context, CustomBeatmapCatalog custom, CancellationToken cancellationToken)
    {
        var username = context.Request.Query["u"].ToString();
        var passwordMd5 = context.Request.Query["h"].ToString() is { Length: > 0 } h ? h : context.Request.Query["p"].ToString();
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(passwordMd5))
            return false;

        if (context.RequestServices?.GetService<IUserRepository>() is not null
            && context.RequestServices.GetService<OsuWebDbContext>() is not null)
        {
            return await ShowsAiInScopeAsync(context.RequestServices, username, passwordMd5, cancellationToken).ConfigureAwait(false);
        }

        await using var scope = custom.CreateAsyncScope();
        return await ShowsAiInScopeAsync(scope.ServiceProvider, username, passwordMd5, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> ShowsAiInScopeAsync(IServiceProvider services, string username, string passwordMd5, CancellationToken cancellationToken)
    {
        if (services.GetService<IUserRepository>() is not { } users || services.GetService<OsuWebDbContext>() is not { } osuWeb)
            return false;
        var passwords = services.GetService<IPasswordHasher>() ?? DefaultPasswordHasher;
        if (await users.GetByUsernameAsync(username, cancellationToken).ConfigureAwait(false) is not { } user
            || !await passwords.VerifyAsync(passwordMd5, user.PasswordBcrypt, cancellationToken).ConfigureAwait(false)
            || !await AccountAccess.CanAuthenticateAsync(user, services, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            return await osuWeb.Database.SqlQueryRaw<long>(
                    "SELECT COUNT(*) AS Value FROM user_profile_customizations WHERE user_id = {0} AND JSON_UNQUOTE(JSON_EXTRACT(options, '$.beatmapset_show_ai')) IN ('true', '1')",
                    user.Id)
                .SingleAsync(cancellationToken).ConfigureAwait(false) > 0;
        }
        catch (MySqlConnector.MySqlException ex) when (ex.ErrorCode == MySqlConnector.MySqlErrorCode.NoSuchTable)
        {
            return false;
        }
    }

    /// <summary>The mirror is down: this server's own sets still show, else the client's error.</summary>
    private static IResult MirrorFailed(IReadOnlyList<CustomSet> customSets, CustomBeatmapCatalog custom)
    {
        if (customSets.Count == 0)
            return Results.Text("-1\nFailed to retrieve beatmaps from the mirror.", "text/plain");
        var sb = new StringBuilder();
        sb.AppendLine(customSets.Count.ToString(CultureInfo.InvariantCulture));
        foreach (var set in customSets)
            sb.AppendLine(custom.ToDirectLine(set));
        return Results.Text(sb.ToString(), "text/plain");
    }

    // ── /web/osu-search-set.php ───────────────────────────────────────────────────────────

    internal static async Task<IResult> HandleSearchSetAsync(
        HttpContext context,
        IHttpClientFactory factory,
        IOptions<DirectOptions> opts,
        CustomBeatmapCatalog custom,
        PlayerRegistry players,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var cfg = opts.Value;
        // A build without osu!mania can't play a mania-only set: for it, there's no such set.
        var withoutMania = HasNoMania(context.Request, players, await ElsewhereAsync(context.Request, players, cancellationToken).ConfigureAwait(false));

        // Client sends exactly one of: s=<setId>, b=<mapId>, c=<md5>
        var setIdStr  = context.Request.Query["s"].ToString();
        var mapIdStr  = context.Request.Query["b"].ToString();
        var checksum  = context.Request.Query["c"].ToString();

        // Local DB first (both custom sets and already-imported official sets, matching osu-search.php) so
        // osu!direct popups, chat /np and osu://b/ links work immediately without failing on mirror 429s.
        int? parsedSet = int.TryParse(setIdStr, CultureInfo.InvariantCulture, out var s) && s > 0 ? s : null;
        int? parsedMap = int.TryParse(mapIdStr, CultureInfo.InvariantCulture, out var b) && b > 0 ? b : null;
        var parsedMd5 = setIdStr.Length == 0 && mapIdStr.Length == 0 && BeatmapService.IsMd5(checksum)
            ? checksum.ToLowerInvariant()
            : null;
        if (parsedSet is not null || parsedMap is not null || parsedMd5 is not null)
        {
            if (await custom.FindAsync(parsedSet, parsedMap, parsedMd5, includeImported: true, cancellationToken).ConfigureAwait(false) is { } local)
            {
                return withoutMania && IsManiaOnly(local.Maps.Select(m => m.Mode))
                    ? Results.Text(string.Empty, "text/plain")
                    : Results.Text(custom.ToDirectLine(local, withDifficulties: false), "text/plain");
            }
            if (parsedSet >= Beatmap.CustomIdFloor || parsedMap >= Beatmap.CustomIdFloor)
                return Results.Text(string.Empty, "text/plain");
        }

        // Not in local DB yet: resolve through IOsuApiClient (MirrorFirstOsuApiClient — paced lookup mirrors
        // in BeatmapMirrorPool with osu! API fallback), then DirectOptions.MirrorBaseUrl as last resort.
        var osuApi = services.GetService<IOsuApiClient>();
        int? setId = parsedSet;
        if (setId is null)
        {
            var repository = services.GetService<IBeatmapRepository>();
            if (parsedMap is { } mapId)
            {
                setId = (repository is null ? null : await repository.GetByIdAsync(mapId, cancellationToken).ConfigureAwait(false))?.SetId
                    ?? (osuApi is null ? null : (await osuApi.GetByIdAsync(mapId, cancellationToken).ConfigureAwait(false))?.SetId)
                    ?? await MirrorParentSetAsync(factory, cfg.MirrorBaseUrl + string.Format(CultureInfo.InvariantCulture, cfg.BeatmapPath, mapId), cancellationToken).ConfigureAwait(false);
            }
            else if (BeatmapService.IsMd5(checksum))
            {
                var lowerChecksum = checksum.ToLowerInvariant();
                setId = (repository is null ? null : await repository.GetByMd5Async(lowerChecksum, cancellationToken).ConfigureAwait(false))?.SetId
                    ?? (osuApi is null ? null : (await osuApi.GetByMd5Async(lowerChecksum, cancellationToken).ConfigureAwait(false))?.SetId)
                    ?? await MirrorParentSetAsync(factory, cfg.MirrorBaseUrl + string.Format(CultureInfo.InvariantCulture, cfg.ChecksumPath, lowerChecksum), cancellationToken).ConfigureAwait(false);
            }
        }
        if (setId is not { } foundSet || foundSet <= 0)
            return Results.Text(string.Empty, "text/plain");

        if (osuApi is not null)
        {
            var apiMaps = await osuApi.GetSetAsync(foundSet, cancellationToken).ConfigureAwait(false);
            if (apiMaps.Count > 0)
            {
                if (withoutMania && IsManiaOnly(apiMaps.Select(m => m.Mode)))
                    return Results.Text(string.Empty, "text/plain");
                var resolvedSet = CustomBeatmapCatalog.ToSet(apiMaps);
                if ((await custom.FrozenStatusesAsync([resolvedSet.SetId], cancellationToken).ConfigureAwait(false)).TryGetValue(resolvedSet.SetId, out var frozenStatus))
                    resolvedSet = resolvedSet with { Status = frozenStatus };
                return Results.Text(custom.ToDirectLine(resolvedSet, withDifficulties: false), "text/plain");
            }
        }
        var mirrorUrl = cfg.MirrorBaseUrl + string.Format(CultureInfo.InvariantCulture, cfg.SetPath, foundSet);

        JsonElement set;
        try
        {
            using var http = factory.CreateClient(HttpClientName);
            using var response = await http.GetAsync(mirrorUrl, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return Results.Text(string.Empty, "text/plain");

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            set = doc.RootElement.Clone();
        }
        catch (Exception)
        {
            return Results.Text(string.Empty, "text/plain");
        }

        if (withoutMania && IsManiaOnly(set))
            return Results.Text(string.Empty, "text/plain");

        var sid     = set.TryGetProperty("SetID",        out var sidp) ? sidp.GetInt32()    : 0;
        var artist  = SanitisePipeChar(set.TryGetProperty("Artist",  out var art) ? art.GetString() ?? "" : "");
        var title   = SanitisePipeChar(set.TryGetProperty("Title",   out var tit) ? tit.GetString() ?? "" : "");
        var creator = SanitisePipeChar(set.TryGetProperty("Creator", out var cre) ? cre.GetString() ?? "" : "");
        // The mirror's status as it is (1 ranked, 2 approved, 3 qualified, 4 loved), as in osu-search.php;
        // not the search filter's codes (ranked is 7 there, which every old build shows as pending).
        var status  = set.TryGetProperty("RankedStatus", out var rs) ? rs.GetInt32() : 0;
        var updated = set.TryGetProperty("LastUpdate",   out var lu)  ? lu.GetString() ?? "" : "";
        // A set staff ranked or loved here shows this server's status.
        if ((await custom.FrozenStatusesAsync([sid], cancellationToken).ConfigureAwait(false)).TryGetValue(sid, out var frozen))
            status = CustomBeatmapCatalog.ToApiStatus(frozen);

        // Wire format (bancho.py osu-search-set response):
        // {set_id}.osz|{artist}|{title}|{creator}|{status}|10.0|{last_update}|{set_id}|0|0|0|0|0
        return Results.Text(
            string.Create(CultureInfo.InvariantCulture,
                $"{sid}.osz|{artist}|{title}|{creator}|{status}|10.0|{updated}|{sid}|0|0|0|0|0"),
            "text/plain");
    }

    /// <summary>A difficulty's set on the mirror (its <c>ParentSetID</c>), or null when it doesn't know it.</summary>
    private static async Task<int?> MirrorParentSetAsync(IHttpClientFactory factory, string url, CancellationToken cancellationToken)
    {
        try
        {
            using var http = factory.CreateClient(HttpClientName);
            using var response = await http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return doc.RootElement.TryGetProperty("ParentSetID", out var parent) && parent.TryGetInt32(out var set) && set > 0 ? set : null;
        }
#pragma warning disable CA1031 // the mirror being down or answering oddly is "not found", as for the set lookup
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    // ── /d/{setId} ────────────────────────────────────────────────────────────────────────

    /// <summary>Named HttpClient for downloads passed through to old clients (a whole .osz takes a while).</summary>
    internal const string DownloadHttpClientName = "BeatmapMirrorDownload";

    /// <summary>
    /// A download for whoever asks (<c>/d/{set}</c>, or <c>/d/{set}n</c> without the video; <c>?u=</c> is the
    /// player when it's sent): <see cref="HandleDownload"/>, except that an old build (before 2016) can't
    /// follow a redirect to the mirror's HTTPS (no TLS 1.2 on .NET 2.0), so the file is fetched here and
    /// passed on. Old builds are told by the plain HTTP they come over (b476–b639 send no <c>?u=</c>, and
    /// b452's is malformed), or by the online player's build.
    /// </summary>
    internal static async Task<IResult> HandleDownloadForClientAsync(
        string setId,
        HttpContext context,
        IOptions<DirectOptions> opts,
        CustomBeatmapStore store,
        PlayerRegistry players,
        IHttpClientFactory factory,
        BeatmapMirrorPool mirrors,
        CancellationToken cancellationToken)
    {
        if (ParseDownloadId(setId) is not { } parsed)
            return Results.NotFound();
        var (id, noVideo) = parsed;

        var result = HandleDownload(id, context.Request, opts, store, noVideo, mirrors.DownloadMirror);
        var callerIp = LoginIps.ClientAddress(context);
        var legacyByUser = false;
        if (!CameOverPlainHttp(context.Request) && context.Request.Query["u"].ToString() is { Length: > 0 } username)
        {
            var found = await players.FindByUsernameAsync(username, cancellationToken).ConfigureAwait(false);
            // Only proxy HTTPS-to-legacy via ?u= when the caller matches the online legacy player's IP
            // (so unauthenticated third parties can't use ?u=<online_legacy_user> as a free bandwidth proxy).
            legacyByUser = found is { Build.IsLegacy: true }
                && (found.Local is null || string.IsNullOrEmpty(found.Local.ClientAddress)
                    || string.Equals(found.Local.ClientAddress, callerIp, StringComparison.Ordinal));
        }
        if (result is not RedirectHttpResult redirect || !(CameOverPlainHttp(context.Request) || legacyByUser))
        {
            return result;
        }

        var candidateMirrors = mirrors.DownloadMirrors;
        var candidateUrls = candidateMirrors.Count > 0
            ? candidateMirrors.Select(m => DownloadUrlFor(id, context.Request, opts.Value, noVideo, m)).ToList()
            : [redirect.Url];

        var http = factory.CreateClient(DownloadHttpClientName);
        HttpResponseMessage? upstream = null;
        int lastStatus = StatusCodes.Status503ServiceUnavailable;
        foreach (var candidateUrl in candidateUrls)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, candidateUrl);
            // Tell a beatmap cache not to 302-redirect this server-side proxy back to an upstream URL that
            // just rate-limited the server's own IP; try the cache's secondary upstreams or our next mirror instead.
            req.Headers.TryAddWithoutValidation("X-No-Fallback", "1");
            var attempt = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (attempt.IsSuccessStatusCode)
            {
                upstream = attempt;
                break;
            }
            lastStatus = (int)attempt.StatusCode;
            attempt.Dispose();
            if (lastStatus == StatusCodes.Status404NotFound && candidateUrls.Count == 1)
                break;
        }
        if (upstream is null)
            return Results.StatusCode(lastStatus);

        context.Response.RegisterForDispose(upstream);
        context.Response.ContentLength = upstream.Content.Headers.ContentLength; // the client's progress bar
        var name = upstream.Content.Headers.ContentDisposition?.FileNameStar?.Trim('"')
            ?? upstream.Content.Headers.ContentDisposition?.FileName?.Trim('"')
            ?? string.Create(CultureInfo.InvariantCulture, $"{id}.osz");
        // Sets repacked in 2014 say zip 6.3 in their local headers, which old osu! refuses (OszVersionFixStream).
        var body = new OszVersionFixStream(await upstream.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));
        return Results.Stream(body, "application/x-osu-beatmap-archive", name);
    }

    /// <summary>The set id in a <c>/d/</c> path, and whether a trailing <c>n</c> asks for it without the video; null when it isn't one.</summary>
    internal static (int SetId, bool NoVideo)? ParseDownloadId(string value) =>
        DownloadId().Match(value ?? string.Empty) is { Success: true } match
        && int.TryParse(match.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? (id, match.Groups["n"].Success)
            : null;

    internal static IResult HandleDownload(
        int setId,
        HttpRequest request,
        IOptions<DirectOptions> opts,
        CustomBeatmapStore store,
        bool noVideo = false,
        BeatmapMirrorPool.Mirror? mirror = null)
    {
        if (setId >= Beatmap.CustomIdFloor)
        {
            return store.HasSet(setId)
                ? Results.File(store.OszPath(setId), "application/x-osu-beatmap-archive", string.Create(CultureInfo.InvariantCulture, $"{setId}.osz"))
                : Results.NotFound();
        }

        var url = DownloadUrlFor(setId, request, opts.Value, noVideo, mirror);
        return Results.Redirect(url, permanent: false);
    }

    internal static string DownloadUrlFor(int setId, HttpRequest request, DirectOptions cfg, bool noVideo, BeatmapMirrorPool.Mirror? mirror)
    {
        // Pass through ?novideo if the client sent it; osu-web (as a download mirror) sends nv=1.
        var withoutVideo = noVideo || request.Query.ContainsKey("novideo") || request.Query["nv"] == "1" ? "?novideo" : string.Empty;
        // The admin panel's download mirror when it set one ({id} the set), else this server's Direct:* settings.
        return mirror is not null
            ? new Uri(mirror.BaseUri, mirror.DownloadPath.TrimStart('/').Replace("{id}", setId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)).AbsoluteUri
              + withoutVideo
            : cfg.MirrorBaseUrl
              + string.Format(CultureInfo.InvariantCulture, cfg.DownloadPath, setId)
              + withoutVideo;
    }

    // ── b.{domain} catch-all ──────────────────────────────────────────────────────────────

    internal static async Task<IResult> HandleBeatmapAsset(
        HttpContext context, IOptions<DirectOptions> opts, CustomBeatmapStore store, AudioPreviews previews, CancellationToken cancellationToken)
    {
        var request = context.Request;
        var local = CustomAsset().Match(request.Path.Value ?? string.Empty);
        if (local.Success && int.TryParse(local.Groups["id"].Value, CultureInfo.InvariantCulture, out var setId))
        {
            var preview = local.Groups["kind"].Value == "preview";

            // Custom sets' thumbnails and previews are this server's.
            if (setId >= Beatmap.CustomIdFloor)
            {
                var path = preview ? store.PreviewPath(setId) : store.CoverPath(setId, local.Groups["large"].Success ? "thumbl" : "thumb");
                if (path is null)
                    return Results.NotFound();
                if (preview)
                    NoCache(context);
                return Results.File(path, preview ? "audio/mpeg" : "image/jpeg", enableRangeProcessing: preview);
            }

            // osu! sets' previews are kept here too (AudioPreviews), so players see their length.
            if (preview)
            {
                if (await previews.GetAsync(setId, cancellationToken).ConfigureAwait(false) is not { } file)
                    return Results.NotFound();
                context.Response.Headers.CacheControl = "public, max-age=604800";
                return Results.File(file.Path, file.Type, enableRangeProcessing: true);
            }
        }

        // Forward the path verbatim to ppy's CDN — covers /thumb/{id}[l].jpg,
        // /preview/{id}.mp3, and anything else the client may request from b.*.
        // bancho.py map.py uses the same strategy: redirect f"https://b.ppy.sh{path}".
        var url = opts.Value.ThumbnailBaseUrl + request.Path;
        if (!CameOverPlainHttp(request))
            return Results.Redirect(url, permanent: true);

        // An old client (plain HTTP, no TLS 1.2: docs/old-clients.md) can't follow that: fetched here.
        var http = context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
        using var upstream = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!upstream.IsSuccessStatusCode)
            return Results.StatusCode((int)upstream.StatusCode);
        if (await ReadCappedAsync(upstream.Content, MaxAssetBytes, cancellationToken).ConfigureAwait(false) is not { } bytes)
            return Results.StatusCode(StatusCodes.Status502BadGateway);
        context.Response.Headers.CacheControl = "public, max-age=86400";
        return Results.Bytes(bytes, upstream.Content.Headers.ContentType?.ToString() ?? "application/octet-stream");
    }

    /// <summary>
    /// Whether the client reached the server over plain HTTP: only old builds do (today's use HTTPS).
    /// Behind Cloudflare its <c>Cf-Visitor</c> header has the scheme the client used (the tunnel and
    /// Caddy in between speak HTTP); otherwise the proxy's <c>X-Forwarded-Proto</c>. Both are believed only
    /// from our own proxy (a private peer), and <c>Cf-Visitor</c> only beside Cloudflare's
    /// <c>Cf-Connecting-Ip</c>, which our edges remove from anything that didn't come through Cloudflare: a
    /// client can't send it to make the server fetch for it. Without them it counts as HTTPS: today's client.
    /// </summary>
    internal static bool CameOverPlainHttp(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!TomYum.Server.Bancho.LoginIps.FromProxy(request.HttpContext))
            return false;
        var visitor = request.Headers["Cf-Visitor"].ToString();
        if (visitor.Length > 0 && request.Headers["Cf-Connecting-Ip"].ToString().Length > 0)
            return visitor.Contains("\"http\"", StringComparison.OrdinalIgnoreCase);
        var forwarded = request.Headers["X-Forwarded-Proto"].ToString();
        return forwarded.Length > 0 && string.Equals(forwarded.Split(',')[0].Trim(), "http", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The most a thumbnail or preview fetched for an old client may be (they're tens of KB).</summary>
    internal const int MaxAssetBytes = 4 * 1024 * 1024;

    // The body, up to max bytes; null when it's bigger.
    internal static async Task<byte[]?> ReadCappedAsync(HttpContent content, int max, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > max)
            return null;
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var copy = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (copy.Length + read > max)
                return null;
            copy.Write(buffer, 0, read);
        }
        return copy.ToArray();
    }

    // ── helpers ───────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Replace <c>|</c> with <c>I</c> inside artist/title/diff name strings.
    /// The osu! client uses <c>|</c> as a field delimiter, so a literal pipe in a name
    /// causes the set line to be silently ignored. bancho.py applies the same fix.
    /// </summary>
    private static string SanitisePipeChar(string s) => s.Replace("|", "I");

    // Custom sets' previews change when their sets are uploaded again: Cloudflare (and browsers) ask each time
    // instead of keeping an old one (it kept a whole song for hours after its preview was cut).
    private static void NoCache(HttpContext context) => context.Response.Headers.CacheControl = "no-cache";

    [GeneratedRegex(@"^/(?<kind>thumb|preview)/(?<id>[0-9]+)(?<large>l)?\.(jpg|mp3)$")]
    private static partial Regex CustomAsset();

    [GeneratedRegex(@"^(?<id>[0-9]{1,9})(?<n>n)?$")]
    private static partial Regex DownloadId();

    /// <summary>
    /// The build asking, as far as osu!direct can tell: the online player named by <c>u</c> (sent from
    /// b1652 on), else the version the request carries (<c>v</c>). Null when neither says.
    /// </summary>
    internal static ClientBuild? ClientOf(HttpRequest request, PlayerRegistry players, ClientBuild? elsewhere = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(players);
        if (request.Query["u"].ToString() is { Length: > 0 } username && players.GetByUsername(username) is { } player)
            return player.Build;
        if (elsewhere is not null)
            return elsewhere;
        return request.Query["v"].ToString() is { Length: > 0 } version ? ClientBuild.Parse(version) : null;
    }

    /// <summary>The build of the player in <c>u</c> when they're online on another of the cluster's nodes (docs/scaling.md).</summary>
    internal static async Task<ClientBuild?> ElsewhereAsync(HttpRequest request, PlayerRegistry players, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(players);
        if (request.Query["u"].ToString() is not { Length: > 0 } username || players.GetByUsername(username) is not null)
            return null;
        return (await players.FindByUsernameAsync(username, cancellationToken).ConfigureAwait(false))?.Build;
    }

    /// <summary>
    /// Whether the build asking has no osu!mania (numbered builds and those before b20121003). Builds
    /// before b1652 send no player at all; such a request over plain HTTP is one of them.
    /// </summary>
    internal static bool HasNoMania(HttpRequest request, PlayerRegistry players, ClientBuild? elsewhere = null) =>
        ClientOf(request, players, elsewhere) is { } build
            ? !build.HasMania
            : !request.Query.ContainsKey("u") && CameOverPlainHttp(request);

    /// <summary>
    /// Whether every difficulty is osu!mania. Sets that mix modes stay listed for builds without mania:
    /// their mania difficulties show as empty "(mania)" maps there.
    /// </summary>
    internal static bool IsManiaOnly(IEnumerable<int> modes)
    {
        var any = false;
        foreach (var mode in modes)
        {
            if (mode != 3)
                return false;
            any = true;
        }
        return any;
    }

    /// <summary>Whether a mirror set (its <c>ChildrenBeatmaps</c>) is osu!mania only.</summary>
    internal static bool IsManiaOnly(JsonElement set) =>
        set.TryGetProperty("ChildrenBeatmaps", out var children) && children.ValueKind == JsonValueKind.Array
        && IsManiaOnly(children.EnumerateArray().Select(d => d.TryGetProperty("Mode", out var m) && m.ValueKind == JsonValueKind.Number ? m.GetInt32() : 0));

    /// <summary>The osu!direct tabs the client sends as its search text.</summary>
    internal static bool IsTab(string query) =>
        query.Replace('+', ' ').Trim() is "Newest" or "Top Rated" or "Most Played";

    /// <summary>The client's status filter as the mirror's status (osu!'s: 1 ranked, 0 pending, …); null: all.</summary>
    internal static int? ToMirrorStatus(int directStatus) => directStatus switch
    {
        0 => 1,    // Ranked
        2 => 0,    // Pending
        3 => 3,    // Qualified
        4 => null, // All: no filter
        5 => -2,   // Graveyard
        7 => 1,    // Ranked (played): the mirror can't tell what the player played, so ranked
        8 => 4,    // Loved
        _ => null,
    };
}

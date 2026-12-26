using System.Globalization;
using TomYum.Bancho;
using TomYum.Domain.Entities;
using TomYum.Domain.Enums;
using TomYum.Domain.Repositories;
using TomYum.Domain.Services;
using TomYum.Server.Bancho;

namespace TomYum.Server.Beatmaps;

public static class WebEndpoints
{
    public static void MapWeb(this IEndpointRouteBuilder app, params string[] hosts)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet("/web/osu-osz2-getscores.php", HandleGetScoresAsync)
            .RequireHost(hosts)
            .RequireRateLimiting(AddressLimits.ScoreBoards);
        // Numbered builds' leaderboards (b1122, docs/old-clients.md): the same, in their older reply.
        app.MapGet("/web/osu-getscores6.php", HandleGetScoresAsync)
            .RequireHost(hosts)
            .RequireRateLimiting(AddressLimits.ScoreBoards);
        // …and those of 2008–2009 (b337–b534.test), each in its own older reply.
        foreach (var version in new[] { 2, 3, 4, 5 })
        {
            app.MapGet(string.Create(CultureInfo.InvariantCulture, $"/web/osu-getscores{version}.php"), HandleGetScoresAsync)
                .RequireHost(hosts)
                .RequireRateLimiting(AddressLimits.ScoreBoards);
        }
        // b337's song select asks for the status of the maps it has no status for.
        app.MapGet("/web/osu-getstatus.php", HandleGetStatusAsync)
            .RequireHost(hosts)
            .RequireRateLimiting(AddressLimits.ScoreBoards);

        // The 1-10 rating after playing a map (kept with the website's ratings).
        app.MapGet("/web/osu-rate.php", HandleRateAsync)
            .RequireHost(hosts);
        // The same, for builds before b20121203 (their replies differ a little: HandleOldRateAsync).
        app.MapGet("/rating/ingame-rate.php", HandleOldRateAsync)
            .RequireHost(hosts);
        app.MapGet("/rating/ingame-rate2.php", HandleOldRateAsync)
            .RequireHost(hosts);

        app.MapGet("/web/osu-getreplay.php", HandleGetReplayAsync)
            .RequireHost(hosts);

        // Last.fm scrobbles (not kept) and the client's hidden anti-cheat flags (Anticheat.ClientFlags).
        app.MapGet("/web/lastfm.php", HandleLastFmAsync)
            .RequireHost(hosts);
        app.MapScoreSubmission(hosts);

        // Seasonal backgrounds (the admin panel's; none out of season or without the website).
        app.MapGet("/web/osu-getseasonal.php", HandleSeasonalAsync)
            .RequireHost(hosts);

        // webfm.php: osu!stable hits this from the multiplayer lobby; an empty 200 is sufficient.
        app.MapGet("/web/webfm.php", () => Results.Text(string.Empty, "text/plain"))
            .RequireHost(hosts);
    }

    internal static async Task<IResult> HandleGetScoresAsync(
        HttpContext context,
        IConfiguration configuration,
        BeatmapService beatmaps,
        IScoreRepository scores,
        IUserRepository users,
        PlayerRegistry registry,
        IPasswordHasher passwords,
        RestrictedUsers restricted,
        CancellationToken cancellationToken)
    {
        // osu-getscores2.php to osu-getscores6.php (2008–2012 builds): the first line is the status alone
        // (in their numbers), there's no `us` (the player is the id `u`, from getscores4), and dates are
        // text (format 1). Each version's reply has fewer lines than the next (ScoresVersion).
        var version = ScoresVersion(context.Request.Path.Value);
        var early = version != 0;

        var md5 = context.Request.Query["c"].ToString();
        if (string.IsNullOrEmpty(md5))
        {
            return Results.Text(early ? EarlyStatus(RankedStatus.NotSubmitted, version) : NotSubmitted, "text/plain");
        }

        var beatmap = await beatmaps.GetByMd5ForReadAsync(md5, cancellationToken).ConfigureAwait(false);
        if (beatmap is null)
        {
            // An unknown hash may be an old version of a known map: then the client offers an update.
            var outdated = await IsOutdatedAsync(context, beatmaps, cancellationToken).ConfigureAwait(false);
            if (early)
                return Results.Text(EarlyStatus(outdated ? RankedStatus.UpdateAvailable : RankedStatus.NotSubmitted, version), "text/plain");
            return Results.Text(outdated ? UpdateAvailable : NotSubmitted, "text/plain");
        }

        // The status alone (no line break: getscores5 would read an empty offset line) when there's
        // no board, or when b337–b370 ask only for the status (s=1).
        if (!beatmap.Status.HasLeaderboard() || (version == 2 && context.Request.Query["s"] == "1"))
        {
            var line = early ? EarlyStatus(beatmap.Status, version) : string.Create(CultureInfo.InvariantCulture, $"{(int)beatmap.Status}|false");
            return Results.Text(line, "text/plain");
        }

        if (!int.TryParse(context.Request.Query["m"].ToString(), out var mode))
        {
            mode = 0;
        }


        // The requesting player. osu!stable sends its username as `us` and its password's md5 as `ha`;
        // builds before 2013 send only their user id as `u`. Personal bests are public (they're on the
        // board too), so the name is enough, except for a restricted player: their scores are hidden
        // from everyone else, so they see them (in place on the board, bancho.py's shadow leaderboard)
        // only when the password checks out.
        Score? personalBest = null;
        var requesterId = await ResolveRequesterIdAsync(context.Request.Query["us"].ToString(), registry, users, cancellationToken).ConfigureAwait(false)
            ?? await RequesterByIdAsync(context.Request.Query["u"].ToString(), users, cancellationToken).ConfigureAwait(false);

        // The client's active mods; Relax/Autopilot select that variant's leaderboard so relax
        // scores never mix with vanilla. The combined mode also picks the sort (pp vs score).
        var modsArg = BoardMods(context.Request, requesterId, registry);
        var gameMode = ((Mods)modsArg).ToGameMode(mode);

        // The tab in song select (`v`): 1 global, 2 selected mods, 3 friends, 4 country.
        _ = int.TryParse(context.Request.Query["v"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var boardType);

        // Authenticate when the requester is restricted (shadow leaderboard) or asking for a private tab (friends).
        var needsAuth = requesterId is { } checkId && (restricted.Contains(checkId) || boardType == FriendsBoard);
        if (needsAuth && requesterId is { } requester)
        {
            var authed = await users.GetByIdAsync(requester, cancellationToken).ConfigureAwait(false) is { } requesterUser
                && context.Request.Query["ha"].ToString() is { Length: > 0 } passwordMd5
                && await passwords.VerifyAsync(passwordMd5, requesterUser.PasswordBcrypt, cancellationToken).ConfigureAwait(false)
                && (context.RequestServices is null || await AccountAccess.CanAuthenticateAsync(requesterUser, context.RequestServices, cancellationToken).ConfigureAwait(false));
            if (!authed)
            {
                if (restricted.Contains(requester))
                    requesterId = null;
                if (boardType == FriendsBoard)
                    boardType = 1;
            }
        }

        var board = await BoardAsync(context, scores, users, md5, gameMode, boardType, modsArg, requesterId, cancellationToken).ConfigureAwait(false);
        if (requesterId is { } viewer && version is 0 or >= 4)
        {
            personalBest = await scores.GetStablePersonalBestAsync(viewer, md5, gameMode, cancellationToken).ConfigureAwait(false);
            // On the selected mods tab, a best with other mods isn't this board's.
            if (boardType == SelectedModsBoard && personalBest is not null && personalBest.Mods != modsArg)
                personalBest = null;
        }

        // The reply's format version (`vv`): old clients (docs/old-clients.md) send 1–3, today's 4.
        if (early || !int.TryParse(context.Request.Query["vv"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var formatVersion))
            formatVersion = 1;

        var sb = new System.Text.StringBuilder();
        sb.AppendLine(early
            ? EarlyStatus(beatmap.Status, version)
            : string.Create(CultureInfo.InvariantCulture, $"{StatusFor((int)beatmap.Status, formatVersion)}|false|{beatmap.Id}|{beatmap.SetId}|{board.Count}|0|"));
        var website = context.RequestServices?.GetService<TomYum.Persistence.OsuWeb.OsuWebStableClient>();
        if (version is 0 or >= 5)
        {
            // The map's online offset, then the title shown when it starts (osu!'s own markup and lines;
            // a title of its own starting with "[" would be read as markup).
            var onlineOffset = website is not null
                ? await website.OnlineOffsetAsync(beatmap.SetId, cancellationToken).ConfigureAwait(false)
                : 0;
            sb.AppendLine(onlineOffset.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine(DisplayTitle(beatmap));
        }
        if (version is 0 or 6)
        {
            // The players' average rating (the website's); 10.0 without the website.
            var rating = website is not null
                ? await website.AverageRatingAsync(beatmap.SetId, cancellationToken).ConfigureAwait(false)
                : 10.0;
            sb.AppendLine(rating.ToString("0.0#", CultureInfo.InvariantCulture));
        }

        // Which plays have replays: on disk, or in the object store, asked all at once (docs/object-storage.md).
        var withReplays = await ReplayFiles.ExistingAsync(configuration,
            board.Select(s => s.Id).Concat(personalBest is null ? [] : [personalBest.Id]).ToArray(), cancellationToken).ConfigureAwait(false);

        // On relax/autopilot boards the client should display pp as the "score" column
        // (bancho.py's leaderboard_value), matching the pp-based ranking.
        var showPp = GameMode.UsesPpLeaderboard(gameMode);

        // Everyone's name in one query (not three a row); online players' come from their sessions.
        var names = await NamesAsync(board.Select(s => s.UserId).Concat(personalBest is null ? [] : [personalBest.UserId]).ToArray(),
            users, registry, cancellationToken).ConfigureAwait(false);
        string Named(int userId) => names.TryGetValue(userId, out var name) ? name : userId.ToString(CultureInfo.InvariantCulture);
        // getscores2 and 3 have no personal best line.
        if (version is 0 or >= 4)
        {
            if (personalBest is not null)
            {
                var pbUsername = Named(personalBest.UserId);
                var pbRank = board.TakeWhile(s => s.Id != personalBest.Id).Count() + 1;
                var pbHasReplay = withReplays.Contains(personalBest.Id);
                sb.AppendLine(FormatScoreLine(personalBest, pbUsername, pbRank, pbHasReplay, showPp, formatVersion));
            }
            else
            {
                sb.AppendLine(string.Empty);
            }
        }

        for (var i = 0; i < board.Count; i++)
        {
            var s = board[i];
            var username = Named(s.UserId);
            if (version is 2 or 3)
            {
                sb.AppendLine(FormatOldestScoreLine(s, username, showPp));
                continue;
            }
            var hasReplay = withReplays.Contains(s.Id);
            sb.AppendLine(FormatScoreLine(s, username, i + 1, hasReplay, showPp, formatVersion));
        }

        return Results.Text(sb.ToString(), "text/plain");
    }

    /// <summary>
    /// <c>osu-getstatus.php?c={md5},{md5},…</c> (b337): one <c>md5,ranked,beatmap,set,topic</c> line for
    /// each map known here (ranked is 1 for a map with a leaderboard, 0 otherwise); unknown maps are left out.
    /// </summary>
    internal static async Task<IResult> HandleGetStatusAsync(HttpContext context, BeatmapService beatmaps, CancellationToken cancellationToken)
    {
        var sb = new System.Text.StringBuilder();
        // The client sends up to 1800 characters of checksums (54 maps) at a time.
        foreach (var md5 in context.Request.Query["c"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(60))
        {
            if (md5.Length != 32 || await beatmaps.GetByMd5Async(md5, cancellationToken).ConfigureAwait(false) is not { } beatmap)
                continue;
            sb.Append(StatusLine(md5, beatmap)).Append('\n');
        }
        return Results.Text(sb.ToString(), "text/plain");
    }

    /// <summary>A map's line in the osu-getstatus.php reply (the topic is left empty).</summary>
    internal static string StatusLine(string md5, TomYum.Domain.Entities.Beatmap beatmap) =>
        string.Create(CultureInfo.InvariantCulture, $"{md5},{(beatmap.Status.HasLeaderboard() ? 1 : 0)},{beatmap.Id},{beatmap.SetId},");

    /// <summary>
    /// The leaderboard reply's version, from the path: 2–6 for osu-getscores2.php to osu-getscores6.php,
    /// 0 for osu-osz2-getscores.php (whose format goes by <c>vv</c>).
    /// </summary>
    internal static int ScoresVersion(string? path)
    {
        const string prefix = "/web/osu-getscores";
        return path is { Length: > 0 } && path.StartsWith(prefix, StringComparison.Ordinal) && path.Length == prefix.Length + 5
            && path[prefix.Length] is >= '2' and <= '6'
            ? path[prefix.Length] - '0'
            : 0;
    }

    /// <summary>The title shown as a map starts, as osu! sent it: the artist and the title on two lines.</summary>
    internal static string DisplayTitle(TomYum.Domain.Entities.Beatmap beatmap) => $"[bold:0,size:20]{beatmap.Artist}|{beatmap.Title}";

    /// <summary>The menu backgrounds for osu!stable: a JSON list of image URLs on the website.</summary>
    internal static async Task<IResult> HandleSeasonalAsync(HttpContext context, IConfiguration configuration, CancellationToken cancellationToken)
    {
        if (context.RequestServices?.GetService<TomYum.Persistence.OsuWeb.OsuWebStableClient>() is not { } website)
            return Results.Json(Array.Empty<string>());
        var uploads = $"https://osu.{BanchoHosts.ResolveDomain(configuration)}/uploads/default/";
        var paths = await website.SeasonalBackgroundPathsAsync(DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
        return Results.Json(paths.Select(path => uploads + path).ToArray());
    }

    /// <summary>
    /// <c>?u=&amp;p=&amp;c={md5}[&amp;v=1..10]</c>: without <c>v</c>, whether the player may still rate the map
    /// (<c>ok</c>); with it, their rating. Either way a player who rated gets <c>alreadyvoted</c> and the average.
    /// </summary>
    internal static async Task<IResult> HandleRateAsync(HttpContext context, BeatmapService beatmaps, IUserRepository users, IPasswordHasher passwords, CancellationToken cancellationToken)
    {
        var (answer, average) = await RateAsync(context, beatmaps, users, passwords, cancellationToken).ConfigureAwait(false);
        return answer switch
        {
            RateAnswer.AuthFail => Results.Text("auth fail", "text/plain", statusCode: StatusCodes.Status401Unauthorized),
            RateAnswer.AlreadyVoted or RateAnswer.Voted => Results.Text("alreadyvoted\n" + average.ToString("0.0#", CultureInfo.InvariantCulture), "text/plain"),
            _ => Results.Text(RateAnswerText(answer), "text/plain"),
        };
    }

    /// <summary>
    /// <c>/rating/ingame-rate.php</c> (b337–b595b) and <c>/rating/ingame-rate2.php</c> (b534.test–b20121119):
    /// the same questions as osu-rate.php. A vote is answered with the average alone; a check with
    /// <c>ok</c> or why not, and in ingame-rate2 the average on a second line.
    /// </summary>
    internal static async Task<IResult> HandleOldRateAsync(HttpContext context, BeatmapService beatmaps, IUserRepository users, IPasswordHasher passwords, CancellationToken cancellationToken)
    {
        var (answer, average) = await RateAsync(context, beatmaps, users, passwords, cancellationToken).ConfigureAwait(false);
        var withAverage = context.Request.Path.Value?.EndsWith("/ingame-rate2.php", StringComparison.Ordinal) == true;
        return Results.Text(OldRateReply(answer, average, withAverage), "text/plain");
    }

    /// <summary>
    /// The reply to an old build's rating request. Builds up to b20121119 read the average in the
    /// player's own number format, so it has at most one decimal (a whole number reads the same anywhere).
    /// </summary>
    internal static string OldRateReply(RateAnswer answer, double average, bool withAverage)
    {
        var number = Math.Round(average, 1).ToString("0.#", CultureInfo.InvariantCulture);
        return answer switch
        {
            RateAnswer.Voted => number,
            RateAnswer.AlreadyVoted when withAverage => "alreadyvoted\n" + number,
            _ => RateAnswerText(answer),
        };
    }

    /// <summary>What a rating request comes to.</summary>
    internal enum RateAnswer
    {
        /// <summary>The player may rate the map.</summary>
        Ok,

        /// <summary>Wrong name or password.</summary>
        AuthFail,

        /// <summary>The map isn't known here.</summary>
        NoExist,

        /// <summary>The map has no leaderboard.</summary>
        NotRanked,

        /// <summary>The player rated the map before.</summary>
        AlreadyVoted,

        /// <summary>The player's rating was just kept.</summary>
        Voted,
    }

    private static string RateAnswerText(RateAnswer answer) => answer switch
    {
        RateAnswer.AuthFail => "auth fail",
        RateAnswer.NoExist => "no exist",
        RateAnswer.NotRanked => "not ranked",
        RateAnswer.AlreadyVoted or RateAnswer.Voted => "alreadyvoted",
        _ => "ok",
    };

    /// <summary>The rating request (<c>?u=&amp;p=&amp;c=[&amp;v=]</c>) answered, and the map's average where there is one.</summary>
    private static async Task<(RateAnswer Answer, double Average)> RateAsync(HttpContext context, BeatmapService beatmaps, IUserRepository users, IPasswordHasher passwords, CancellationToken cancellationToken)
    {
        var query = context.Request.Query;
        var user = await users.GetBySafeNameAsync(User.MakeSafeName(query["u"].ToString()), cancellationToken).ConfigureAwait(false);
        if (user is null || query["p"].ToString() is not { Length: > 0 } passwordMd5 || !await passwords.VerifyAsync(passwordMd5, user.PasswordBcrypt, cancellationToken).ConfigureAwait(false)
            || !await AccountAccess.CanAuthenticateAsync(user, context.RequestServices, cancellationToken).ConfigureAwait(false))
            return (RateAnswer.AuthFail, 0);
        if (context.RequestServices.GetService<TomYum.Persistence.OsuWeb.OsuWebStableClient>() is not { } website)
            return (RateAnswer.Ok, 0);
        if (await beatmaps.GetByMd5Async(query["c"].ToString(), cancellationToken).ConfigureAwait(false) is not { } beatmap)
            return (RateAnswer.NoExist, 0);
        if (!beatmap.Status.HasLeaderboard())
            return (RateAnswer.NotRanked, 0);

        if (int.TryParse(query["v"], NumberStyles.None, CultureInfo.InvariantCulture, out var vote) && vote is >= 1 and <= 10)
            return (RateAnswer.Voted, await website.RateAsync(user.Id, beatmap.SetId, vote, cancellationToken).ConfigureAwait(false));

        var (voted, current) = await website.RatingAsync(user.Id, beatmap.SetId, cancellationToken).ConfigureAwait(false);
        return voted ? (RateAnswer.AlreadyVoted, current) : (RateAnswer.Ok, 0);
    }

    /// <summary>
    /// <c>?action=&amp;b=&amp;us=&amp;ha=</c>: a scrobble (answered <c>-3</c>, "stop sending"), or, when <c>b</c> is
    /// <c>a&lt;flags&gt;</c>, the client's anti-cheat flags (<see cref="Anticheat.ClientFlags"/>).
    /// </summary>
    internal static async Task<IResult> HandleLastFmAsync(HttpContext context, IUserRepository users, IPasswordHasher passwords, CancellationToken cancellationToken)
    {
        var query = context.Request.Query;
        var user = await users.GetBySafeNameAsync(User.MakeSafeName(query["us"].ToString()), cancellationToken).ConfigureAwait(false);
        if (user is null || query["ha"].ToString() is not { Length: > 0 } passwordMd5 || !await passwords.VerifyAsync(passwordMd5, user.PasswordBcrypt, cancellationToken).ConfigureAwait(false)
            || !await AccountAccess.CanAuthenticateAsync(user, context.RequestServices, cancellationToken).ConfigureAwait(false))
            return Results.Unauthorized();
        if (Anticheat.ClientFlags.Parse(query["b"].ToString()) is not { } flags)
            return Results.Text("-3", "text/plain");
        await Anticheat.ClientFlags.HandleAsync(context.RequestServices, user, flags, cancellationToken).ConfigureAwait(false);
        return Results.Text(string.Empty, "text/plain");
    }

    private const int SelectedModsBoard = 2;

    /// <summary>
    /// The mods a leaderboard request is for: the ones it sends (`mods`, from b20130329). Older builds
    /// don't send them, so the Relax/Autopilot board is the one the player's game last told bancho
    /// it's on (its status carries the mods); only those two bits, which pick the board.
    /// </summary>
    internal static int BoardMods(HttpRequest request, int? requesterId, PlayerRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(registry);
        if (int.TryParse(request.Query["mods"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mods))
            return mods;
        return requesterId is { } id && registry.GetByUserId(id) is { } player
            ? (int)(player.Presence.Mods & (Mods.Relax | Mods.Autopilot))
            : 0;
    }
    private const int FriendsBoard = 3;
    private const int CountryBoard = 4;

    /// <summary>The top 50 on the tab the player picked; the global board for a tab that needs a player when there's none.</summary>
    internal static async Task<IReadOnlyList<Score>> BoardAsync(
        HttpContext context, IScoreRepository scores, IUserRepository users, string md5, int gameMode, int boardType, int mods, int? viewerId, CancellationToken cancellationToken)
    {
        switch (boardType)
        {
            case SelectedModsBoard:
                return await scores.GetLeaderboardAsync(md5, gameMode, 50, viewerId, new LeaderboardFilter(Mods: mods, StableOnly: true), cancellationToken).ConfigureAwait(false);
            case FriendsBoard when viewerId is { } friendsOf:
                var friends = await context.RequestServices.GetRequiredService<IFriendRepository>().GetFriendIdsAsync(friendsOf, cancellationToken).ConfigureAwait(false);
                return await scores.GetLeaderboardAsync(md5, gameMode, 50, viewerId, new LeaderboardFilter(UserIds: [.. friends, friendsOf], StableOnly: true), cancellationToken).ConfigureAwait(false);
            case CountryBoard when viewerId is { } countryOf
                && await users.GetByIdAsync(countryOf, cancellationToken).ConfigureAwait(false) is { Country: { Length: > 0 } country } && country != "xx":
                // Scores don't carry a country: take a deep board and keep the viewer's countrymen (their
                // countries asked all at once, not a player at a time).
                var deep = await scores.GetLeaderboardAsync(md5, gameMode, 1000, viewerId, new LeaderboardFilter(StableOnly: true), cancellationToken).ConfigureAwait(false);
                var countries = await users.GetNamesAsync(deep.Select(s => s.UserId).ToArray(), cancellationToken).ConfigureAwait(false);
                return deep
                    .Where(s => countries.TryGetValue(s.UserId, out var player) && string.Equals(player.Country, country, StringComparison.OrdinalIgnoreCase))
                    .Take(50)
                    .ToList();
            default:
                return await scores.GetLeaderboardAsync(md5, gameMode, 50, viewerId, new LeaderboardFilter(StableOnly: true), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The user id behind the <c>us</c> (username) parameter of a stable <c>/web/</c> request: an
    /// online player of that name, else the account. Null when unknown or empty.
    /// </summary>
    internal static async Task<int?> ResolveRequesterIdAsync(string username, PlayerRegistry registry, IUserRepository users, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(username))
            return null;

        if (registry.GetByUsername(username) is { } online)
            return online.UserId;

        var user = await users.GetBySafeNameAsync(User.MakeSafeName(username), cancellationToken).ConfigureAwait(false);
        return user?.Id;
    }

    /// <summary>The user behind an old build's <c>u</c> (its user id): null when it isn't one, or unknown.</summary>
    internal static async Task<int?> RequesterByIdAsync(string id, IUserRepository users, CancellationToken cancellationToken) =>
        int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var userId) && userId > 0
        && await users.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false) is not null
            ? userId
            : null;

    internal static async Task<IResult> HandleGetReplayAsync(
        HttpContext context,
        IConfiguration configuration,
        IScoreRepository scores,
        IUserRepository users,
        IPasswordHasher passwords,
        RestrictedUsers restricted,
        CancellationToken cancellationToken)
    {
        if (!long.TryParse(context.Request.Query["c"].ToString(), out var scoreId))
            return Results.NotFound();

        // The asking player: from b639 on the client sends its name and password md5 (`u`, `h`), which
        // must check out. b337–b595b send only the score id, so they get only replays that are public.
        int? viewerId = null;
        var name = context.Request.Query["u"].ToString();
        var passwordMd5 = context.Request.Query["h"].ToString();
        if (name.Length > 0 || passwordMd5.Length > 0)
        {
            var viewer = await users.GetBySafeNameAsync(User.MakeSafeName(name), cancellationToken).ConfigureAwait(false);
            if (viewer is null || passwordMd5.Length == 0
                || !await passwords.VerifyAsync(passwordMd5, viewer.PasswordBcrypt, cancellationToken).ConfigureAwait(false)
                || (context.RequestServices is not null && !await AccountAccess.CanAuthenticateAsync(viewer, context.RequestServices, cancellationToken).ConfigureAwait(false)))
            {
                return Results.Unauthorized();
            }
            viewerId = viewer.Id;
        }

        // A restricted player's or failed play's replays are hidden from everyone except their owner.
        var score = await scores.GetByIdAsync(scoreId, cancellationToken).ConfigureAwait(false);
        if (score is null || ((restricted.Contains(score.UserId) || !score.Passed) && score.UserId != viewerId))
            return Results.NotFound();

        // Path.GetFullPath resolves relative paths against the process working directory.
        // Results.PhysicalFile requires an absolute path; Results.File with a relative path
        // resolves against the web root (wwwroot), which is wrong for data files on disk.
        // On disk, or fetched from the object store (docs/object-storage.md).
        if (await ReplayFiles.LocalAsync(configuration, scoreId, cancellationToken).ConfigureAwait(false) is not { } localPath)
            return Results.NotFound();
        var path = Path.GetFullPath(localPath);

        // Results.File(string) resolves against the web root (wwwroot), not the filesystem.
        // Open a FileStream so we can use the stream overload, which serves any path.
        return Results.File(File.OpenRead(path), "application/octet-stream", $"{scoreId}.osr");
    }

    // The names shown on a board: an online player's from their session, the rest asked of the store at once.
    private static async Task<Dictionary<int, string>> NamesAsync(IReadOnlyCollection<int> userIds, IUserRepository users, PlayerRegistry registry, CancellationToken ct)
    {
        var names = new Dictionary<int, string>();
        var offline = new List<int>();
        foreach (var userId in userIds.Distinct())
        {
            if (registry.GetByUserId(userId) is { } online)
                names[userId] = online.Presence.Username;
            else
                offline.Add(userId);
        }
        if (offline.Count > 0)
        {
            foreach (var (id, name) in await users.GetNamesAsync(offline, ct).ConfigureAwait(false))
                names[id] = name.Username;
        }
        return names;
    }

    internal static string FormatScoreLine(Score s, string username, int rank, bool hasReplay, bool showPp, int formatVersion = 4)
    {
        // The 3rd field is the value the client shows and ranks by: pp (rounded) on relax/autopilot
        // boards, total score on vanilla — matching the leaderboard's sort metric.
        var leaderboardValue = showPp ? (long)Math.Round(GameMode.BoardPp(s.Pp, s.BoardPp), MidpointRounding.AwayFromZero) : s.ScoreValue;
        // Format 1 has the date as text, later ones as unix time; "has a replay" came with format 4.
        var date = formatVersion <= 1
            ? s.SubmittedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : s.SubmittedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{s.Id}|{username}|{leaderboardValue}|{s.MaxCombo}|{s.Count50}|{s.Count100}|{s.Count300}|{s.CountMiss}|{s.CountKatu}|{s.CountGeki}|{(s.Perfect ? 1 : 0)}|{s.Mods}|{s.UserId}|{rank}|{date}");
        return formatVersion >= 4 ? line + (hasReplay ? "|1" : "|0") : line;
    }

    /// <summary>
    /// A score line for osu-getscores2.php and 3 (b337–b394a): "perfect" as True/False, the player's avatar
    /// file in place of the rank (the client fetches it from <c>/forum/download.php?avatar=</c>), and the date
    /// as text (b337 can't read anything else).
    /// </summary>
    internal static string FormatOldestScoreLine(Score s, string username, bool showPp)
    {
        var leaderboardValue = showPp ? (long)Math.Round(GameMode.BoardPp(s.Pp, s.BoardPp), MidpointRounding.AwayFromZero) : s.ScoreValue;
        var date = s.SubmittedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        return string.Create(CultureInfo.InvariantCulture,
            $"{s.Id}|{username}|{leaderboardValue}|{s.MaxCombo}|{s.Count50}|{s.Count100}|{s.Count300}|{s.CountMiss}|{s.CountKatu}|{s.CountGeki}|{(s.Perfect ? "True" : "False")}|{s.Mods}|{s.UserId}|{s.UserId}.png|{date}");
    }

    /// <summary>
    /// A map's status in the leaderboard reply's format version <paramref name="formatVersion"/> (`vv`).
    /// Today's (4): 2 ranked, 3 approved, 4 qualified, 5 loved. Format 3 had no loved (sent as approved);
    /// formats 1–2 numbered ranked 4 and qualified 2 as well. An old client waits forever on a number it
    /// doesn't know.
    /// </summary>
    internal static int StatusFor(int status, int formatVersion) => formatVersion switch
    {
        >= 4 => status,
        3 => status == 5 ? 3 : status,
        _ => status switch { 2 => 4, 4 => 2, 5 => 3, _ => status },
    };

    /// <summary>
    /// A map's status for osu-getscores<paramref name="version"/>.php: -1 not submitted, 0 pending, 1 update
    /// available, 2 ranked, 3 approved. Those builds have no qualified or loved; both go as approved (a
    /// board, no pp). getscores2 (b337, b370) has no approved either: "3" would be read as a score there.
    /// </summary>
    internal static string EarlyStatus(RankedStatus status, int version = 6) => status switch
    {
        RankedStatus.Ranked => "2",
        RankedStatus.Approved or RankedStatus.Qualified or RankedStatus.Loved => version <= 2 ? "2" : "3",
        RankedStatus.UpdateAvailable => "1",
        RankedStatus.NotSubmitted => "-1",
        _ => "0",
    };

    private static readonly string UpdateAvailable = string.Create(CultureInfo.InvariantCulture, $"{(int)RankedStatus.UpdateAvailable}|false");

    /// <summary>
    /// Whether the client's map (file <c>f</c> of set <c>i</c>) is an outdated copy: a difficulty of that
    /// name is known here, or osu! has one in the set (bancho.py's check).
    /// </summary>
    private static async Task<bool> IsOutdatedAsync(HttpContext context, BeatmapService beatmaps, CancellationToken cancellationToken)
    {
        var filename = context.Request.Query["f"].ToString();
        if (filename.Length == 0)
            return false;
        if (context.RequestServices.GetService<TomYum.Persistence.OsuWeb.OsuWebStableClient>() is { } website
            && (await website.FindByFilenamesAsync([filename], cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            return true;
        }
        if (!int.TryParse(context.Request.Query["i"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var setId) || setId <= 0)
            return false;
        IReadOnlyList<TomYum.Domain.Entities.Beatmap> set;
        try
        {
            set = await beatmaps.FetchSetOnceAsync(setId, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return false; // osu! unreachable: say "not submitted", as before
        }
        return set.Any(b => string.Equals(OsuFileName.For(b.Artist, b.Title, b.Creator, b.Version), filename, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly string NotSubmitted =
        string.Create(CultureInfo.InvariantCulture, $"{(int)RankedStatus.NotSubmitted}|false");
}

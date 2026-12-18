using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using TomYum.Server.Bancho;

namespace TomYum.Server;

/// <summary>
/// Per-address limits on the few endpoints anyone may call without signing in that make the server log, calculate
/// or ask osu! for something. Counted per client address as our proxy gives it (<see cref="LoginIps.ClientAddress"/>),
/// on each node; loopback and private addresses (the stack itself, a bench) aren't limited. Generous: many players
/// share one address behind a carrier NAT, and song select asks a lot while scrolling.
/// </summary>
public static class AddressLimits
{
    /// <summary>Stable's crash reports (<c>/web/osu-error.php</c>): written to the log.</summary>
    public const string ClientErrors = "address:client-errors";

    /// <summary>Star ratings with mods (<c>/difficulty-rating</c>): a calculation, maybe a map from osu!.</summary>
    public const string StarRatings = "address:star-ratings";

    /// <summary>Map files by name (<c>/web/maps/{file}</c>): fetched from osu! when we don't have them.</summary>
    public const string MapFiles = "address:map-files";

    /// <summary>Avatars by username (<c>/u/{name}</c>): may query osu! API v2 on cache miss.</summary>
    public const string Avatars = "address:avatars";

    /// <summary>Beatmap set downloads (<c>/d/{setId}</c>): may proxy full .osz streams for legacy clients.</summary>
    public const string Downloads = "address:downloads";

    /// <summary>Beatmap leaderboards and statuses (<c>/web/osu-osz2-getscores.php</c>, <c>/web/osu-getstatus.php</c>).</summary>
    public const string ScoreBoards = "address:score-boards";

    /// <summary>Song-select beatmap info batches (<c>/web/osu-getbeatmapinfo.php</c>).</summary>
    public const string MapInfo = "address:map-info";

    /// <summary>Cached static assets (<c>assets.&lt;domain&gt;</c>): fetched from osu! on cache miss.</summary>
    public const string Assets = "address:assets";

    /// <summary>In-game registration (<c>POST /users</c>).</summary>
    public const string Registration = "address:registration";

    /// <summary>Registers the policies (<c>AddRateLimiter</c>); answer 429 when over.</summary>
    public static IServiceCollection AddAddressLimits(this IServiceCollection services) =>
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(ClientErrors, context => PerAddress(context, ClientErrors, 20));
            options.AddPolicy(StarRatings, context => PerAddress(context, StarRatings, 600));
            options.AddPolicy(MapFiles, context => PerAddress(context, MapFiles, 600));
            options.AddPolicy(Avatars, context => PerAddress(context, Avatars, 300));
            options.AddPolicy(Downloads, context => PerAddress(context, Downloads, 120));
            options.AddPolicy(ScoreBoards, context => PerAddress(context, ScoreBoards, 600));
            options.AddPolicy(MapInfo, context => PerAddress(context, MapInfo, 120));
            options.AddPolicy(Assets, context => PerAddress(context, Assets, 600));
            options.AddPolicy(Registration, context => PerAddress(context, Registration, 30));
        });

    private static RateLimitPartition<string> PerAddress(HttpContext context, string policy, int perMinute)
    {
        var address = LoginIps.ClientAddress(context) ?? string.Empty;
        if (IPAddress.TryParse(address, out var parsed) && LoginIps.IsPrivate(parsed))
            return RateLimitPartition.GetNoLimiter(string.Empty);
        return RateLimitPartition.GetFixedWindowLimiter(policy + "|" + address, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = perMinute,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        });
    }
}

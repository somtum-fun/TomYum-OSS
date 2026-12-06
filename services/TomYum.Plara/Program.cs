using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TomYum.Plara;

// Pla-ra sidecar (docs/plara.md): POST /pp (a play's pp and stars), POST /stars (a map's stars), POST /pp-calc (what a pass would be worth,
// for the website's pp calculator), GET /version (what it
// runs: Pla-ra's version, osu!'s and the rulesets it rates), GET /health.
var builder = WebApplication.CreateBuilder(args);

builder.WebHost.UseUrls($"http://0.0.0.0:{Environment.GetEnvironmentVariable("PORT") ?? "9100"}");
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    o.SerializerOptions.PropertyNameCaseInsensitive = true;
});
builder.Services.AddHttpClient(PlaraService.HttpClientName, c =>
{
    c.Timeout = TimeSpan.FromSeconds(60);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("TomYum-Plara/1.0");
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    ConnectCallback = async (context, cancellationToken) =>
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken).ConfigureAwait(false);
        var publicIps = addresses.Where(IsPublicIp).ToArray();
        if (publicIps.Length == 0)
            throw new HttpRequestException($"Refused non-public address for {context.DnsEndPoint.Host}.");
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(publicIps, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    },
});
builder.Services.AddSingleton(new PlaraOptions(
    RulesetDirectory: Environment.GetEnvironmentVariable("PLARA_RULESET_DIR") ?? "data/plara-rulesets",
    OsuDirectory: Environment.GetEnvironmentVariable("OSU_CACHE_DIR") ?? "data/osu-cache"));
builder.Services.AddMemoryCache(o => o.SizeLimit = 200_000);
builder.Services.AddSingleton<PlaraService>();

var plaraKey = Environment.GetEnvironmentVariable("PLARA_KEY")?.Trim();
var plaraKeyBytes = string.IsNullOrEmpty(plaraKey) ? null : Encoding.UTF8.GetBytes(plaraKey);

var app = builder.Build();

bool Authorized(HttpContext ctx) =>
    plaraKeyBytes is null
    || (ctx.Request.Headers.TryGetValue("X-Plara-Key", out var header)
        && CryptographicOperations.FixedTimeEquals(plaraKeyBytes, Encoding.UTF8.GetBytes(header.ToString())));

app.MapGet("/health", () => "ok");
app.MapGet("/version", () => new
{
    Version = Somtum.Plara.PlaraProfiles.VERSION,
    OsuGame = typeof(osu.Game.OsuGameBase).Assembly.GetName().Version?.ToString(),
    Profiles = Somtum.Plara.PlaraProfiles.All
        .OrderBy(p => p.Assembly, StringComparer.Ordinal)
        .Select(p => new { p.Assembly, Source = p.Source.ToString().ToLowerInvariant(), p.Scale, p.GivesPp }),
});
app.MapPost("/pp", async (HttpContext ctx, PpRequest request, PlaraService plara, CancellationToken ct) =>
    Authorized(ctx) ? Results.Ok(await plara.PpAsync(request, ct).ConfigureAwait(false)) : Results.Unauthorized());
app.MapPost("/stars", async (HttpContext ctx, StarsRequest request, PlaraService plara, CancellationToken ct) =>
    Authorized(ctx) ? Results.Ok(await plara.StarsAsync(request, ct).ConfigureAwait(false)) : Results.Unauthorized());
app.MapPost("/pp-calc", async (HttpContext ctx, PpCalcRequest request, PlaraService plara, CancellationToken ct) =>
    Authorized(ctx) ? Results.Ok(await plara.PpCalcAsync(request, ct).ConfigureAwait(false)) : Results.Unauthorized());

app.Run();

static bool IsPublicIp(IPAddress ip)
{
    if (ip.IsIPv4MappedToIPv6)
        ip = ip.MapToIPv4();
    if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        return false;
    var b = ip.GetAddressBytes();
    if (ip.AddressFamily == AddressFamily.InterNetwork)
    {
        return b[0] != 0
               && b[0] != 10
               && b[0] != 127
               && !(b[0] == 100 && b[1] >= 64 && b[1] <= 127)
               && !(b[0] == 169 && b[1] == 254)
               && !(b[0] == 172 && b[1] >= 16 && b[1] <= 31)
               && !(b[0] == 192 && b[1] == 168);
    }
    return !ip.IsIPv6LinkLocal && !ip.IsIPv6SiteLocal && (b[0] & 0xfe) != 0xfc;
}

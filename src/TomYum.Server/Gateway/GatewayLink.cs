using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using TomYum.Server.Irc;

namespace TomYum.Server.Gateway;

/// <summary>Settings for the link with TomYum.Gateway (section <c>Gateway</c>, docs/gateway.md).</summary>
public sealed class GatewayOptions
{
    public const string SectionName = "Gateway";

    /// <summary>
    /// The secret the gateway sends with every request (the same <c>Gateway:Key</c> on both). Empty
    /// turns the link off: the player address it passes on isn't trusted and its IRC relay is refused.
    /// </summary>
    public string Key { get; set; } = string.Empty;

    public bool Enabled => Key.Length > 0;
}

/// <summary>
/// The main server's side of TomYum.Gateway, the edge that takes raw TCP (pre-2014 bancho on
/// <c>server.&lt;domain&gt;</c>, IRC) so the main server only ever needs HTTPS. The gateway carries
/// each connection over a WebSocket; this trusts the player address it passes on (when its key
/// checks out) and runs the connections: bancho as TCP bancho's sessions, IRC as IRC sessions.
/// </summary>
public static class GatewayLink
{
    /// <summary>The gateway's secret (<see cref="GatewayOptions.Key"/>).</summary>
    public const string KeyHeader = "X-TomYum-Gateway-Key";

    /// <summary>The player's address as the gateway saw it.</summary>
    public const string ClientIpHeader = "X-TomYum-Gateway-Ip";

    /// <summary>
    /// For requests from the gateway: the player's address replaces the gateway's in <c>X-Real-IP</c>
    /// (what login IPs, countries and limits use), and Cloudflare's <c>CF-IPCountry</c> (the
    /// gateway's country) is dropped so the country comes from the player's address. Anything else
    /// claiming a player address has it ignored.
    /// </summary>
    public static IApplicationBuilder UseGatewayLink(this IApplicationBuilder app, GatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return app.Use(async (context, next) =>
        {
            var headers = context.Request.Headers;
            if (headers.ContainsKey(ClientIpHeader))
            {
                if (IsGateway(context, options) && IPAddress.TryParse(headers[ClientIpHeader].ToString().Trim(), out var player))
                {
                    headers["X-Real-IP"] = player.ToString();
                    context.Items[TomYum.Server.Bancho.LoginIps.GatewayClientItem] = player.ToString();
                    headers.Remove("CF-IPCountry");
                }
                headers.Remove(ClientIpHeader);
            }
            await next(context).ConfigureAwait(false);
        });
    }

    /// <summary>Whether the request carries the gateway's key.</summary>
    public static bool IsGateway(HttpContext context, GatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Enabled)
            return false;
        var sent = context.Request.Headers[KeyHeader].ToString();
        return sent.Length > 0 && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(sent), Encoding.UTF8.GetBytes(options.Key));
    }

    /// <summary>
    /// <c>/_gateway/bancho</c> on the bancho hosts: one TCP bancho connection the gateway accepted, as
    /// a WebSocket carrying its bytes both ways, run like a connection on the TCP bancho ports
    /// (<see cref="TomYum.Server.Bancho.TcpBanchoServer"/>). Only for the gateway (404 otherwise).
    /// </summary>
    public static void MapGatewayBancho(this IEndpointRouteBuilder app, string[] hosts)
    {
        var banchoLimit = new TomYum.Server.Irc.IrcConnectionLimit(16);
        app.Map("/_gateway/bancho", async (HttpContext context, GatewayOptions options, IServiceProvider services,
            ILogger<TomYum.Server.Bancho.TcpBanchoServer> logger, IHostApplicationLifetime lifetime) =>
        {
            if (!IsGateway(context, options) || !context.WebSockets.IsWebSocketRequest)
                return Results.NotFound();

            // The gateway's player address, put in X-Real-IP by UseGatewayLink.
            var player = IPAddress.TryParse(TomYum.Server.Bancho.LoginIps.ClientAddress(context), out var parsed)
                ? (parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed)
                : null;
            var counted = player is not null && !TomYum.Server.Bancho.LoginIps.IsPrivate(player);
            if (counted && !banchoLimit.TryAdd(player!))
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);

            try
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
                await using var stream = WebSocketStream.Create(socket, WebSocketMessageType.Binary, ownsWebSocket: false);
                using var session = new TomYum.Server.Bancho.TcpBanchoSession(stream, player, services, logger);
                using var stopping = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);
                await RunAsync(session.RunAsync, stopping.Token).ConfigureAwait(false);
                await CloseAsync(socket).ConfigureAwait(false);
                return Results.Empty;
            }
            finally
            {
                if (counted)
                    banchoLimit.Remove(player!);
            }
        }).RequireHost(hosts);
    }

    /// <summary>
    /// <c>/_gateway/irc</c> on the bancho hosts: one IRC connection the gateway accepted, as a
    /// WebSocket carrying the IRC bytes both ways. Only for the gateway (404 otherwise).
    /// </summary>
    public static void MapGatewayIrc(this IEndpointRouteBuilder app, string[] hosts)
    {
        var ircLimit = new TomYum.Server.Irc.IrcConnectionLimit(16);
        app.Map("/_gateway/irc", async (HttpContext context, GatewayOptions options, IServiceProvider services, IHostApplicationLifetime lifetime) =>
        {
            if (!IsGateway(context, options) || !context.WebSockets.IsWebSocketRequest)
                return Results.NotFound();

            var clientAddress = TomYum.Server.Bancho.LoginIps.ClientAddress(context);
            var parsedIp = System.Net.IPAddress.TryParse(clientAddress, out var ip)
                ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip)
                : System.Net.IPAddress.None;
            var counted = parsedIp != System.Net.IPAddress.None && !TomYum.Server.Bancho.LoginIps.IsPrivate(parsedIp);
            if (counted && !ircLimit.TryAdd(parsedIp))
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);

            try
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
                await using var stream = WebSocketStream.Create(socket, WebSocketMessageType.Binary, ownsWebSocket: false);
                using var session = new TomYum.Server.Irc.IrcSession(
                    stream,
                    services.GetRequiredService<TomYum.Server.Irc.IrcOptions>(),
                    services.GetRequiredService<TomYum.Server.Irc.IrcTokens>(),
                    services.GetRequiredService<TomYum.Server.Bancho.PlayerRegistry>(),
                    services.GetRequiredService<TomYum.Server.Bancho.ChannelRegistry>(),
                    services.GetRequiredService<TomYum.Server.Bancho.MatchRegistry>(),
                    services.GetRequiredService<TomYum.Server.Bancho.Packets.BanchoPacketDispatcher>(),
                    services.GetRequiredService<IServiceScopeFactory>(),
                    services.GetRequiredService<ILogger<TomYum.Server.Irc.IrcSession>>())
                {
                    ClientAddress = clientAddress,
                };
                using var stopping = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);
                await RunAsync(session.RunAsync, stopping.Token).ConfigureAwait(false);
                await CloseAsync(socket).ConfigureAwait(false);
                return Results.Empty;
            }
            finally
            {
                if (counted)
                    ircLimit.Remove(parsedIp);
            }
        }).RequireHost(hosts);
    }

    /// <summary>
    /// Runs a relayed connection. The gateway drops the WebSocket without a close handshake when its
    /// client hangs up (a player closing the game, an uptime check that only connects): that's the
    /// connection ending, not an error.
    /// </summary>
    private static async Task RunAsync(Func<CancellationToken, Task> run, CancellationToken cancellationToken)
    {
        try
        {
            await run(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException)
        {
        }
    }

    private static async Task CloseAsync(WebSocket socket)
    {
        if (socket.State != WebSocketState.Open)
            return;
        try
        {
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
        }
    }
}

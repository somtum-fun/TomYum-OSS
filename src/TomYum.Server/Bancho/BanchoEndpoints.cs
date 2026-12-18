using TomYum.Bancho;
using TomYum.Server.Bancho.Packets;

namespace TomYum.Server.Bancho;

/// <summary>
/// Maps the osu!stable bancho HTTP surface. Stable rides over a single <c>POST /</c> on the
/// bancho subdomains (<c>c</c>/<c>c4</c>/<c>cho</c>): the first request (no <c>osu-token</c>
/// header) carries a plaintext login body; subsequent requests carry the token plus a binary
/// packet stream. See <c>memories/protocols/bancho-stable.md</c> §1–§3.
/// </summary>
/// <remarks>
/// Login mints a session and returns the success burst; authenticated polls decode the inbound
/// client packet stream via <see cref="BanchoPacketDispatcher"/>, then flush the player's
/// outbound queue plus anything a handler produced inline for the originator.
/// </remarks>
public static class BanchoEndpoints
{
    /// <summary>Response header carrying the minted session token on a successful login.</summary>
    private const string ChoTokenHeader = "cho-token";

    /// <summary>Request header identifying an existing bancho session on non-login requests.</summary>
    private const string OsuTokenHeader = "osu-token";

    private const string OctetStream = "application/octet-stream";

    /// <summary>Maximum request body for unauthenticated bancho login (8 KB).</summary>
    internal const int MaxLoginBodyBytes = 8 * 1024;

    /// <summary>Maximum request body for an authenticated bancho poll (4 MB).</summary>
    internal const int MaxPollBodyBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Registers the bancho <c>POST /</c> handler and a browser-facing <c>GET /</c> page,
    /// constrained to the bancho subdomains (<c>c</c>/<c>c4</c>/<c>ce</c>/<c>cho</c>) plus
    /// localhost for development. The host patterns come from <see cref="BanchoHosts.Bancho"/>.
    /// </summary>
    public static void MapBancho(this IEndpointRouteBuilder app, params string[] hosts)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Browsers hitting the bancho host get the animated osu!bancho-boat status page; the
        // osu! client only ever POSTs, so this never interferes with the protocol.
        app.MapGet("/", (TomYumVersion version) =>
                Results.Text(BanchoBoatPage.Render(version.Display), "text/html"))
            .RequireHost(hosts);

        app.MapPost("/", HandlePostAsync)
            .RequireHost(hosts);
    }

    private static async Task<IResult> HandlePostAsync(
        HttpContext context,
        BanchoLoginHandler loginHandler,
        BanchoPacketDispatcher dispatcher,
        PlayerRegistry registry,
        ChannelRegistry channels,
        MatchRegistry matches,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        // First contact: no osu-token header means the body is a plaintext login request.
        if (!context.Request.Headers.TryGetValue(OsuTokenHeader, out var tokenValues))
        {
            return await HandleLoginAsync(context, loginHandler, cancellationToken).ConfigureAwait(false);
        }

        var token = tokenValues.ToString();
        var player = registry.GetByToken(token);
        if (player is null
            && services.GetService<TomYum.Server.Cluster.ClusterForwarder>() is { } forwarder
            && PlayerRegistry.NodeOfToken(token) is not null)
        {
            // Another node's session (docs/scaling.md): its answer, passed back as it is.
            var forwardedBody = await ReadBodyBoundedAsync(context.Request, MaxPollBodyBytes, cancellationToken).ConfigureAwait(false);
            if (forwardedBody is null)
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            if (await forwarder.ForwardAsync(context, token, forwardedBody, cancellationToken).ConfigureAwait(false) is { } answer)
                return Results.Bytes(answer, OctetStream);
        }
        if (player is null)
        {
            // Unknown token (e.g. the server restarted): tell the client to reconnect.
            var writer = new BanchoPacketWriter(64);
            writer.WriteStringPacket(ServerPacketId.Notification, $"{services.GetRequiredService<TomYumVersion>().ServerName} has restarted — reconnecting.");
            writer.WritePacket(ServerPacketId.Restart, w => w.WriteInt32(0));
            return Results.Bytes(writer.ToArray(), OctetStream);
        }

        // Read the inbound packet stream, dispatch each packet (handlers may queue packets onto
        // this player or others), then flush this player's queue followed by anything the
        // handlers produced for the originator in-line.
        var body = await ReadBodyBoundedAsync(context.Request, MaxPollBodyBytes, cancellationToken).ConfigureAwait(false);
        if (body is null)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        var response = await BanchoExchange.RunAsync(player, body, dispatcher, registry, channels, matches, services).ConfigureAwait(false);
        return Results.Bytes(response, OctetStream);
    }

    /// <summary>Reads the request body up to <paramref name="maxBytes"/>; returns null if larger.</summary>
    internal static async Task<byte[]?> ReadBodyBoundedAsync(HttpRequest request, int maxBytes, CancellationToken cancellationToken)
    {
        if (request.ContentLength is long declared && declared > maxBytes)
            return null;
        using var buffer = new MemoryStream();
        var chunk = new byte[Math.Min(16 * 1024, maxBytes)];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static async Task<IResult> HandleLoginAsync(
        HttpContext context,
        BanchoLoginHandler loginHandler,
        CancellationToken cancellationToken)
    {
        if (context.Request.ContentLength is long declared && declared > MaxLoginBodyBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        var clustered = context.RequestServices.GetService<TomYum.Server.Cluster.PlayerAffinity>() is { Enabled: true };
        if (clustered)
            context.Request.EnableBuffering();
        var rawBytes = await ReadBodyBoundedAsync(context.Request, MaxLoginBodyBytes, cancellationToken).ConfigureAwait(false);
        if (rawBytes is null)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        var body = System.Text.Encoding.UTF8.GetString(rawBytes);

        // With the cluster on (docs/scaling.md): logged in on the player's home node (their session's, if they have one),
        // so what the server and its plugins keep about them is on one node.
        if (clustered
            && context.RequestServices.GetService<TomYum.Server.Cluster.PlayerAffinity>() is { } affinity
            && context.RequestServices.GetService<TomYum.Server.Cluster.ClusterForwarder>() is { } forwarder
            && body.Split('\n', 2)[0].Trim() is { Length: > 0 } loginName
            && await affinity.HomeOfAsync(loginName, cancellationToken).ConfigureAwait(false) is { } home)
        {
            context.Request.Body.Position = 0;
            if (await forwarder.ForwardToNodeAsync(context, home, cancellationToken).ConfigureAwait(false) is { } answered)
                return answered;
        }

        // Cloudflare's country, else the address's (GeoIP), else the account's own (the handler's fallback).
        var header = LoginIps.ProxyHeader(context, "CF-IPCountry");
        var countryIso = IpCountry.FromHeader(header)
                         ?? context.RequestServices.GetService<IpCountry>()?.Lookup(LoginIps.ClientAddress(context))
                         ?? string.Empty;
        var outcome = await loginHandler.HandleAsync(body, countryIso, cancellationToken, LoginIps.ClientAddress(context)).ConfigureAwait(false);

        // Where they logged in from, for staff (a failed login has no session).
        if (outcome.Token is { } token
            && context.RequestServices.GetService<PlayerRegistry>()?.GetByToken(token) is { } player
            && context.RequestServices.GetService<LoginIps>() is { } ips)
        {
            await ips.RecordAsync(player.UserId, LoginIps.ClientAddress(context)).ConfigureAwait(false);
        }
        var reply = BanchoExchange.LoginReply(outcome.Body, body,
            outcome.Token is { } loggedIn ? context.RequestServices.GetService<PlayerRegistry>()?.GetByToken(loggedIn) : null,
            context.RequestServices);

        // The client reads cho-token from the response header on every login attempt; on
        // failure the value is irrelevant (it branches on the USER_ID packet) but must exist.
        context.Response.Headers[ChoTokenHeader] = outcome.Token ?? "no-token";
        return Results.Bytes(reply, OctetStream);
    }
}

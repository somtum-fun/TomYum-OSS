using TomYum.Server.OsuWeb;

namespace TomYum.Server.Bancho;

/// <summary>
/// Maps the osu!stable in-game registration endpoint (<c>POST /users</c>), served on the
/// <c>osu.</c> host. The client posts a multipart form with <c>user[username]</c>,
/// <c>user[user_email]</c>, <c>user[password]</c>, and a <c>check</c> flag; it validates on
/// every keystroke (<c>check != 0</c>) and creates on final submit (<c>check == 0</c>).
/// See <c>memories/protocols/bancho-stable.md</c> §3.
/// <para>
/// Lazer posts its sign-up to the same path with the same <c>osu!</c> User-Agent, and its sign-up
/// request carries no <c>X-Api-Version</c> header, so the proxy can't always tell the two apart.
/// A form without stable's <c>check</c> flag is lazer's: it is passed on unchanged to osu-web
/// (<c>OsuWeb:InteropUrl</c>), whose JSON reply lazer understands.
/// </para>
/// </summary>
public static class RegistrationEndpoints
{
    /// <summary>
    /// Registers the <c>POST /users</c> in-game registration handler, constrained to the
    /// <c>osu.</c> host (plus localhost for development). The host patterns come from
    /// <see cref="BanchoHosts.Web"/>.
    /// </summary>
    public static void MapRegistration(this IEndpointRouteBuilder app, params string[] hosts)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapPost("/users", HandleRegisterAsync)
            .RequireHost(hosts)
            .RequireRateLimiting(AddressLimits.Registration);
    }

    private static async Task<IResult> HandleRegisterAsync(
        HttpContext context,
        RegistrationService registration,
        IOsuWebSync osuWebSync,
        ILogger<RegistrationService> logger,
        CancellationToken cancellationToken)
    {
        if (!context.Request.HasFormContentType)
        {
            return Results.Text("Missing required params", "text/plain", statusCode: 400);
        }

        // Buffered so lazer's request can be passed on to osu-web byte for byte after reading it.
        context.Request.EnableBuffering();
        var form = await context.Request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
        // Which fields a client sends (never their values): what tells a new build's sign-up apart.
        logger.LogInformation("Game sign-up: fields {Fields}, Accept {Accept}; {Path}.", string.Join(",", form.Keys.Order(StringComparer.Ordinal)),
            context.Request.Headers.Accept.ToString(), form.ContainsKey("check") ? "stable's (here)" : "lazer's (to osu-web)");
        if (!form.ContainsKey("check") &&
            context.RequestServices.GetService<OsuWebInteropOptions>() is { InteropUrl: { Length: > 0 } osuWebUrl })
        {
            return await ForwardToOsuWebAsync(context, osuWebUrl, logger, cancellationToken).ConfigureAwait(false);
        }

        var username = form["user[username]"].ToString();
        var email = form["user[user_email]"].ToString();
        var password = form["user[password]"].ToString();
        var checkRaw = form["check"].ToString();

        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(email) ||
            string.IsNullOrEmpty(password) || string.IsNullOrEmpty(checkRaw))
        {
            return Results.Text("Missing required params", "text/plain", statusCode: 400);
        }

        // check == 0 means "create the account"; any non-zero value is validate-only.
        var create = int.TryParse(checkRaw, out var check) && check == 0;

        var ip = LoginIps.ClientAddress(context);
        var header = LoginIps.ProxyHeader(context, "CF-IPCountry");
        var countryIso = IpCountry.FromHeader(header)
                         ?? context.RequestServices.GetService<IpCountry>()?.Lookup(ip)
                         ?? "xx";
        var country = countryIso.ToLowerInvariant();

        // bancho.py's field rules first, then the website's sign-up rules (IP bans, a real email address, one account per
        // network a day, no VPN, proxy or hosting network; osu-web's TomYumRegistrationGuard, the same
        // rules lazer's sign-up goes through), then the account.
        var result = await registration
            .RegisterAsync(username, email, password, create: false, country, cancellationToken)
            .ConfigureAwait(false);
        if (!result.IsValid)
            return FormErrors(result.Errors);

        var blocked = await osuWebSync
            .CheckRegistrationAsync(ip, username, email, countryIso, quick: !create, cancellationToken)
            .ConfigureAwait(false);
        if (blocked is not null)
        {
            // Not about one field: on the last one, as bancho.py put "registration disabled".
            return FormErrors(new Dictionary<string, string> { ["password"] = blocked });
        }

        if (create)
        {
            result = await registration
                .RegisterAsync(username, email, password, create: true, country, cancellationToken, ip)
                .ConfigureAwait(false);
            if (!result.IsValid)
                return FormErrors(result.Errors);
        }

        // Website search and the sign-up rules' count (osu-web mode). Best-effort: the account exists either way.
        if (result.Created is { } created)
        {
            try
            {
                await osuWebSync.RegistrationCreatedAsync(created.Id, created.Username, ip, countryIso, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Telling osu-web's sign-up rules about new account {UserId} failed", created.Id);
            }

            try
            {
                await osuWebSync.AccountCreatedAsync(created.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "osu-web search update for new account {UserId} failed", created.Id);
            }
        }

        // The client only proceeds when the body is exactly "ok" (both validate and create).
        return Results.Text("ok", "text/plain");
    }

    /// <summary>Request headers not copied when passing lazer's sign-up on (connection/proxy headers we set ourselves).</summary>
    private static readonly HashSet<string> SkippedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Content-Type", "Connection", "Keep-Alive", "Transfer-Encoding",
        "Upgrade", "TE", "Trailer", "Proxy-Connection", "Expect",
        "X-Forwarded-For", "X-Real-IP", "CF-Connecting-IP", "Forwarded",
    };

    /// <summary>
    /// Cloudflare's visitor-location headers (Cf-Region "Västra Götaland", Cf-Ipcity, ...) can hold
    /// non-ASCII text, and HttpClient refuses to send any such header, which failed the whole sign-up
    /// with a 502. osu-web reads only CF-Connecting-IP and CF-IPCountry (the new account's country),
    /// both always ASCII: those are kept; other Cf-* headers and any non-ASCII header are dropped.
    /// </summary>
    private static bool ShouldForwardHeader(string name, Microsoft.Extensions.Primitives.StringValues values)
    {
        if (name.StartsWith("Cf-", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("CF-Connecting-IP", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("CF-IPCountry", StringComparison.OrdinalIgnoreCase))
            return false;
        foreach (var value in values)
        {
            if (value is not null && !System.Text.Ascii.IsValid(value))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Passes lazer's sign-up on to osu-web's <c>POST /users</c> and relays its reply. The original
    /// Host and the proxy's forwarding headers (X-Forwarded-For, CF-Connecting-IP) go along, so osu-web
    /// (which trusts private networks as proxies) sees the player's address for its sign-up rules.
    /// </summary>
    private static async Task<IResult> ForwardToOsuWebAsync(
        HttpContext context,
        string osuWebUrl,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var request = context.Request;
        request.Body.Position = 0;

        using var forward = new HttpRequestMessage(HttpMethod.Post, $"{osuWebUrl.TrimEnd('/')}/users")
        {
            Content = new StreamContent(request.Body),
        };
        if (request.ContentType is { } contentType)
            forward.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        foreach (var (name, values) in request.Headers)
        {
            if (SkippedHeaders.Contains(name) || !ShouldForwardHeader(name, values))
                continue;
            forward.Headers.TryAddWithoutValidation(name, (IEnumerable<string?>)values);
        }

        forward.Headers.Host = request.Host.Value;

        // Forward only our trusted view of the client IP (never raw client-supplied XFF/CF-Connecting-IP).
        if (LoginIps.ClientAddress(context) is { Length: > 0 } clientIp)
        {
            forward.Headers.TryAddWithoutValidation("X-Real-IP", clientIp);
            forward.Headers.TryAddWithoutValidation("X-Forwarded-For", clientIp);
            forward.Headers.TryAddWithoutValidation("CF-Connecting-IP", clientIp);
        }

        // The new account's country: Cloudflare's when the request came through it, else our own lookup of the
        // player's address. A server not behind Cloudflare (dev) otherwise gave every lazer sign-up "XX".
        forward.Headers.Remove("CF-IPCountry");
        if ((IpCountry.FromHeader(LoginIps.ProxyHeader(context, "CF-IPCountry"))
             ?? context.RequestServices.GetService<IpCountry>()?.Lookup(LoginIps.ClientAddress(context))) is { } country)
            forward.Headers.TryAddWithoutValidation("CF-IPCountry", country.ToUpperInvariant());

        try
        {
            var http = context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(RegistrationEndpoints));
            using var response = await http.SendAsync(forward, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var type = response.Content.Headers.ContentType?.ToString() ?? "application/json";
            return Results.Content(body, type, statusCode: (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Passing lazer's sign-up on to osu-web failed");
            return Results.Json(new { error = "Sign-up is unavailable right now, please try again later." }, statusCode: 502);
        }
    }

    /// <summary>bancho.py's shape: <c>{"form_error": {"user": {"&lt;field&gt;": ["&lt;joined messages&gt;"]}}}</c>, HTTP 400.</summary>
    private static IResult FormErrors(IReadOnlyDictionary<string, string> errors)
    {
        var fields = errors.ToDictionary(kvp => kvp.Key, kvp => new[] { kvp.Value });
        return Results.Json(new { form_error = new { user = fields } }, statusCode: 400);
    }
}

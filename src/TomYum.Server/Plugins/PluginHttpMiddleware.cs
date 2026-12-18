using TomYum.Plugins.Abstractions;

namespace TomYum.Server.Plugins;

/// <summary>Wires the plugin HTTP route table into the request pipeline.</summary>
public static class PluginHttpMiddleware
{
    /// <summary>
    /// Adds terminal middleware that serves any request matching a plugin-registered route, and
    /// otherwise passes through to the rest of the pipeline. Add it before the bancho/web endpoints.
    /// </summary>
    public static void UsePluginRoutes(this WebApplication app, PluginRouteTable table)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(table);

        app.Use(async (context, next) =>
        {
            var request = context.Request;
            var hostLabel = FirstLabel(request.Host.Host);
            var match = table.Match(request.Method, request.Path.Value ?? "/", hostLabel);
            if (match is null)
            {
                await next().ConfigureAwait(false);
                return;
            }

            var userId = await ResolveUserIdAsync(context).ConfigureAwait(false);
            if (match.Route.RequireAuth && userId is null)
            {
                // Session-token auth is provided by the Session plugin (Phase 4); until then an
                // auth-required plugin route is unauthorized rather than silently public.
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            var headers = request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
            var query = request.Query.ToDictionary(q => q.Key, q => q.Value.ToString(), StringComparer.OrdinalIgnoreCase);
            var body = (request.ContentLength ?? 0) > 0 || request.Headers.ContainsKey("Transfer-Encoding") ? request.Body : null;

            var pluginRequest = new PluginHttpRequest(
                request.Method,
                request.Path.Value ?? "/",
                match.RouteValues,
                query,
                headers,
                body,
                userId);

            PluginHttpResponse response;
            try
            {
                response = await match.Route.Handler(pluginRequest, context.RequestAborted).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // a plugin route handler must not take down the whole request pipeline
            catch (Exception)
#pragma warning restore CA1031
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                return;
            }

            context.Response.StatusCode = response.StatusCode;
            context.Response.ContentType = response.ContentType;
            if (response.Headers is not null)
            {
                foreach (var (key, value) in response.Headers)
                    context.Response.Headers[key] = value;
            }

            // 204 and 304 have no body (Kestrel throws on a write, even an empty one).
            if (response.StatusCode is StatusCodes.Status204NoContent or StatusCodes.Status304NotModified)
                return;
            await context.Response.Body.WriteAsync(response.Body, context.RequestAborted).ConfigureAwait(false);
        });
    }

    /// <summary>The authenticated user id for this request, or null. Set by the Session plugin later.</summary>
    /// <summary>
    /// Who sent a plugin route's request: the one set for it by the host, else a lazer login's
    /// (<c>Authorization: Bearer</c>, checked as <see cref="Beatmaps.LazerTokens"/> does: the website's signature,
    /// lazer's client, not revoked). Null when neither.
    /// </summary>
    internal static async Task<long?> ResolveUserIdAsync(HttpContext context)
    {
        if (context.Items.TryGetValue("tomyum.plugin.userid", out var value) && value is long id)
            return id;
        if (!context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            || context.RequestServices?.GetService<Beatmaps.LazerTokens>() is not { } tokens)
        {
            return null;
        }
        if (await tokens.UserIdAsync(context.Request, context.RequestAborted).ConfigureAwait(false) is not { } lazer)
            return null;

        // Verify the account is still permitted to authenticate (not deleted/banned/locked).
        if (context.RequestServices?.GetService<TomYum.Domain.Repositories.IUserRepository>() is { } users)
        {
            var user = await users.GetByIdAsync(lazer, context.RequestAborted).ConfigureAwait(false);
            if (user is null || !await TomYum.Server.Bancho.AccountAccess.CanAuthenticateAsync(user, context.RequestServices, context.RequestAborted).ConfigureAwait(false))
                return null;
        }
        return lazer;
    }

    private static string? FirstLabel(string host)
    {
        var dot = host.IndexOf('.', StringComparison.Ordinal);
        return dot > 0 ? host[..dot] : null;
    }
}

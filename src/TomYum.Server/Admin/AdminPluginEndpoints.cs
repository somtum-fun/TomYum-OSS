using TomYum.Domain.Entities;
using TomYum.Domain.Repositories;
using TomYum.Server.Plugins;

namespace TomYum.Server.Admin;

/// <summary>Body of <c>POST /_admin/plugins/load</c>.</summary>
public sealed record LoadPluginRequest(string? Source);

/// <summary>
/// Runtime plugin inspection and hot-reload endpoints under <c>/_admin/plugins</c> (signed internal
/// admin API). Allows reloading, unloading, or loading plugins without restarting TomYum.
/// </summary>
public static class AdminPluginEndpoints
{
    public static void MapPlugins(this RouteGroupBuilder admin)
    {
        admin.MapGet("/plugins", (IPluginManager manager) => Results.Ok(manager.List()));

        admin.MapPost("/plugins/{id}/reload", async (
            string id,
            IPluginManager manager,
            IStaffLogRepository staffLog,
            HttpContext http,
            CancellationToken cancellationToken) =>
        {
            var result = await manager.ReloadAsync(id, cancellationToken).ConfigureAwait(false);
            await LogAsync(staffLog, http, "plugin.reloaded", result.PluginId ?? id,
                result.Ok ? $"reloaded {result.PluginId} v{result.Version}" : $"reload failed: {result.Error}",
                result.Ok ? "ok" : "error", cancellationToken).ConfigureAwait(false);
            return result.Ok ? Results.Ok(result) : Results.BadRequest(result);
        });

        admin.MapPost("/plugins/{id}/unload", async (
            string id,
            IPluginManager manager,
            IStaffLogRepository staffLog,
            HttpContext http,
            CancellationToken cancellationToken) =>
        {
            var result = await manager.UnloadAsync(id, cancellationToken).ConfigureAwait(false);
            await LogAsync(staffLog, http, "plugin.unloaded", result.PluginId ?? id,
                result.Ok ? $"unloaded {result.PluginId} v{result.Version}" : $"unload failed: {result.Error}",
                result.Ok ? "ok" : "error", cancellationToken).ConfigureAwait(false);
            return result.Ok ? Results.Ok(result) : Results.NotFound(result);
        });

        admin.MapPost("/plugins/load", async (
            LoadPluginRequest request,
            IPluginManager manager,
            IStaffLogRepository staffLog,
            HttpContext http,
            CancellationToken cancellationToken) =>
        {
            var source = request.Source?.Trim();
            if (string.IsNullOrEmpty(source))
                return Results.BadRequest(new { error = "Source folder or DLL name is required." });

            var result = await manager.LoadAsync(source, cancellationToken).ConfigureAwait(false);
            await LogAsync(staffLog, http, "plugin.loaded", result.PluginId ?? source,
                result.Ok ? $"loaded {result.PluginId} v{result.Version} from {result.Source}" : $"load failed: {result.Error}",
                result.Ok ? "ok" : "error", cancellationToken).ConfigureAwait(false);
            return result.Ok ? Results.Ok(result) : Results.BadRequest(result);
        });

        admin.MapPost("/plugins/reload-all", async (
            IPluginManager manager,
            IStaffLogRepository staffLog,
            HttpContext http,
            CancellationToken cancellationToken) =>
        {
            var result = await manager.ReloadAllAsync(cancellationToken).ConfigureAwait(false);
            await LogAsync(staffLog, http, "plugin.reloaded_all", "all",
                $"reloaded all plugins: unloaded={result.Unloaded}, loaded={result.Loaded}, errors={result.Errors.Count}",
                result.Errors.Count == 0 ? "ok" : "partial", cancellationToken).ConfigureAwait(false);
            return Results.Ok(result);
        });
    }

    private static async Task LogAsync(
        IStaffLogRepository staffLog,
        HttpContext http,
        string action,
        string subject,
        string summary,
        string result,
        CancellationToken cancellationToken)
    {
        try
        {
            await staffLog.AddAsync(new StaffLogEntry
            {
                ActorId = AdminEndpoints.ActorId(http),
                Action = action,
                Summary = $"[{subject}] {summary}",
                Result = result,
            }, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031
        catch { /* staff log failure must not fail the admin response */ }
#pragma warning restore CA1031
    }
}

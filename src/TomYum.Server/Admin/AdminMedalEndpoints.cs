using TomYum.Server.Achievements;

namespace TomYum.Server.Admin;

/// <summary>A custom medal's rule to check.</summary>
/// <param name="Rule">The rule (bancho.py's condition language).</param>
public sealed record MedalRuleRequest(string? Rule);

/// <summary>
/// Custom medals for the website (players' requests, the medal team's panel): rules are checked by
/// TomYum's own reader (<see cref="MedalRule"/>), so the website accepts exactly what the game can
/// judge, and the game reads the approved medals again right after one changes.
/// </summary>
public static class AdminMedalEndpoints
{
    public static void MapCustomMedals(this RouteGroupBuilder admin)
    {
        ArgumentNullException.ThrowIfNull(admin);
        // { valid, error }: error says what isn't allowed ("disallowed name: foo").
        admin.MapPost("/medals/rule", (MedalRuleRequest request) =>
            MedalRule.TryParse(request?.Rule, out _, out var error)
                ? Results.Ok(new { valid = true, error = (string?)null })
                : Results.Ok(new { valid = false, error }));
        // The medals the game is judging plays with right now (what it read from the website).
        admin.MapGet("/medals", async (CustomMedals medals, CancellationToken cancellationToken) =>
            Results.Ok((await medals.AllAsync(cancellationToken).ConfigureAwait(false)).Select(m => new
            {
                id = m.Medal.Id,
                name = m.Medal.Name,
                rule = m.Rule.Text,
                statuses = m.Statuses.Order(),
            })));
        // After a medal is approved, changed or removed: plays judge the new list from now on.
        admin.MapPost("/medals/refresh", (CustomMedals medals, TomYum.Server.Cluster.ClusterBus bus) =>
        {
            medals.Invalidate();
            // Every node of the cluster reads them again too (docs/scaling.md).
            bus.Send(new TomYum.Server.Cluster.ClusterMessage(CustomMedals.RefreshKind));
            return Results.Ok(new { ok = true });
        });
    }
}

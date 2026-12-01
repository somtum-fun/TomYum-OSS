namespace TomYum.Plugins.Abstractions;

/// <summary>
/// Ends a player's bancho session, published to plugins via <see cref="IPluginContext.GetHostService{TService}"/>
/// (untrusted plugins too): e.g. the client anti-cheat ending the session of a build that's no longer accepted.
/// </summary>
public interface IHostPlayerControl
{
    /// <summary>
    /// Ends <paramref name="userId"/>'s session (a notification sent just before is usually not read). With
    /// <paramref name="refuseSameBuild"/>, a login from that account on the same client version is refused for an hour
    /// with <paramref name="reason"/> as osu!'s login error (a different build gets in at once); use it only for builds
    /// whose version string changes with every release. False when the player isn't online.
    /// </summary>
    Task<bool> EndSessionAsync(long userId, string reason, bool refuseSameBuild = true, CancellationToken cancellationToken = default);
}

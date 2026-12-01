using TomYum.Plugins.Abstractions;
using TomYum.Server.Bancho;

namespace TomYum.Server.Plugins;

/// <summary><see cref="IHostPlayerControl"/> over the live <see cref="PlayerRegistry"/>.</summary>
internal sealed class HostPlayerControl(PlayerRegistry players, BuildRefusals refusals, IServiceProvider services, ILogger<HostPlayerControl> logger)
    : IHostPlayerControl
{
    private const int MaxReason = 1000;

    public async Task<bool> EndSessionAsync(long userId, string reason, bool refuseSameBuild = true, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (userId is <= 0 or > int.MaxValue || userId == BanchoBot.UserId || players.GetByUserId((int)userId) is not { } player)
            return false;

        var text = reason.Length <= MaxReason ? reason : reason[..MaxReason];
        if (refuseSameBuild && player.Build.Version.Length > 0)
            refusals.Refuse(player.UserId, player.Build.Version, text);
        logger.LogWarning("A plugin ended {Username}'s session (id {UserId}, client {Version}){Refused}: {Reason}",
            player.Presence.Username, player.UserId, player.Build.Version, refuseSameBuild ? ", that build refused for an hour" : "", text);
        await SessionEnd.LogOutAsync(player, services, logger).ConfigureAwait(false);
        return true;
    }
}

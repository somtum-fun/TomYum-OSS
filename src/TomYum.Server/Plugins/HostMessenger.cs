using TomYum.Bancho;
using TomYum.Plugins.Abstractions;
using TomYum.Server.Bancho;

namespace TomYum.Server.Plugins;

/// <summary><see cref="IHostMessenger"/> over the live <see cref="PlayerRegistry"/>.</summary>
internal sealed class HostMessenger : IHostMessenger
{
    private readonly PlayerRegistry _players;

    public HostMessenger(PlayerRegistry players) => _players = players;

    public bool SendBotMessage(long userId, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (Find(userId) is not { } player)
            return false;

        var writer = new BanchoPacketWriter(64 + text.Length * 3);
        ChatEncoder.WriteMessage(writer, new BanchoMessage(BanchoBot.Name, text, player.Username, BanchoBot.UserId));
        _players.EnqueueToUser((int)userId, writer.ToArray());
        return true;
    }

    public bool SendNotification(long userId, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (Find(userId) is null)
            return false;

        var writer = new BanchoPacketWriter(16 + text.Length * 3);
        writer.WriteStringPacket(ServerPacketId.Notification, text);
        _players.EnqueueToUser((int)userId, writer.ToArray());
        return true;
    }

    // The player online here, or on another of the cluster's nodes (docs/scaling.md): their name, or null when offline.
    private (string Username, bool Here)? Find(long userId)
    {
        if (userId is <= 0 or > int.MaxValue || userId == BanchoBot.UserId)
            return null;
        if (_players.GetByUserId((int)userId) is { } here)
            return (here.Presence.Username, true);
        if (_players.Bus is not { Enabled: true })
            return null;
        return _players.FindAsync((int)userId).GetAwaiter().GetResult() is { Irc: false } elsewhere ? (elsewhere.Presence.Username, false) : null;
    }
}

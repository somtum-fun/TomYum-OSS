using TomYum.Bancho;

namespace TomYum.Server.Bancho.Packets.Match;

/// <summary>
/// MATCH_INVITE (87): invite another online player to the current match. Payload: i32 target_user_id.
/// Delivers MATCH_INVITE (88) as a message composite so the target sees an invite link.
/// </summary>
public sealed class MatchInviteHandler : IClientPacketHandler
{
    public ClientPacketId PacketId => ClientPacketId.MatchInvite;

    public async Task HandleAsync(ClientPacketContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var match = context.Matches.GetByUserId(context.Player.UserId);
        if (match is null) return;

        var now = DateTimeOffset.UtcNow;
        if (context.Player.IsRestricted || context.Player.IsSilenced(now))
            return;
        if (!context.Player.ChatRate.TryTake(now))
            return;

        if (context.Payload.Length < sizeof(int))
            return;

        var targetId = new BanchoPacketReader(context.Payload.Span).ReadInt32();
        if (targetId == context.Player.UserId || targetId <= 0)
            return;

        var target = context.Registry.GetByUserId(targetId);
        if (target is null)
        {
            // On another of the cluster's nodes (docs/scaling.md): a stand-in that passes the invite on.
            if (await context.Registry.FindAsync(targetId, cancellationToken).ConfigureAwait(false) is not { Local: null } elsewhere)
                return;
            var registry = context.Registry;
            target = new OnlinePlayer("cluster~invite", elsewhere.Presence)
            {
                Relay = bytes => registry.EnqueueToUser(targetId, bytes),
                Build = elsewhere.Build,
            };
        }

        const BanchoPrivileges Staff = BanchoPrivileges.Moderator | BanchoPrivileges.Developer | BanchoPrivileges.Owner;
        var isStaff = (context.Player.Presence.Privileges & Staff) != 0;
        if (!isStaff)
        {
            if (target.BlocksNonFriendDms && !target.Friends.Contains(context.Player.UserId))
                return;
            if (context.Services.GetService<TomYum.Domain.Repositories.IFriendRepository>() is { } friends
                && !await friends.MayMessageAsync(context.Player.UserId, targetId, cancellationToken).ConfigureAwait(false))
                return;
        }

        Send(match, context.Player, target);
    }

    /// <summary>
    /// Invites <paramref name="target"/> to <paramref name="match"/> from <paramref name="from"/> (also
    /// BanchoBot's <c>!mp invite</c>). Old builds (docs/old-clients.md) take an invite only as
    /// MATCH_INVITE (88), with the inviter as the target, as osuTitanic and bancho.py send it; today's
    /// client gets the same text as a plain message, whose link it shows.
    /// </summary>
    public static void Send(TomYum.Server.Bancho.Match match, OnlinePlayer from, OnlinePlayer target)
    {
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(target);

        var inviteText = $"Come join my multiplayer game: [osump://{match.Id}/{Uri.EscapeDataString(match.Password)} {match.Name}]";
        var sender     = from.Presence.Username;
        var message    = new BanchoMessage(sender, inviteText, target.Presence.Username, from.UserId);

        var w = new BanchoPacketWriter(256);
        if (target.Build.IsLegacy)
        {
            w.WritePacket(ServerPacketId.MatchInvite, pw =>
            {
                pw.WriteString(message.Sender);
                pw.WriteString(message.Text);
                pw.WriteString(message.Sender);
                pw.WriteInt32(message.SenderId);
            });
        }
        else
        {
            ChatEncoder.WriteMessage(w, message);
        }
        target.Enqueue(w.ToArray());
    }
}

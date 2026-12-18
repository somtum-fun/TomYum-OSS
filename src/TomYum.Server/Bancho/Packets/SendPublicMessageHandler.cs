using TomYum.Bancho;

namespace TomYum.Server.Bancho.Packets;

/// <summary>
/// SEND_PUBLIC_MESSAGE (id 1): the client posts a message to a channel. Payload is a message
/// composite (sender + text + target + sender_id) but the client→server sender fields are
/// ignored — the server fills them from the session. We broadcast SEND_MESSAGE (id 7) to every
/// member of the target channel except the sender, then let BanchoBot answer any <c>!</c>command.
/// </summary>
/// <remarks>
/// Messages to a channel the player is not a member of are dropped. Channel read/write privilege
/// gating is a later slice; for now membership is the only gate. BanchoBot's reply (if any) is
/// posted back to the same channel so everyone sees it.
/// </remarks>
public sealed class SendPublicMessageHandler : IClientPacketHandler
{
    private readonly BanchoBot _bot;
    private readonly ChatLog? _chatLog;
    private readonly OsuWeb.OsuWebChatBridge? _website;

    /// <summary>Creates the handler over the resident <see cref="BanchoBot"/> (for <c>!</c>commands), the chat log and the website chat link.</summary>
    public SendPublicMessageHandler(BanchoBot bot, ChatLog? chatLog = null, OsuWeb.OsuWebChatBridge? website = null)
    {
        _bot = bot;
        _chatLog = chatLog;
        _website = website;
    }

    /// <inheritdoc />
    public ClientPacketId PacketId => ClientPacketId.SendPublicMessage;

    /// <inheritdoc />
    public async Task HandleAsync(ClientPacketContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var (text, target) = ParseMessage(context.Payload.Span);

        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(target))
        {
            return;
        }

        // Long messages are cut; too many too fast are dropped, and the sender is told.
        text = ChatLimits.Cut(text, ChatLimits.MaxMessageLength);
        // Only staff (or tournament staff) running !mp bursts in a room's #mp_<id> skip the chat rate limit;
        // ordinary players cannot bypass ChatRate by prefixing messages with "!mp ".
        var refereeCommand = target.StartsWith("#mp_", StringComparison.Ordinal)
            && text.StartsWith("!mp ", StringComparison.OrdinalIgnoreCase)
            && ChannelLocks.IsStaff(context.Player.Presence.Privileges);
        if (!refereeCommand && !context.Player.ChatRate.TryTake(DateTimeOffset.UtcNow))
        {
            ChatEncoder.WriteMessage(context.Response, new BanchoMessage(BanchoBot.Name, ChatLimits.TooFast, target, BanchoBot.UserId));
            return;
        }

        // A /np in a channel (e.g. #multiplayer) also sets the map for BanchoBot's !map.
        if (NowPlaying.TryParse(text) is { } nowPlaying)
            context.Services.GetService<NowPlayingStore>()?.Set(context.Player.UserId, nowPlaying);

        ChatChannel? channel;
        OnlinePlayer? spectatorHost = null;  // #spectator: the host here, whose spectating it is
        int? hostElsewhere = null;           // #spectator: a host on another of the cluster's nodes
        if (target == "#multiplayer")
        {
            // The room the player is in, or the one a tournament client window follows.
            var matchForChannel = context.Matches.GetByUserId(context.Player.UserId)
                ?? (context.Player.WatchingMatchId is ushort watched ? context.Matches.Get(watched) : null);
            if (matchForChannel is null) return;
            channel = matchForChannel.Channel;
        }
        else if (target.StartsWith("#mp_", StringComparison.Ordinal))
        {
            // A room's chat from outside it (a referee): membership is checked below.
            if (MatchChat.FromChannelName(context.Matches, target) is not { } refereeRoom) return;
            channel = refereeRoom.Channel;
        }
        else if (target == "#spectator")
        {
            // The instance is owned by the host: the player is either watching someone (route to
            // that host's channel) or is itself the host (its own channel). Membership is checked below.
            var host = context.Player.SpectatingUserId is int hostId
                ? context.Registry.GetByUserId(hostId)
                : context.Player;
            if (host is null)
            {
                // Watching someone on another node (docs/scaling.md): their node has the channel.
                if (context.Player.SpectatingUserId is not int remoteHost || !context.Player.IsInChannel(target))
                    return;
                hostElsewhere = remoteHost;
                channel = new ChatChannel(target, string.Empty, autoJoin: false);
                channel.Join(context.Player);
            }
            else
            {
                spectatorHost = host;
                channel = host.SpectatorChannel;
            }
        }
        else
        {
            channel = context.Channels.Get(target);
        }

        // A room's chat: a member, or a session that joined its #mp_<id> (another window of the same account may hold
        // the account's place in the channel, e.g. a referee on IRC whose tournament client follows the room).
        if (channel is null || (channel.Match is { } talkRoom ? !MatchChat.MayTalk(talkRoom, context.Player) : !channel.Contains(context.Player.UserId)))
        {
            return;
        }

        // A locked channel (!lock): players' messages are dropped without a word, so a flood just stops; staff still talk.
        // A #spectator elsewhere is checked by the host's node (SpectatorCluster).
        var isStaff = ChannelLocks.IsStaff(context.Player.Presence.Privileges);
        if (channel.Locked && !isStaff)
        {
            return;
        }

        // Silenced and restricted players can't talk in channels; tell them why instead of dropping silently.
        var now = DateTimeOffset.UtcNow;
        if (context.Player.IsSilenced(now) || context.Player.IsRestricted)
        {
            var secondsLeft = context.Player.SilenceSecondsLeft(now);
            var notice = context.Player.IsRestricted
                ? "Your account is restricted, so you can't talk in public channels."
                : ModerationPackets.SilencedReply(secondsLeft);
            ChatEncoder.WriteMessage(context.Response, new BanchoMessage(BanchoBot.Name, notice, target, BanchoBot.UserId));
            if (!context.Player.IsRestricted)
                ModerationPackets.WriteSilenceEnd(context.Response, secondsLeft);
            return;
        }

        if (channel.StaffOnly && (context.Player.Presence.Privileges & (BanchoPrivileges.Moderator | BanchoPrivileges.Developer | BanchoPrivileges.Owner)) == 0)
        {
            ChatEncoder.WriteMessage(context.Response, new BanchoMessage(BanchoBot.Name, $"Only staff can post in {target}.", target, BanchoBot.UserId));
            return;
        }

        var sender = context.Player.Presence.Username;
        var message = new BanchoMessage(sender, text, target, context.Player.UserId);
        _chatLog?.Record(context.Player.UserId, sender, target, text);
        _website?.ForwardChannelMessage(context.Player.UserId, target, text);
        if (context.Services.GetService<TomYum.Plugins.Abstractions.IEventBus>() is { } events)
            await events.PublishAsync(new TomYum.Plugins.Abstractions.ChatMessageEvent(context.Player.UserId, sender, target, text), cancellationToken).ConfigureAwait(false);

        // Fan the message out to every other member of the channel.
        if (channel.Match is { } room)
        {
            // A room's chat: #multiplayer to whoever is in it, #mp_<id> to referees outside it.
            MatchChat.Post(room, sender, context.Player.UserId, text, exceptUserId: context.Player.UserId, registry: context.Registry);
        }
        else
        {
            var writer = new BanchoPacketWriter(128);
            ChatEncoder.WriteMessage(writer, message);
            Send(context, channel, spectatorHost, hostElsewhere, writer.ToArray(), context.Player.UserId);
        }

        // !lock / !unlock from staff applies to this channel; from anyone else BanchoBot refuses it below.
        string? reply;
        if (isStaff && ChannelLocks.Parse(text) is bool lockIt)
        {
            if (hostElsewhere is int remoteHost)
                ChannelLocks.SetSpectatorElsewhere(context.Registry, remoteHost, lockIt);
            else if (context.Channels.Get(channel.Name) == channel)
            {
                ChannelLocks.SetServerChannel(context.Channels, channel, lockIt);
                _website?.SetWebsiteModerated(channel);
            }
            else
                channel.Locked = lockIt;
            reply = ChannelLocks.Reply(target, lockIt, text);
        }
        else
        {
            // Let BanchoBot answer a command, posting its reply to the same channel.
            reply = await _bot.TryHandleCommandAsync(
                context.Player, text, context.Player.Presence.Privileges, target, cancellationToken).ConfigureAwait(false);
        }
        if (reply is not null && channel.Match is { } replyRoom)
        {
            MatchChat.Post(replyRoom, BanchoBot.Name, BanchoBot.UserId, reply, registry: context.Registry);
            _chatLog?.Record(BanchoBot.UserId, BanchoBot.Name, target, reply);
            _website?.ForwardChannelMessage(BanchoBot.UserId, target, reply);
        }
        else if (reply is not null)
        {
            var botWriter = new BanchoPacketWriter(128);
            ChatEncoder.WriteMessage(botWriter, new BanchoMessage(BanchoBot.Name, reply, target, BanchoBot.UserId));
            Send(context, channel, spectatorHost, hostElsewhere, botWriter.ToArray(), 0);
            _chatLog?.Record(BanchoBot.UserId, BanchoBot.Name, target, reply);
            _website?.ForwardChannelMessage(BanchoBot.UserId, target, reply);
        }
    }

    // A channel's members, a spectating's (here or on the host's node), or the server's channel on every node.
    private static void Send(ClientPacketContext context, ChatChannel channel, OnlinePlayer? spectatorHost, int? hostElsewhere, byte[] framed, int exceptUserId)
    {
        if (hostElsewhere is int remoteHost)
        {
            // BanchoBot's lines (exceptUserId 0) and staff's get through the host's lock.
            var mayPostLocked = exceptUserId == 0 || ChannelLocks.IsStaff(context.Player.Presence.Privileges);
            Spectate.SpectatorCluster.ChatElsewhere(remoteHost, exceptUserId, framed, context.Registry, mayPostLocked);
            if (exceptUserId != context.Player.UserId)
                context.Player.Enqueue(framed);
        }
        else if (spectatorHost is not null)
        {
            Spectate.SpectatorCluster.Chat(spectatorHost, framed, exceptUserId, context.Registry);
        }
        else
        {
            context.Channels.Broadcast(channel, framed, exceptUserId);
        }
    }

    /// <summary>
    /// Parses the message composite (sender + text + target + sender_id), returning only the text
    /// and target — the client-supplied sender fields are ignored. Synchronous because
    /// <see cref="BanchoPacketReader"/> is a ref struct and cannot live in an async method.
    /// </summary>
    private static (string Text, string Target) ParseMessage(ReadOnlySpan<byte> payload)
    {
        var reader = new BanchoPacketReader(payload);
        _ = reader.ReadString();          // sender (client-supplied, ignored)
        var text = reader.ReadString();
        var target = reader.ReadString(); // channel name, e.g. #osu
        _ = reader.ReadInt32();           // sender_id (client-supplied, ignored)
        return (text, target);
    }
}

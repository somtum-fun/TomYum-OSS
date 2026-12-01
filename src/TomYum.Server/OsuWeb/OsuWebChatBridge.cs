using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using StackExchange.Redis;
using TomYum.Bancho;
using TomYum.Domain.Entities;
using TomYum.Domain.Repositories;
using TomYum.Server.Bancho;

namespace TomYum.Server.OsuWeb;

/// <summary>A website chat message as osu-web's <c>TomYumChatBridge</c> publishes it.</summary>
public sealed record WebChatMessage(
    [property: JsonPropertyName("message_id")] long MessageId,
    [property: JsonPropertyName("sender_id")] int SenderId,
    [property: JsonPropertyName("sender")] string Sender,
    [property: JsonPropertyName("channel")] string? Channel,
    [property: JsonPropertyName("target_id")] int? TargetId,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("is_action")] bool IsAction);

/// <summary>
/// Links in-game chat with website (osu-web) chat, both ways:
/// <list type="bullet">
/// <item>Website → game: osu-web publishes every public-channel message and PM on Redis
/// (<see cref="RedisChannel"/>); they're delivered to the in-game channel's members or the PM's
/// recipient (not echoed to the sender's own game session) and logged.</item>
/// <item>Game → website: <see cref="ForwardChannelMessage"/> / <see cref="ForwardPrivateMessage"/>
/// queue messages that are posted through osu-web's InterOp in the background, so chat never waits
/// on the website. PMs to players who aren't in-game reach them on the website.</item>
/// </list>
/// The game's public channels are created on the website at startup. osu-web doesn't publish
/// messages it received from here, so nothing loops.
/// </summary>
public sealed class OsuWebChatBridge : BackgroundService
{
    /// <summary>The Redis channel osu-web publishes website messages on.</summary>
    public const string RedisChannel = "tomyum:chat";

    /// <summary>osu!stable's /me framing.</summary>
    private const string ActionPrefix = "\u0001ACTION ";

    private readonly Channel<Outbound> _outbound;

    /// <summary>The most messages sent to the website in one request.</summary>
    public const int BatchSize = 100;

    // Messages the queue had to drop (the website fell behind), reported once a minute.
    private long _dropped;
    private long _droppedReported;
    private readonly IServiceScopeFactory _scopes;
    private readonly PlayerRegistry _players;
    private readonly ChannelRegistry _channels;
    private readonly ChatLog _chatLog;
    private readonly ILogger<OsuWebChatBridge> _logger;
    private readonly IConnectionMultiplexer? _redis;
    private readonly NowPlayingStore? _nowPlaying;

    public OsuWebChatBridge(
        IServiceScopeFactory scopes,
        PlayerRegistry players,
        ChannelRegistry channels,
        ChatLog chatLog,
        ILogger<OsuWebChatBridge> logger,
        IConnectionMultiplexer? redis = null,
        NowPlayingStore? nowPlaying = null,
        TomYum.Server.Cluster.ClusterLeadership? leadership = null)
    {
        _outbound = Channel.CreateBounded<Outbound>(
            new BoundedChannelOptions(5_000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            _ => Interlocked.Increment(ref _dropped));
        _leadership = leadership;
        _scopes = scopes;
        _players = players;
        _channels = channels;
        _chatLog = chatLog;
        _logger = logger;
        _redis = redis;
        _nowPlaying = nowPlaying;
    }

    /// <summary>osu-web's default chat message limit (<c>CHAT_MESSAGE_LENGTH_LIMIT</c>); longer ones are refused.</summary>
    public const int WebsiteMessageLimit = 450;

    /// <summary>Queues an in-game channel message for website chat (only the registry's public channels exist there).</summary>
    public void ForwardChannelMessage(int senderId, string channel, string text)
    {
        if (_channels.Get(channel) is null)
            return;
        foreach (var part in SplitForWebsite(text))
            _outbound.Writer.TryWrite(new Outbound(senderId, channel, null, part));
    }

    /// <summary>
    /// Makes the website's copy of <paramref name="channel"/> moderated while it's locked or staff-only (<c>!lock</c>), so
    /// lazer and website users follow the lock too. In the background; a failure is logged.
    /// </summary>
    public void SetWebsiteModerated(ChatChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (_channels.Get(channel.Name) != channel)
            return;
        var entry = (channel.Name, channel.Topic, channel.StaffOnly || channel.Locked);
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var interop = scope.ServiceProvider.GetRequiredService<OsuWebInterop>();
                if (interop.IsConfigured)
                    await interop.EnsureChatChannelsAsync([entry]).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Couldn't change {Channel}'s lock on the website.", channel.Name);
            }
        });
    }

    /// <summary>Queues an in-game PM to <paramref name="targetName"/> for website chat.</summary>
    public void ForwardPrivateMessage(int senderId, string targetName, string text)
    {
        foreach (var part in SplitForWebsite(text))
            _outbound.Writer.TryWrite(new Outbound(senderId, null, targetName, part));
    }

    /// <summary>
    /// Splits a message into pieces the website accepts (<see cref="WebsiteMessageLimit"/>), at the
    /// last space before the limit where there is one. In-game chat has no such limit.
    /// </summary>
    public static IReadOnlyList<string> SplitForWebsite(string text, int limit = WebsiteMessageLimit)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parts = new List<string>();
        var rest = text.Trim();
        while (rest.Length > limit)
        {
            var cut = rest.LastIndexOf(' ', limit);
            if (cut <= limit / 2)
                cut = limit;
            parts.Add(rest[..cut].TrimEnd());
            rest = rest[cut..].TrimStart();
        }
        if (rest.Length > 0)
            parts.Add(rest);
        return parts;
    }

    private readonly TomYum.Server.Cluster.ClusterLeadership? _leadership;

    // Every node gets the website's messages and delivers them to its own players; with the cluster on
    // (docs/scaling.md) only the first to claim a message logs it, so the chat log has it once.
    private bool FirstToLog(long messageId)
    {
        if (_leadership is not { Clustered: true } || _redis is null)
            return true;
        try
        {
            return _redis.GetDatabase().StringSet($"tomyum:chatlog:web:{messageId}", _leadership.NodeId, TimeSpan.FromMinutes(10), When.NotExists);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            return true;
        }
    }

    /// <summary>Delivers a website message in-game (public for tests). Returns how many sessions got it.</summary>
    public int Deliver(WebChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var text = message.IsAction ? $"{ActionPrefix}{message.Content}\u0001" : message.Content;
        var delivered = 0;

        // A lazer /np (an action message) sets the player's map for BanchoBot's !map.
        if (message.IsAction && NowPlaying.TryParseAction(message.Content) is { } nowPlaying)
            _nowPlaying?.Set(message.SenderId, nowPlaying);

        if (message.Channel is { } channelName)
        {
            if (_channels.Get(channelName) is not { } channel)
                return 0;
            // A locked channel is moderated on the website, so what arrives from there was allowed (staff): no check here.

            var framed = Frame(new BanchoMessage(message.Sender, text, channel.Name, message.SenderId));
            foreach (var member in channel.Members.Where(m => m.UserId != message.SenderId))
            {
                member.Enqueue(framed);
                delivered++;
            }
            if (FirstToLog(message.MessageId))
                _chatLog.Record(message.SenderId, message.Sender, channel.Name, message.Content, origin: ChatOrigin.Website);
        }
        else if (message.TargetId is { } targetId)
        {
            // BanchoBot has a session nobody reads: it answers through AnswerWebsiteCommandAsync instead.
            var recipient = targetId == BanchoBot.UserId ? null : _players.GetByUserId(targetId);
            if (recipient is not null)
            {
                recipient.Enqueue(Frame(new BanchoMessage(message.Sender, text, recipient.Presence.Username, message.SenderId)));
                delivered++;
            }
            if (FirstToLog(message.MessageId))
                _chatLog.Record(message.SenderId, message.Sender, recipient?.Presence.Username ?? (targetId == BanchoBot.UserId ? BanchoBot.Name : $"#{targetId}"), message.Content, targetId);
        }

        return delivered;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The website may still be starting (e.g. both came up together): keep trying for a while.
        _ = Task.Run(async () =>
        {
            for (var attempt = 1; attempt <= 20 && !stoppingToken.IsCancellationRequested; attempt++)
            {
                if (await EnsureWebsiteChannelsAsync(lastAttempt: attempt == 20, stoppingToken).ConfigureAwait(false))
                    return;
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken).ConfigureAwait(false);
            }
        }, stoppingToken);

        if (_redis is not null)
        {
            var subscriber = _redis.GetSubscriber();
            await subscriber.SubscribeAsync(StackExchange.Redis.RedisChannel.Literal(RedisChannel), (_, value) => OnWebsiteMessage(value))
                .ConfigureAwait(false);
        }

        // Whatever is waiting goes in one request (up to BatchSize), so a busy channel doesn't fall behind.
        var batch = new List<Outbound>(BatchSize);
        var lastDropReport = DateTimeOffset.UtcNow;
        while (await _outbound.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
        {
            while (batch.Count < BatchSize && _outbound.Reader.TryRead(out var message))
                batch.Add(message);
            await SendBatchToWebsiteAsync(batch, stoppingToken).ConfigureAwait(false);
            batch.Clear();
            if (DateTimeOffset.UtcNow - lastDropReport >= TimeSpan.FromMinutes(1))
            {
                lastDropReport = DateTimeOffset.UtcNow;
                ReportDrops();
            }
        }
    }

    private void OnWebsiteMessage(RedisValue value)
    {
        try
        {
            if (JsonSerializer.Deserialize<WebChatMessage>(value.ToString()) is { } message)
            {
                Deliver(message);
                if (IsForBanchoBot(message))
                    _ = AnswerHereAsync(message);
            }
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Ignoring an unreadable website chat message.");
        }
    }

    // Every node gets the website's messages: with the cluster on (docs/scaling.md), a command is answered by the node
    // the caller's game session is on, or by the leader when they aren't in-game.
    private async Task AnswerHereAsync(WebChatMessage message)
    {
        if (_leadership is { Clustered: true } leadership && _players.GetByUserId(message.SenderId) is null)
        {
            if (!leadership.IsLeader)
                return;
            if (_players.Directory is { } directory
                && await directory.WhereAsync(message.SenderId, CancellationToken.None).ConfigureAwait(false) is not null)
                return;
        }
        await AnswerWebsiteCommandAsync(message, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Whether BanchoBot answers a website message: any PM to it, or a <c>!</c>command in a game channel.</summary>
    internal bool IsForBanchoBot(WebChatMessage message) =>
        message.SenderId != BanchoBot.UserId
        && (message.TargetId == BanchoBot.UserId
            || (message.Channel is { } channel && _channels.Get(channel) is not null && message.Content.StartsWith('!')));

    /// <summary>
    /// Runs a website user's command as them (with their in-game privileges; as their game session
    /// when they're online, so e.g. <c>!mp</c> works) and posts BanchoBot's reply where they asked:
    /// in the channel, in-game and on the website, or as a website PM. Returns the reply (for tests).
    /// </summary>
    public async Task<string?> AnswerWebsiteCommandAsync(WebChatMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        try
        {
            using var scope = _scopes.CreateScope();
            var user = await scope.ServiceProvider.GetRequiredService<IUserRepository>()
                .GetByIdAsync(message.SenderId, cancellationToken).ConfigureAwait(false);
            if (user is null)
                return null;

            var privileges = PrivilegeMapper.ToBancho(user.Privileges);
            if (message.Channel is { } lockName && _channels.Get(lockName) is { } lockChannel
                && ChannelLocks.IsStaff(privileges) && ChannelLocks.Parse(message.Content) is bool lockIt)
            {
                ChannelLocks.SetServerChannel(_channels, lockChannel, lockIt);
                SetWebsiteModerated(lockChannel);
                var lockReply = ChannelLocks.Reply(lockChannel.Name, lockIt, message.Content);
                _channels.Broadcast(lockChannel, Frame(new BanchoMessage(BanchoBot.Name, lockReply, lockChannel.Name, BanchoBot.UserId)));
                _chatLog.Record(BanchoBot.UserId, BanchoBot.Name, lockChannel.Name, lockReply);
                ForwardChannelMessage(BanchoBot.UserId, lockChannel.Name, lockReply);
                return lockReply;
            }
            var caller = _players.GetByUserId(user.Id)
                ?? new OnlinePlayer("website", new BanchoPresence { UserId = user.Id, Username = user.Username, Privileges = privileges });
            // A /np sent to BanchoBot gets the map's details; anything else is a command.
            var nowPlaying = message.IsAction ? NowPlaying.TryParseAction(message.Content) : null;
            var reply = nowPlaying is not null && scope.ServiceProvider.GetService<MapCommands>() is { } maps
                ? await maps.DescribeAsync(nowPlaying, cancellationToken).ConfigureAwait(false)
                : await scope.ServiceProvider.GetRequiredService<BanchoBot>()
                    .TryHandleCommandAsync(caller, message.Content, privileges, cancellationToken).ConfigureAwait(false);
            if (message.TargetId == BanchoBot.UserId)
                reply ??= "Hi! I only respond to commands — try !help.";
            if (reply is null)
                return null;

            if (message.Channel is { } channelName && _channels.Get(channelName) is { } channel)
            {
                // Answered on one node only (OnWebsiteMessage): every node's members get it.
                _channels.Broadcast(channel, Frame(new BanchoMessage(BanchoBot.Name, reply, channel.Name, BanchoBot.UserId)));
                _chatLog.Record(BanchoBot.UserId, BanchoBot.Name, channel.Name, reply);
                ForwardChannelMessage(BanchoBot.UserId, channel.Name, reply);
            }
            else
            {
                _chatLog.Record(BanchoBot.UserId, BanchoBot.Name, user.Username, reply, user.Id);
                ForwardPrivateMessage(BanchoBot.UserId, user.Username, reply);
            }
            return reply;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "BanchoBot couldn't answer website user {UserId}.", message.SenderId);
            return null;
        }
    }

    /// <summary>Messages the queue dropped because the website fell behind (since startup).</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    private void ReportDrops()
    {
        var dropped = Interlocked.Read(ref _dropped);
        var since = dropped - Interlocked.Exchange(ref _droppedReported, dropped);
        if (since > 0)
            _logger.LogWarning("Website chat fell behind: {Count} message(s) from the game weren't copied to the website in the last minute.", since);
    }

    // One request for the whole batch. A website without the batch endpoint gets them one by one, asked again every
    // 10 minutes (it may have been mid-deploy).
    private DateTimeOffset _noBatchEndpointUntil = DateTimeOffset.MinValue;

    internal async Task SendBatchToWebsiteAsync(IReadOnlyList<Outbound> batch, CancellationToken cancellationToken)
    {
        if (batch.Count == 0)
            return;
        if (DateTimeOffset.UtcNow < _noBatchEndpointUntil || batch.Count == 1)
        {
            foreach (var message in batch)
                await SendToWebsiteAsync(message, cancellationToken).ConfigureAwait(false);
            return;
        }
        try
        {
            using var scope = _scopes.CreateScope();
            var interop = scope.ServiceProvider.GetRequiredService<OsuWebInterop>();
            if (!interop.IsConfigured)
                return;
            var users = scope.ServiceProvider.GetRequiredService<IUserRepository>();
            var lines = new List<OsuWebInterop.ChatLine>(batch.Count);
            var targets = new Dictionary<string, int?>(StringComparer.Ordinal);
            foreach (var message in batch)
            {
                int? targetId = null;
                if (message.TargetName is { } targetName)
                {
                    var safe = User.MakeSafeName(targetName);
                    if (!targets.TryGetValue(safe, out targetId))
                        targets[safe] = targetId = (await users.GetBySafeNameAsync(safe, cancellationToken).ConfigureAwait(false))?.Id;
                    if (targetId is null || targetId == message.SenderId)
                        continue;
                }
                var (text, isAction) = SplitAction(message.Text);
                lines.Add(new OsuWebInterop.ChatLine(message.SenderId, message.Channel, targetId, text, isAction));
            }
            if (lines.Count > 0 && !await interop.SendChatMessagesAsync(lines, cancellationToken).ConfigureAwait(false))
            {
                _noBatchEndpointUntil = DateTimeOffset.UtcNow.AddMinutes(10);
                _logger.LogInformation("The website has no batch chat endpoint: sending game chat one message at a time.");
                foreach (var message in batch)
                    await SendToWebsiteAsync(message, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode is { } status && (int)status >= 500)
        {
            // The website answered but failed the batch: one at a time, so one bad line only loses itself.
            _logger.LogWarning("The website failed a chat batch ({Status}); sending its {Count} message(s) one at a time.", (int)status, batch.Count);
            foreach (var message in batch)
                await SendToWebsiteAsync(message, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Unreachable or timed out: sending each again would only wait 100 times. Website chat missing some lines
            // beats failing in-game chat.
            _logger.LogWarning(ex, "Couldn't copy {Count} chat message(s) to the website.", batch.Count);
        }
    }

    private async Task SendToWebsiteAsync(Outbound message, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var interop = scope.ServiceProvider.GetRequiredService<OsuWebInterop>();
            if (!interop.IsConfigured)
                return;

            int? targetId = null;
            if (message.TargetName is { } targetName)
            {
                var target = await scope.ServiceProvider.GetRequiredService<IUserRepository>()
                    .GetBySafeNameAsync(User.MakeSafeName(targetName), cancellationToken).ConfigureAwait(false);
                if (target is null || target.Id == message.SenderId)
                    return;
                targetId = target.Id;
            }

            var (text, isAction) = SplitAction(message.Text);
            await interop.SendChatMessageAsync(message.SenderId, message.Channel, targetId, text, isAction, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Website chat missing a line beats failing in-game chat.
            _logger.LogWarning(ex, "Couldn't copy a chat message from user {UserId} to the website.", message.SenderId);
        }
    }

    /// <summary>Creates the game's channels on the website; false when it should be tried again.</summary>
    private async Task<bool> EnsureWebsiteChannelsAsync(bool lastAttempt, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var interop = scope.ServiceProvider.GetRequiredService<OsuWebInterop>();
            if (!interop.IsConfigured)
            {
                _logger.LogInformation("osu-web InterOp not configured: website chat isn't linked with the game.");
                return true;
            }

            // Staff-only and locked channels (#announce, !lock) are moderated on the website too: only privileged users can post.
            await interop.EnsureChatChannelsAsync(
                _channels.All.Select(c => (c.Name, c.Topic, c.StaffOnly || c.Locked)), cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Website chat linked: {Count} channel(s) available on the site.", _channels.All.Count);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (lastAttempt)
                _logger.LogWarning(ex, "Couldn't create the game's chat channels on the website.");
            else
                _logger.LogInformation("Website not reachable yet for chat channels ({Message}); retrying.", ex.Message);
            return false;
        }
    }

    /// <summary>Stable sends /me as "\x01ACTION text\x01"; the website stores the text with an action flag.</summary>
    internal static (string Text, bool IsAction) SplitAction(string text) =>
        text.StartsWith(ActionPrefix, StringComparison.Ordinal)
            ? (text[ActionPrefix.Length..].TrimEnd('\u0001'), true)
            : (text, false);

    private static byte[] Frame(BanchoMessage message)
    {
        var writer = new BanchoPacketWriter(128);
        ChatEncoder.WriteMessage(writer, message);
        return writer.ToArray();
    }

    internal sealed record Outbound(int SenderId, string? Channel, string? TargetName, string Text);
}

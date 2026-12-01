using System.Collections.Concurrent;
using System.Text.Json;
using StackExchange.Redis;

namespace TomYum.Server.Cluster;

/// <summary>
/// A message between nodes (<see cref="ClusterBus"/>). What it means is up to its <see cref="Kind"/>'s handler;
/// the fields are the few things they need: packets to queue, who they're for, a line of text.
/// </summary>
/// <param name="Kind">What it is (e.g. <c>bancho.to-user</c>); handlers register by kind.</param>
/// <param name="FromNode">The node that sent it (set by the bus).</param>
/// <param name="UserId">The player it's for or about, if any.</param>
/// <param name="ExceptUserId">A player to leave out, if any.</param>
/// <param name="Packets">Already-framed bancho packets, if any.</param>
/// <param name="Text">A line of text (a channel name, a reason), if any.</param>
/// <param name="Flag">A yes/no, meaning depends on the kind.</param>
/// <param name="AskId">Set on a question (<see cref="ClusterBus.AskAsync"/>) and on its answer.</param>
/// <param name="IsAnswer">This is the answer to <see cref="AskId"/>.</param>
public sealed record ClusterMessage(
    string Kind, string FromNode = "", int UserId = 0, int ExceptUserId = 0, byte[]? Packets = null, string? Text = null,
    bool Flag = false, string? AskId = null, bool IsAnswer = false);

/// <summary>
/// Messages between the cluster's nodes, over Redis pub/sub: one channel for every node (<see cref="AllChannel"/>)
/// and one per node (<see cref="NodeChannel"/>). Each node handles its messages one at a time, in the order they
/// were sent, and never gets its own. With the cluster off, nothing is sent: everything is on this node.
/// </summary>
public sealed class ClusterBus : IHostedService
{
    /// <summary>Messages for every node.</summary>
    public const string AllChannel = "tomyum:bus:all";

    /// <summary>Messages for one node.</summary>
    public static string NodeChannel(string node) => "tomyum:bus:" + node;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ClusterLeadership _leadership;
    private readonly ILogger<ClusterBus> _logger;
    private readonly IConnectionMultiplexer? _redis;
    private readonly ConcurrentDictionary<string, Action<ClusterMessage>> _handlers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Func<ClusterMessage, Task<ClusterMessage>>> _answerers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ClusterMessage>> _asked = new(StringComparer.Ordinal);
    private ChannelMessageQueue? _all;
    private ChannelMessageQueue? _mine;

    /// <summary>The bus for this node.</summary>
    public ClusterBus(ClusterLeadership leadership, ILogger<ClusterBus> logger, IConnectionMultiplexer? redis = null)
    {
        _leadership = leadership;
        _logger = logger;
        _redis = redis;
    }

    /// <summary>Whether messages go anywhere (the cluster is on).</summary>
    public bool Enabled => _leadership.Clustered;

    /// <summary>The cluster's Redis, for state the nodes share beyond messages; null when this node is alone.</summary>
    public IConnectionMultiplexer? Redis => Enabled ? _redis : null;

    /// <summary>This node's id.</summary>
    public string NodeId => _leadership.NodeId;

    /// <summary>Handles messages of <paramref name="kind"/> (one handler per kind; a later one replaces it).</summary>
    public void Handle(string kind, Action<ClusterMessage> handler) => _handlers[kind] = handler;

    /// <summary>Answers questions of <paramref name="kind"/> (<see cref="AskAsync"/>); the answer's kind is the question's.</summary>
    public void Answer(string kind, Func<ClusterMessage, Task<ClusterMessage>> answerer) => _answerers[kind] = answerer;

    /// <summary>
    /// Asks <paramref name="toNode"/> and waits for its answer, or null when none comes within <paramref name="timeout"/>
    /// (the node is gone, or doesn't know the question).
    /// </summary>
    /// <param name="question">The question.</param>
    /// <param name="toNode">The node that knows.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    public async Task<ClusterMessage?> AskAsync(ClusterMessage question, string toNode, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (!Enabled)
            return null;
        var id = Guid.NewGuid().ToString("N");
        var answer = new TaskCompletionSource<ClusterMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _asked[id] = answer;
        try
        {
            Send(question with { AskId = id, IsAnswer = false }, toNode);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            try
            {
                return await answer.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }
        finally
        {
            _asked.TryRemove(id, out _);
        }
    }

    /// <summary>Sends <paramref name="message"/> to every other node, or only to <paramref name="toNode"/>. Doesn't wait.</summary>
    /// <param name="message">The message (its <see cref="ClusterMessage.FromNode"/> is filled in).</param>
    /// <param name="toNode">One node, or null for all the others.</param>
    public void Send(ClusterMessage message, string? toNode = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!Enabled || toNode == NodeId)
            return;
        var payload = JsonSerializer.Serialize(message with { FromNode = NodeId }, Json);
        try
        {
            _redis!.GetSubscriber().Publish(RedisChannel.Literal(toNode is null ? AllChannel : NodeChannel(toNode)), payload,
                CommandFlags.FireAndForget);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            _logger.LogWarning(ex, "Cluster: couldn't send a {Kind} message.", message.Kind);
        }
    }

    /// <summary>Handles one message as if it had arrived (the subscription calls it; tests too).</summary>
    /// <param name="payload">The message as sent.</param>
    public void Receive(string payload)
    {
        ClusterMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<ClusterMessage>(payload, Json);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Cluster: a message that isn't one.");
            return;
        }
        if (message is null || message.FromNode == NodeId)
            return;
        if (message.AskId is { } askId)
        {
            if (message.IsAnswer)
            {
                if (_asked.TryGetValue(askId, out var waiting))
                    waiting.TrySetResult(message);
            }
            else if (_answerers.TryGetValue(message.Kind, out var answerer))
            {
                // Answered off the bus's queue: an answer may take a while (logging a session out).
                var from = message.FromNode;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var reply = await answerer(message).ConfigureAwait(false);
                        Send(reply with { Kind = message.Kind, AskId = askId, IsAnswer = true }, from);
                    }
#pragma warning disable CA1031 // no answer: the asker times out
                    catch (Exception ex)
#pragma warning restore CA1031
                    {
                        _logger.LogWarning(ex, "Cluster: answering a {Kind} question from {Node} failed.", message.Kind, from);
                    }
                });
            }
            return;
        }
        if (!_handlers.TryGetValue(message.Kind, out var handler))
            return; // a newer node's kind this one doesn't know: ignored
        try
        {
            handler(message);
        }
#pragma warning disable CA1031 // one bad message mustn't stop the bus
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _logger.LogWarning(ex, "Cluster: handling a {Kind} message from {Node} failed.", message.Kind, message.FromNode);
        }
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!Enabled)
            return;
        var subscriber = _redis!.GetSubscriber();
        // A queue per channel: its messages are handled one at a time, in order.
        _all = await subscriber.SubscribeAsync(RedisChannel.Literal(AllChannel)).ConfigureAwait(false);
        _all.OnMessage(m => Receive(m.Message.ToString()));
        _mine = await subscriber.SubscribeAsync(RedisChannel.Literal(NodeChannel(NodeId))).ConfigureAwait(false);
        _mine.OnMessage(m => Receive(m.Message.ToString()));
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_all is not null)
            await _all.UnsubscribeAsync().ConfigureAwait(false);
        if (_mine is not null)
            await _mine.UnsubscribeAsync().ConfigureAwait(false);
    }
}

using System.Net.Http.Headers;
using TomYum.Server.Bancho;

namespace TomYum.Server.Cluster;

/// <summary>
/// Requests that need a player's session, passed on to the node it's on (docs/scaling.md) over the cluster's own
/// network (<see cref="ClusterOptions.InternalUrl"/>), their answers coming back unchanged: stable's polls (the token
/// says the node, <see cref="ForwardAsync"/>), and web requests such as score submission once they know whose they
/// are (<see cref="ForwardToUserAsync"/>). The headers go along as they came, so the session's node sees the client's
/// address and country from our own proxy as the first node did. Forwarded once at most.
/// </summary>
public sealed class ClusterForwarder
{
    // Not passed on: the connection's own, and what the new request sets itself.
    private static readonly HashSet<string> SkippedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Keep-Alive", "Transfer-Encoding", "Upgrade", "Proxy-Connection", "TE", "Trailer",
        "Content-Length", "Expect", ForwardedHeader,
    };

    /// <summary>Set on a forwarded poll, so it's never passed on again.</summary>
    public const string ForwardedHeader = "X-TomYum-Forwarded";

    /// <summary>How long a node that couldn't be reached is passed over (its players are answered here meanwhile).</summary>
    public static readonly TimeSpan UnreachableFor = TimeSpan.FromSeconds(30);

    // Shared by every forwarder (a typed HttpClient's owner is made per use): node → when to try it again.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> s_unreachable = new(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="node"/> failed to answer in the last <see cref="UnreachableFor"/>.</summary>
    public static bool IsUnreachable(string node) =>
        s_unreachable.TryGetValue(node, out var until) && (until > DateTimeOffset.UtcNow || !s_unreachable.TryRemove(new(node, until)));

    private void MarkUnreachable(string node, Exception ex, string what)
    {
        s_unreachable[node] = DateTimeOffset.UtcNow + UnreachableFor;
        _logger.LogWarning(ex, "Cluster: couldn't reach {Node} for {What}; answering here, and passing it over for {Seconds} s.", node, what, UnreachableFor.TotalSeconds);
    }

    private readonly HttpClient _http;
    private readonly ClusterNodes _nodes;
    private readonly ClusterLeadership _leadership;
    private readonly ILogger<ClusterForwarder> _logger;
    private readonly OnlineDirectory? _directory;

    /// <summary>The forwarder for this node.</summary>
    public ClusterForwarder(HttpClient http, ClusterNodes nodes, ClusterLeadership leadership, ILogger<ClusterForwarder> logger,
        OnlineDirectory? directory = null)
    {
        _directory = directory;
        _http = http;
        _nodes = nodes;
        _leadership = leadership;
        _logger = logger;
    }

    /// <summary>
    /// The owning node's answer to this poll, or null when it isn't another node's (or that node is gone: the
    /// client is then told to reconnect, as after a restart).
    /// </summary>
    /// <param name="context">The poll.</param>
    /// <param name="token">Its session token.</param>
    /// <param name="body">Its body, already read.</param>
    /// <param name="cancellationToken">The request's.</param>
    public async Task<byte[]?> ForwardAsync(HttpContext context, string token, byte[] body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!_leadership.Clustered || context.Request.Headers.ContainsKey(ForwardedHeader))
            return null;
        if (PlayerRegistry.NodeOfToken(token) is not { } node || node == _leadership.NodeId || IsUnreachable(node))
            return null;
        var owner = (await _nodes.AllAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(n => n.Id == node);
        if (owner is null || string.IsNullOrEmpty(owner.InternalUrl))
            return null;

        using var request = new HttpRequestMessage(HttpMethod.Post, owner.InternalUrl.TrimEnd('/') + "/");
        request.Headers.Host = context.Request.Host.Value; // the bancho route matches on the host
        request.Headers.TryAddWithoutValidation("osu-token", token);
        request.Headers.TryAddWithoutValidation(ForwardedHeader, _leadership.NodeId);
        if (context.Request.Headers.UserAgent.ToString() is { Length: > 0 } agent)
            request.Headers.TryAddWithoutValidation("User-Agent", agent);
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Cluster: forwarding a poll to {Node} got HTTP {Status}.", node, (int)response.StatusCode);
                return null;
            }
            return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            MarkUnreachable(node, ex, "a poll");
            return null;
        }
    }

    /// <summary>
    /// When <paramref name="userId"/>'s session is on another live node, this request as that node answers it;
    /// null when it's on this node, nowhere, or the request was already forwarded once. The request's body must
    /// have been buffered (<c>EnableBuffering</c>) before it was read.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="userId">Whose session it needs.</param>
    /// <param name="cancellationToken">The request's.</param>
    public async Task<IResult?> ForwardToUserAsync(HttpContext context, int userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!_leadership.Clustered || context.Request.Headers.ContainsKey(ForwardedHeader) || _directory is null)
            return null;
        if (await _directory.WhereAsync(userId, cancellationToken).ConfigureAwait(false) is not { } node || node == _leadership.NodeId)
            return null;
        return await ForwardToNodeAsync(context, node, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// This request as node <paramref name="node"/> answers it; null when that's this node, the node is gone, or the
    /// request was already forwarded once. The body must have been buffered (<c>EnableBuffering</c>) if it was read.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="node">The node to ask.</param>
    /// <param name="cancellationToken">The request's.</param>
    public async Task<IResult?> ForwardToNodeAsync(HttpContext context, string node, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(node);
        if (!_leadership.Clustered || context.Request.Headers.ContainsKey(ForwardedHeader) || node == _leadership.NodeId || IsUnreachable(node))
            return null;
        var owner = (await _nodes.AllAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(n => n.Id == node);
        if (owner is null || string.IsNullOrEmpty(owner.InternalUrl))
            return null;

        var incoming = context.Request;
        using var request = new HttpRequestMessage(new HttpMethod(incoming.Method),
            owner.InternalUrl.TrimEnd('/') + incoming.Path + incoming.QueryString);
        if (incoming.Body.CanSeek)
        {
            incoming.Body.Position = 0;
            var body = new MemoryStream();
            await incoming.Body.CopyToAsync(body, cancellationToken).ConfigureAwait(false);
            body.Position = 0;
            request.Content = new StreamContent(body);
        }
        foreach (var (name, values) in incoming.Headers)
        {
            if (SkippedHeaders.Contains(name))
                continue;
            if (!request.Headers.TryAddWithoutValidation(name, values.ToArray()))
                request.Content?.Headers.TryAddWithoutValidation(name, values.ToArray());
        }
        request.Headers.Host = incoming.Host.Value;
        request.Headers.TryAddWithoutValidation(ForwardedHeader, _leadership.NodeId);
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var content = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var contentType = response.Content.Headers.ContentType?.ToString();
            var headers = response.Headers
                .Where(h => !SkippedHeaders.Contains(h.Key) && !h.Key.Equals("Server", StringComparison.OrdinalIgnoreCase)
                            && !h.Key.Equals("Date", StringComparison.OrdinalIgnoreCase))
                .Select(h => new KeyValuePair<string, string>(h.Key, string.Join(", ", h.Value)))
                .ToArray();
            _logger.LogDebug("Cluster: {Path} answered by {Node}.", incoming.Path, node);
            return new ForwardedAnswer((int)response.StatusCode, contentType, content, headers);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            MarkUnreachable(node, ex, incoming.Path);
            return null;
        }
    }
}

/// <summary>The session node's answer, as it gave it: status, content type and body.</summary>
/// <param name="StatusCode">Its status.</param>
/// <param name="ContentType">Its content type, if any.</param>
/// <param name="Body">Its body.</param>
/// <param name="Headers">Its own headers (a login's <c>cho-token</c>, say).</param>
public sealed record ForwardedAnswer(int StatusCode, string? ContentType, byte[] Body, IReadOnlyList<KeyValuePair<string, string>>? Headers = null) : IResult
{
    /// <inheritdoc />
    public async Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        httpContext.Response.StatusCode = StatusCode;
        foreach (var (name, value) in Headers ?? [])
            httpContext.Response.Headers[name] = value;
        if (ContentType is not null)
            httpContext.Response.ContentType = ContentType;
        await httpContext.Response.Body.WriteAsync(Body, httpContext.RequestAborted).ConfigureAwait(false);
    }
}

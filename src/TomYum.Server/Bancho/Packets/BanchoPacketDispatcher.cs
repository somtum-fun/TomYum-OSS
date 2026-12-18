using System.Collections.Frozen;
using TomYum.Bancho;

namespace TomYum.Server.Bancho.Packets;

/// <summary>
/// Decodes the inbound osu!stable packet stream on an authenticated <c>POST /</c> poll and
/// routes each packet to its <see cref="IClientPacketHandler"/>. One request body may carry
/// many packets back-to-back; the dispatcher loops until the stream is exhausted, skipping
/// any packet whose id has no registered handler (forward-compatible with packets we do not
/// implement yet).
/// </summary>
/// <remarks>
/// Handlers are resolved once into a <see cref="FrozenDictionary{TKey,TValue}"/> keyed by
/// <see cref="ClientPacketId"/> for allocation-free lookup on the hot path. The dispatcher is
/// a singleton; per-poll state lives in the <see cref="ClientPacketContext"/> it builds.
/// </remarks>
public sealed class BanchoPacketDispatcher
{
    /// <summary>
    /// The most packets one request is read for: a client sends a handful a poll. The rest of a
    /// request with more is dropped.
    /// </summary>
    internal const int MaxPacketsPerRequest = 512;

    /// <summary>
    /// The most one packet's payload may be. The largest a client sends is an old build's beatmap info
    /// request, about a megabyte at its 4,500 maps; a packet that says it's longer ends the request.
    /// </summary>
    internal const int MaxPayloadBytes = 2 * 1024 * 1024;

    /// <summary>Maximum malformed packet errors tolerated in a single poll before dropping the remainder.</summary>
    internal const int MaxInvalidPacketsPerRequest = 5;

    private readonly FrozenDictionary<ClientPacketId, IClientPacketHandler> _handlers;
    private readonly ILogger<BanchoPacketDispatcher> _logger;
    private readonly bool _enforceBudgets;
    private readonly TimeProvider _time;

    /// <summary>Builds the dispatcher from every registered <see cref="IClientPacketHandler"/>.</summary>
    /// <param name="handlers">The packet handlers.</param>
    /// <param name="logger">The log.</param>
    /// <param name="configuration">
    /// <c>Bancho:PacketBudget:Enforce</c> (default true): false only logs packets over their
    /// <see cref="PacketBudget"/> instead of dropping them.
    /// </param>
    /// <param name="time">The clock (tests give their own).</param>
    public BanchoPacketDispatcher(
        IEnumerable<IClientPacketHandler> handlers,
        ILogger<BanchoPacketDispatcher> logger,
        IConfiguration? configuration = null,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(handlers);
        _handlers = handlers.ToFrozenDictionary(h => h.PacketId);
        _logger = logger;
        _enforceBudgets = configuration?.GetValue("Bancho:PacketBudget:Enforce", true) ?? true;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Decodes and dispatches every packet in <paramref name="body"/> on behalf of
    /// <paramref name="player"/>, returning the framed bytes any handler queued for the
    /// originator. Packets for other players are queued on them via the registry.
    /// </summary>
    public async Task<byte[]> DispatchAsync(OnlinePlayer player, PlayerRegistry registry, ChannelRegistry channels, MatchRegistry matches, IServiceProvider services, ReadOnlyMemory<byte> body)
    {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(matches);

        var response = new BanchoPacketWriter(256);

        // Decode one packet's header + payload, then dispatch. The ref struct reader is fully
        // consumed before any await (it never crosses the handler call), so async handlers are safe.
        // Presence changes are only worth their latest: of several in one request, just the last is run.
        var lastAction = LastChangeActionOffset(body.Span);
        var now = _time.GetUtcNow();

        var offset = 0;
        var count = 0;
        var invalidCount = 0;
        while (body.Length - offset >= PacketHeader.Size)
        {
            if (++count > MaxPacketsPerRequest)
            {
                _logger.LogWarning("User {UserId} sent more than {Max} packets at once; the rest are dropped.", player.UserId, MaxPacketsPerRequest);
                break;
            }

            // The ref struct reader cannot live in an async method, so parse the header in a
            // synchronous helper that returns plain values before any await.
            var header = ReadHeader(body.Span.Slice(offset, PacketHeader.Size));
            var id = header.Id;
            long payloadLength = header.Length;

            // As longs: a length near 4 GB must not wrap around past the bounds check.
            var payloadStart = offset + PacketHeader.Size;
            if (payloadLength > MaxPayloadBytes || payloadStart + payloadLength > body.Length)
            {
                _logger.LogWarning(
                    "Truncated or oversized packet {PacketId} from user {UserId}: declared {Length} bytes, {Remaining} remaining.",
                    id, player.UserId, payloadLength, body.Length - payloadStart);
                break;
            }

            var payload = body.Slice(payloadStart, (int)payloadLength);
            var packet = body.Slice(offset, PacketHeader.Size + (int)payloadLength);
            var packetOffset = offset;
            offset = payloadStart + (int)payloadLength;

            if (id == ClientPacketId.ChangeAction && packetOffset != lastAction)
                continue;
            if (!player.PacketBudget.TryTake(id, now, out var firstRefusal))
            {
                if (firstRefusal)
                    _logger.LogWarning("User {UserId} sent more {PacketId} packets than its budget ({Window} s){Action}.",
                        player.UserId, id, PacketBudget.Window.TotalSeconds, _enforceBudgets ? "; dropped until the window passes" : " (log only)");
                if (_enforceBudgets)
                    continue;
            }

            // A room on another of the cluster's nodes (docs/scaling.md): its packets are handled there.
            if (services.GetService<MatchCluster>() is { Enabled: true } rooms && rooms.TryForward(player, id, payload, packet, registry, matches))
                continue;

            if (_handlers.TryGetValue(id, out var handler))
            {
                var context = new ClientPacketContext(player, registry, channels, matches, services, payload, response);
                try
                {
                    await handler.HandleAsync(context).ConfigureAwait(false);
                }
                catch (InvalidDataException ex)
                {
                    _logger.LogWarning(ex, "Malformed payload for {PacketId} (user {UserId}).", id, player.UserId);
                    if (++invalidCount >= MaxInvalidPacketsPerRequest)
                    {
                        _logger.LogWarning("User {UserId} sent {Count} malformed packets in one request; dropping remainder.", player.UserId, invalidCount);
                        break;
                    }
                }
#pragma warning disable CA1031 // one bad packet (or a handler's bug) must not end the rest of the request
                catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
#pragma warning restore CA1031
                {
                    _logger.LogWarning(ex, "Handler for {PacketId} (user {UserId}) failed.", id, player.UserId);
                }
            }
            else
            {
                _logger.LogDebug("No handler for client packet {PacketId} (user {UserId}); skipping.", id, player.UserId);
            }
        }

        player.LastActivityUtc = DateTimeOffset.UtcNow;
        return response.Length == 0 ? [] : response.ToArray();
    }

    /// <summary>Where the request's last whole ChangeAction packet starts, or -1 when it has none.</summary>
    internal static int LastChangeActionOffset(ReadOnlySpan<byte> body)
    {
        var last = -1;
        var offset = 0;
        var count = 0;
        while (body.Length - offset >= PacketHeader.Size && ++count <= MaxPacketsPerRequest)
        {
            var header = ReadHeader(body.Slice(offset, PacketHeader.Size));
            long end = offset + PacketHeader.Size + (long)header.Length;
            if (header.Length > MaxPayloadBytes || end > body.Length)
                break;
            if (header.Id == ClientPacketId.ChangeAction)
                last = offset;
            offset = (int)end;
        }
        return last;
    }

    /// <summary>
    /// Reads a packet header from a 7-byte span. Kept synchronous and separate from
    /// <see cref="DispatchAsync"/> because the <see cref="BanchoPacketReader"/> ref struct cannot
    /// appear in an async method.
    /// </summary>
    private static PacketHeader ReadHeader(ReadOnlySpan<byte> headerBytes)
    {
        var reader = new BanchoPacketReader(headerBytes);
        return reader.ReadHeader();
    }
}

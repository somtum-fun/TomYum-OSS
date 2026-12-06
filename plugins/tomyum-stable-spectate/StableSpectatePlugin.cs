// Stable spectate plugin (experimental): TumThai (osu!lazer) players see and watch osu!(stable) players.
//
// TumThai's setting "Show osu!(stable) players" (off by default) asks the spectator server for them; as on stable,
// anyone online can be seen and spectated. This plugin and tomyum-spectator (TomYumStableSpectate.cs) share
// Redis keys safe for multi-node load-balanced clusters:
//   tomyum:stable-spectate:nodes    (hash: node id → { atUnixMs, players }) each TomYum node's online stable players,
//                                   merged into tomyum:stable-spectate:players so nodes never overwrite each other.
//   tomyum:stable-spectate:players  (merged JSON object: user id → player) all stable players online across live nodes.
//   tomyum:stable-spectate:watched  (spectator server) the stable players someone on lazer is watching: the
//                                   server's bot spectates them on whichever node they're connected to.
//   tomyum:stable-spectate:frames   (this plugin, pub/sub) their frame bundles, read into frames and scores,
//                                   which the spectator server passes to lazer as lazer frames.
//   tomyum:stable-spectate:watchers (spectator server) who on lazer watches each of them: the player sees those
//                                   accounts as spectators, and the bot watches quietly (it shows only when
//                                   nobody can be shown, so the client still streams).
// The bot is detached only from players this plugin attached it to, and never during a play (osu!dan also
// spectates with it: dan detaches when an attempt ends). Human docs: README.md next to this file.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using StackExchange.Redis;

using TomYum.Plugins.Abstractions;

namespace TomYum.Plugins.StableSpectate;

/// <summary>osu!lazer viewers for osu!(stable) players (experimental, multi-node cluster safe).</summary>
#pragma warning disable CA1001 // _cts is disposed in ShutdownAsync, the end of a plugin's life
public sealed class StableSpectatePlugin : IPlugin
#pragma warning restore CA1001
{
    /// <summary>Per-node online snapshots (Redis hash: nodeId → <see cref="NodeSnapshot"/> JSON) for multi-node clusters.</summary>
    public const string NodesKey = "tomyum:stable-spectate:nodes";

    /// <summary>Merged stable players online across all live nodes (JSON object: user id → player).</summary>
    public const string PlayersKey = "tomyum:stable-spectate:players";

    /// <summary>The stable players lazer is watching (JSON array of user ids), written by the spectator server.</summary>
    public const string WatchedKey = "tomyum:stable-spectate:watched";

    /// <summary>Who on lazer watches each stable player (JSON object: user id → watcher ids), written by the spectator server.</summary>
    public const string WatchersKey = "tomyum:stable-spectate:watchers";

    /// <summary>The pub/sub channel frame bundles go out on.</summary>
    public const string FramesChannel = "tomyum:stable-spectate:frames";

    /// <summary>Pub/sub channel pulsed by the spectator server when watchers change so the bot attaches immediately.</summary>
    public const string WakeChannel = "tomyum:stable-spectate:wake";

    private const byte Playing = 2;
    private const byte Paused = 10;
    private const byte Multiplaying = 12;
    private const byte PassedSubmittedAction = 9;
    private const long NodeStaleMs = 12_000;

    private readonly string _nodeId;
    private readonly List<IDisposable> _registrations = new();
    private readonly ConcurrentDictionary<long, byte> _attachedByUs = new();
    private readonly ConcurrentDictionary<long, (long BeatmapId, int Mode, uint Mods)> _lastPlay = new();
    private readonly SemaphoreSlim _tickLock = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private volatile HashSet<long> _watched = new();
    private IPluginLogger? _logger;
    private IHostPlayerView? _players;
    private IHostSpectating? _spectating;
    private IConnectionMultiplexer? _redis;
    private TimeSpan _interval = TimeSpan.FromSeconds(2);
    private bool _failing;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    /// <summary>Creates a plugin instance with a unique cluster node key.</summary>
    public StableSpectatePlugin()
        : this(null)
    {
    }

    internal StableSpectatePlugin(string? nodeId)
    {
        var configured = nodeId ?? Environment.GetEnvironmentVariable("TOMYUM_CLUSTER__NODEID");
        var prefix = string.IsNullOrWhiteSpace(configured) ? Environment.MachineName : configured.Trim();
        _nodeId = $"{prefix}:{Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..8]}";
    }

    /// <inheritdoc/>
    public PluginManifest Manifest { get; } = new(
        Id: "tomyum.stable-spectate",
        Name: "Stable spectate (experimental)",
        Version: "0.2.1",
        Authors: "Phapoom Saksri",
        Description: "TumThai (osu!lazer) players see and watch osu!(stable) players (TumThai's \"Show osu!(stable) players\"), through tomyum-spectator across one or multiple game/spectator nodes.");

    /// <inheritdoc/>
    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        _logger = context.Logger;
        _players = context.GetHostService<IHostPlayerView>();
        _spectating = context.GetHostService<IHostSpectating>();
        _redis = context.GetHostService<IServiceProvider>()?.GetService(typeof(IConnectionMultiplexer)) as IConnectionMultiplexer;
        _interval = TimeSpan.FromSeconds(Math.Clamp(context.Config.Get("intervalSeconds", 2), 1, 60));

        var missing = new List<string>();
        if (_players is null)
            missing.Add("the online players (IHostPlayerView)");
        if (_spectating is null)
            missing.Add("spectating (IHostSpectating)");
        if (_redis is null)
            missing.Add("Redis");
        if (missing.Count > 0)
        {
            _logger.Warn($"{Manifest.Id}: off, no {string.Join(", ", missing)}.");
            return Task.CompletedTask;
        }

        _registrations.Add(context.Events.Subscribe<SpectateFrameEvent>(OnFrameAsync));
        _registrations.Add(context.Events.Subscribe<ScoreSubmittedEvent>(OnScoreSubmittedAsync));
        try
        {
            _redis.GetSubscriber().Subscribe(RedisChannel.Literal(WakeChannel), (_, _) => SignalWake());
        }
        catch (Exception ex) when (ex is RedisException or NotSupportedException)
        {
        }

        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_cts.Token), CancellationToken.None);
        _logger.Info($"{Manifest.Id}: on (experimental, node={_nodeId}).");
        return Task.CompletedTask;
    }

    private void SignalWake()
    {
        try
        {
            if (_wake.CurrentCount == 0)
                _wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <inheritdoc/>
    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        foreach (var r in _registrations)
            r.Dispose();
        _registrations.Clear();

        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            if (_loop is not null)
            {
                try
                {
                    await _loop.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
            _cts.Dispose();
            _cts = null;
        }

        foreach (var userId in _attachedByUs.Keys)
            _spectating?.DetachBot(userId);
        _attachedByUs.Clear();
        _lastPlay.Clear();

        if (_redis is not null)
        {
            try
            {
                await _redis.GetSubscriber().UnsubscribeAsync(RedisChannel.Literal(WakeChannel)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is RedisException or NotSupportedException)
            {
            }

            try
            {
                var db = _redis.GetDatabase();
                await db.HashDeleteAsync(NodesKey, _nodeId).ConfigureAwait(false);
                await PublishMergedPlayersAsync(db, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).ConfigureAwait(false);
            }
            catch (RedisException)
            {
            }
        }
    }

    /// <summary>A frame bundle from a spectated player: passed on when lazer watches them.</summary>
    internal Task OnFrameAsync(SpectateFrameEvent e, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (_redis is null || !_watched.Contains(e.HostUserId))
            return Task.CompletedTask;
        if (StableFrames.Read(e.RawFrame.Span) is not { } bundle)
            return Task.CompletedTask;

        var player = _players?.FindByUserId(e.HostUserId);
        long beatmapId;
        int mode;
        uint mods;

        // osu!(stable) often updates status to Idle (BeatmapId = 0) right before sending its final Passed/Failed bundle;
        // preserve the play's beatmap/mode/mods so the spectator server finishes the play cleanly instead of quitting.
        if (player is not null && player.BeatmapId > 0)
        {
            beatmapId = player.BeatmapId;
            mode = player.GameMode % 4;
            mods = player.Mods;
            _lastPlay[e.HostUserId] = (beatmapId, mode, mods);
        }
        else if (bundle.Action != 1 && _lastPlay.TryGetValue(e.HostUserId, out var prev))
        {
            beatmapId = prev.BeatmapId;
            mode = prev.Mode;
            mods = prev.Mods;
        }
        else
        {
            beatmapId = player?.BeatmapId ?? 0;
            mode = (player?.GameMode ?? 0) % 4;
            mods = player?.Mods ?? 0;
        }

        if (bundle.Action is 3 or 4 or 7 or 8)
            _lastPlay.TryRemove(e.HostUserId, out _);

        var message = JsonSerializer.Serialize(new FramesMessage(
            UserId: e.HostUserId,
            BeatmapId: beatmapId,
            Mode: mode,
            Mods: mods,
            Action: bundle.Action,
            Frames: bundle.Frames.Select(f => new float[] { f.Time, f.X, f.Y, f.Buttons }).ToArray(),
            Score: bundle.Score));
        return _redis.GetSubscriber().PublishAsync(RedisChannel.Literal(FramesChannel), message, CommandFlags.FireAndForget);
    }

    /// <summary>Fallback pass notification from osu!(stable) score submission when the final completion bundle had no score or was skipped.</summary>
    internal Task OnScoreSubmittedAsync(ScoreSubmittedEvent e, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (_redis is null || !e.Passed || !_watched.Contains(e.UserId))
            return Task.CompletedTask;

        var beatmapId = e.BeatmapId > 0
            ? e.BeatmapId
            : (_lastPlay.TryGetValue(e.UserId, out var prev) ? prev.BeatmapId : 0);
        if (beatmapId <= 0)
            return Task.CompletedTask;

        var message = JsonSerializer.Serialize(new FramesMessage(
            UserId: e.UserId,
            BeatmapId: beatmapId,
            Mode: e.GameMode % 4,
            Mods: e.Mods,
            Action: PassedSubmittedAction,
            Frames: Array.Empty<float[]>(),
            Score: new StableScore(0, 0, 0, 0, 0, e.Misses, e.TotalScore, e.MaxCombo, e.MaxCombo)));
        return _redis.GetSubscriber().PublishAsync(RedisChannel.Literal(FramesChannel), message, CommandFlags.FireAndForget);
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(cancellationToken).ConfigureAwait(false);
                if (_failing)
                    _logger?.Info($"{Manifest.Id}: working again.");
                _failing = false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (!_failing)
                    _logger?.Warn($"{Manifest.Id}: {ex.GetType().Name}: {ex.Message} (trying again)");
                _failing = true;
            }

            await _wake.WaitAsync(_interval, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task TickAsync(CancellationToken cancellationToken)
    {
        await _tickLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await TickCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _tickLock.Release();
        }
    }

    private async Task TickCoreAsync(CancellationToken cancellationToken)
    {
        var db = _redis!.GetDatabase();
        var bot = _spectating!.BotName;
        var online = _players!.OnlinePlayers
            .Where(p => p.UserId > 0
                && !string.Equals(p.Username, bot, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(p.ClientKind, "irc", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var onlineIds = new HashSet<long>(online.Count);
        var snapshot = new Dictionary<string, PlayerEntry>(online.Count, StringComparer.Ordinal);
        foreach (var p in online)
        {
            onlineIds.Add(p.UserId);
            var playing = IsPlaying(p.Action);
            if (playing && p.BeatmapId > 0)
                _lastPlay[p.UserId] = (p.BeatmapId, p.GameMode % 4, p.Mods);

            snapshot[p.UserId.ToString(CultureInfo.InvariantCulture)] = new PlayerEntry(
                p.Username, p.Action, playing, p.ActionInfo, p.BeatmapId, p.GameMode % 4, p.Mods);
        }

        foreach (var trackedId in _lastPlay.Keys)
        {
            if (!onlineIds.Contains(trackedId))
                _lastPlay.TryRemove(trackedId, out _);
        }

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var nodePayload = JsonSerializer.Serialize(new NodeSnapshot(nowMs, snapshot));
        await db.HashSetAsync(NodesKey, _nodeId, nodePayload).ConfigureAwait(false);
        await db.KeyExpireAsync(NodesKey, TimeSpan.FromSeconds(30), CommandFlags.FireAndForget).ConfigureAwait(false);
        await PublishMergedPlayersAsync(db, nowMs).ConfigureAwait(false);

        var watchedJson = await db.StringGetAsync(WatchedKey).ConfigureAwait(false);
        var watched = watchedJson.IsNullOrEmpty
            ? new HashSet<long>()
            : (JsonSerializer.Deserialize<long[]>(watchedJson.ToString()) ?? Array.Empty<long>()).ToHashSet();
        watched.IntersectWith(onlineIds);
        _watched = watched;

        var watchersJson = await db.StringGetAsync(WatchersKey).ConfigureAwait(false);
        var watchers = watchersJson.IsNullOrEmpty
            ? new Dictionary<string, long[]>()
            : JsonSerializer.Deserialize<Dictionary<string, long[]>>(watchersJson.ToString()) ?? new Dictionary<string, long[]>();

        foreach (var userId in watched)
        {
            // Show new lazer watchers before hiding stale ones so the shown set never dips to zero during a swap/reconnect.
            var want = watchers.TryGetValue(userId.ToString(CultureInfo.InvariantCulture), out var ids)
                ? ids.Where(id => id > 0 && id != userId).ToHashSet()
                : new HashSet<long>();
            var shown = false;
            foreach (var id in want)
                shown |= await _spectating!.ShowWatcherAsync(userId, id, cancellationToken).ConfigureAwait(false);
            foreach (var id in _spectating!.ShownWatchers(userId).Where(id => !want.Contains(id)).ToList())
                _spectating.HideWatcher(userId, id);

            // Watched by someone on lazer: the bot spectates them (again, if osu!dan detached it), quietly when someone
            // is shown in its place (and stepping back quietly if BanchoBot was previously loud).
            if (shown)
            {
                if (!_spectating.IsBotWatching(userId) && _spectating.AttachBotQuietly(userId))
                    _attachedByUs[userId] = 0;
                else
                    _spectating.AttachBotQuietly(userId);
            }
            else
            {
                if (!_spectating.IsBotWatching(userId) && _spectating.AttachBot(userId))
                    _attachedByUs[userId] = 0;
                else
                    _spectating.AttachBot(userId); // watching quietly with nobody shown any more: the player is told
            }
        }

        // Detach the quiet bot BEFORE hiding watchers when nobody on lazer watches them any more, so HideWatcher
        // does not promote the quiet bot into a visible BanchoBot spectator.
        foreach (var userId in _attachedByUs.Keys)
        {
            if (watched.Contains(userId))
                continue;
            var player = _players.FindByUserId(userId);
            if (player is null)
            {
                _attachedByUs.TryRemove(userId, out _);
                continue;
            }

            // Not during a play: an osu!dan attempt may be using the bot too.
            if (!IsPlaying(player.Action))
            {
                _spectating!.DetachBot(userId);
                _attachedByUs.TryRemove(userId, out _);
            }
        }

        // Nobody on lazer watches them any more: nobody shown.
        foreach (var player in online.Where(p => !watched.Contains(p.UserId)))
        {
            foreach (var id in _spectating!.ShownWatchers(player.UserId).ToList())
                _spectating.HideWatcher(player.UserId, id);
        }
    }

    internal static async Task<Dictionary<string, PlayerEntry>> PublishMergedPlayersAsync(IDatabase db, long nowMs)
    {
        var entries = await db.HashGetAllAsync(NodesKey).ConfigureAwait(false);
        var merged = new Dictionary<string, (long AtUnixMs, PlayerEntry Entry)>(StringComparer.Ordinal);
        var staleFields = new List<RedisValue>();

        foreach (var field in entries)
        {
            if (field.Value.IsNullOrEmpty)
            {
                staleFields.Add(field.Name);
                continue;
            }

            NodeSnapshot? node;
            try
            {
                node = JsonSerializer.Deserialize<NodeSnapshot>(field.Value.ToString());
            }
            catch (JsonException)
            {
                staleFields.Add(field.Name);
                continue;
            }

            if (node is null || nowMs - node.AtUnixMs > NodeStaleMs)
            {
                staleFields.Add(field.Name);
                continue;
            }

            if (node.Players is null)
                continue;

            foreach (var (uid, player) in node.Players)
            {
                if (!merged.TryGetValue(uid, out var existing) || node.AtUnixMs >= existing.AtUnixMs)
                    merged[uid] = (node.AtUnixMs, player);
            }
        }

        if (staleFields.Count > 0)
            await db.HashDeleteAsync(NodesKey, staleFields.ToArray(), CommandFlags.FireAndForget).ConfigureAwait(false);

        var result = merged.ToDictionary(kv => kv.Key, kv => kv.Value.Entry, StringComparer.Ordinal);
        if (result.Count == 0 && entries.Length <= staleFields.Count)
        {
            await db.KeyDeleteAsync(PlayersKey, CommandFlags.FireAndForget).ConfigureAwait(false);
        }
        else
        {
            await db.StringSetAsync(PlayersKey, JsonSerializer.Serialize(result), TimeSpan.FromSeconds(12)).ConfigureAwait(false);
        }

        return result;
    }

    private static bool IsPlaying(byte action) => action is Playing or Paused or Multiplaying;

    /// <summary>Per-node snapshot stored inside <see cref="NodesKey"/>.</summary>
    internal sealed record NodeSnapshot(long AtUnixMs, Dictionary<string, PlayerEntry> Players);

    /// <summary>One player in <see cref="PlayersKey"/>.</summary>
    internal sealed record PlayerEntry(
        string Username, byte Action, bool Playing, string Info, long BeatmapId, int Mode, uint Mods);

    /// <summary>One message on <see cref="FramesChannel"/>.</summary>
    internal sealed record FramesMessage(
        long UserId, long BeatmapId, int Mode, uint Mods, byte Action, float[][] Frames, StableScore? Score);
}

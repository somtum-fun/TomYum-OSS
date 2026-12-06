using System.Buffers.Binary;
using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;

using StackExchange.Redis;

using TomYum.Plugins.Abstractions;
using TomYum.Plugins.Loader;

using Xunit;

namespace TomYum.Server.Tests;

/// <summary>
/// Guards the loose-source <c>tomyum.stable-spectate</c> plugin (plugins/tomyum-stable-spectate): it must
/// compile under the loader's Roslyn, stay off (saying why) without what it needs, and read stable spectator
/// frame bundles, today's layout and old builds' alike, for osu!lazer viewers.
/// </summary>
public class StableSpectatePluginTests
{
    [Fact]
    public async Task Loose_source_compiles_and_stays_off_without_its_services()
    {
        var (root, plugin, loader) = await LoadRealPluginAsync();
        var logger = new Logger();
        var events = new Events();
        try
        {
            Assert.Equal("tomyum.stable-spectate", plugin.Manifest.Id);
            await plugin.InitializeAsync(new Context(logger, events));
            var warning = Assert.Single(logger.Warnings);
            Assert.Contains("Redis", warning, StringComparison.Ordinal);
            Assert.Contains("IHostSpectating", warning, StringComparison.Ordinal);
            Assert.Equal(0, events.Subscriptions);
            await plugin.ShutdownAsync();
        }
        finally
        {
            await loader.UnloadAsync(plugin);
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)] // today's layout: score frame with the ScoreV2 flag, then the sequence number
    [InlineData(false)] // an old build's: the 28-byte score frame and nothing after it
    public async Task Reads_frames_action_and_score(bool todaysLayout)
    {
        var (root, plugin, loader) = await LoadRealPluginAsync();
        try
        {
            var bundle = Read(plugin, Bundle(todaysLayout, action: 0, (1000, 256f, 192f, 5), (1016, 260.5f, 190f, 0)));
            Assert.NotNull(bundle);
            var frames = ((IEnumerable)Get(bundle!, "Frames")).Cast<object>().ToList();
            Assert.Equal(2, frames.Count);
            Assert.Equal(1000, Get(frames[0], "Time"));
            Assert.Equal(256f, Get(frames[0], "X"));
            Assert.Equal((byte)5, Get(frames[0], "Buttons"));
            Assert.Equal(260.5f, Get(frames[1], "X"));
            Assert.Equal((byte)0, Get(bundle!, "Action"));
            var score = Get(bundle!, "Score");
            Assert.Equal(123, Get(score, "Count300"));
            Assert.Equal(4, Get(score, "CountMiss"));
            Assert.Equal(987654L, Get(score, "TotalScore"));
            Assert.Equal(321, Get(score, "MaxCombo"));
            Assert.Equal(17, Get(score, "Combo"));
        }
        finally
        {
            await loader.UnloadAsync(plugin);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Refuses_what_isnt_a_bundle()
    {
        var (root, plugin, loader) = await LoadRealPluginAsync();
        try
        {
            Assert.Null(Read(plugin, Array.Empty<byte>()));
            // Claims 50 frames, carries one.
            var truncated = Bundle(true, 0, (1, 1f, 1f, 0));
            BinaryPrimitives.WriteUInt16LittleEndian(truncated.AsSpan(4), 50);
            Assert.Null(Read(plugin, truncated));
            // An action osu! doesn't have.
            Assert.Null(Read(plugin, Bundle(true, action: 42)));
            // A completion with no frames is a bundle.
            Assert.Equal((byte)3, Get(Read(plugin, Bundle(true, action: 3))!, "Action"));
        }
        finally
        {
            await loader.UnloadAsync(plugin);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Multi_node_ticks_merge_online_players_and_keep_surviving_node_on_shutdown()
    {
        var store = new FakeRedisStore();
        var (root1, plugin1, loader1) = await LoadRealPluginAsync();
        var (root2, plugin2, loader2) = await LoadRealPluginAsync();
        try
        {
            var view1 = new FakePlayerView([
                new PluginPlayerInfo(10, "lily", 1, 2, "Map A", "md5a", 1001, 0, 0, "b20261118.1", "stable"),
                new PluginPlayerInfo(99, "ircuser", 1, 0, "", "", 0, 0, 0, "irc", "irc"),
            ]);
            var view2 = new FakePlayerView([
                new PluginPlayerInfo(410, "Lilian", 1, 0, "", "", 0, 0, 0, "b20261118.1", "stable"),
            ]);
            var spec = new FakeSpectating();
            var events1 = new Events();
            var events2 = new Events();

            await plugin1.InitializeAsync(new Context(new Logger(), events1, view1, spec, store.Multiplexer, intervalSeconds: 60));
            await plugin2.InitializeAsync(new Context(new Logger(), events2, view2, spec, store.Multiplexer, intervalSeconds: 60));

            await InvokeTickAsync(plugin1);
            await InvokeTickAsync(plugin2);

            Assert.True(store.Strings.TryGetValue("tomyum:stable-spectate:players", out var mergedJson));
            using (var doc = JsonDocument.Parse(mergedJson!))
            {
                Assert.True(doc.RootElement.TryGetProperty("10", out _));
                Assert.True(doc.RootElement.TryGetProperty("410", out _));
                Assert.False(doc.RootElement.TryGetProperty("99", out _)); // IRC excluded
            }

            // Shutting down node 1 removes only node 1's players, keeping node 2's online player intact.
            await plugin1.ShutdownAsync();
            Assert.True(store.Strings.TryGetValue("tomyum:stable-spectate:players", out var afterShutdownJson));
            using (var doc = JsonDocument.Parse(afterShutdownJson!))
            {
                Assert.False(doc.RootElement.TryGetProperty("10", out _));
                Assert.True(doc.RootElement.TryGetProperty("410", out _));
            }

            await plugin2.ShutdownAsync();
        }
        finally
        {
            await loader1.UnloadAsync(plugin1);
            await loader2.UnloadAsync(plugin2);
            Directory.Delete(root1, recursive: true);
            Directory.Delete(root2, recursive: true);
        }
    }

    [Fact]
    public async Task Preserves_beatmap_when_status_becomes_idle_before_final_passed_bundle()
    {
        var store = new FakeRedisStore();
        store.Strings["tomyum:stable-spectate:watched"] = "[10]";
        var (root, plugin, loader) = await LoadRealPluginAsync();
        try
        {
            var view = new FakePlayerView([
                new PluginPlayerInfo(10, "lily", 1, 2, "Map A", "md5a", 7777, 64, 0, "b20261118.1", "stable"),
            ]);
            var spec = new FakeSpectating();
            var events = new Events();

            await plugin.InitializeAsync(new Context(new Logger(), events, view, spec, store.Multiplexer, intervalSeconds: 60));
            await InvokeTickAsync(plugin);

            // osu!(stable) flips status to Idle (BeatmapId = 0) right before its final Passed (action = 3) bundle arrives.
            view.Players = [
                new PluginPlayerInfo(10, "lily", 1, 0, "", "", 0, 0, 0, "b20261118.1", "stable"),
            ];
            await events.PublishAsync(new SpectateFrameEvent(10, Bundle(true, action: 3, (2000, 128f, 96f, 0))));

            var published = Assert.Single(store.Published);
            Assert.Equal("tomyum:stable-spectate:frames", published.Channel);
            using var doc = JsonDocument.Parse(published.Message);
            Assert.Equal(7777L, doc.RootElement.GetProperty("BeatmapId").GetInt64());
            Assert.Equal(64u, doc.RootElement.GetProperty("Mods").GetUInt32());
            Assert.Equal(3, doc.RootElement.GetProperty("Action").GetInt32());

            await plugin.ShutdownAsync();
        }
        finally
        {
            await loader.UnloadAsync(plugin);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Paused_status_counts_as_playing_and_passed_submission_publishes_fallback_action()
    {
        var store = new FakeRedisStore();
        store.Strings["tomyum:stable-spectate:watched"] = "[10]";
        store.Strings["tomyum:stable-spectate:watchers"] = "{\"10\":[524]}";
        var (root, plugin, loader) = await LoadRealPluginAsync();
        try
        {
            // Action = 10 is Paused in osu!(stable).
            var view = new FakePlayerView([
                new PluginPlayerInfo(10, "lily", 1, 10, "Map A", "md5a", 7777, 8, 0, "b20261118.1", "stable"),
            ]);
            var spec = new FakeSpectating();
            var events = new Events();

            await plugin.InitializeAsync(new Context(new Logger(), events, view, spec, store.Multiplexer, intervalSeconds: 60));
            await InvokeTickAsync(plugin);

            using (var playersDoc = JsonDocument.Parse(store.Strings["tomyum:stable-spectate:players"]))
            {
                Assert.True(playersDoc.RootElement.GetProperty("10").GetProperty("Playing").GetBoolean());
            }
            Assert.Equal(1, spec.QuietAttachCalls);
            Assert.Equal(0, spec.LoudAttachCalls);

            await events.PublishAsync(new ScoreSubmittedEvent(
                ScoreId: 999,
                UserId: 10,
                BeatmapId: 7777,
                BeatmapSetId: 1111,
                BeatmapMd5: "md5a",
                GameMode: 0,
                Mods: 8,
                Accuracy: 0.99,
                TotalScore: 1234567,
                MaxCombo: 450,
                Misses: 1,
                Grade: "A",
                Pp: 300,
                Passed: true,
                ClientVersion: "b20261118.1"));

            var published = Assert.Single(store.Published);
            using var msgDoc = JsonDocument.Parse(published.Message);
            Assert.Equal(9, msgDoc.RootElement.GetProperty("Action").GetInt32());
            Assert.Equal(1234567L, msgDoc.RootElement.GetProperty("Score").GetProperty("TotalScore").GetInt64());

            await plugin.ShutdownAsync();
        }
        finally
        {
            await loader.UnloadAsync(plugin);
            Directory.Delete(root, recursive: true);
        }
    }

    private static Task InvokeTickAsync(IPlugin plugin)
    {
        var tick = plugin.GetType().GetMethod("TickAsync", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        return (Task)tick.Invoke(plugin, [CancellationToken.None])!;
    }

    private static byte[] Bundle(bool todaysLayout, byte action, params (int Time, float X, float Y, byte Buttons)[] frames)
    {
        var bytes = new List<byte>();
        void I32(int v) { var b = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); bytes.AddRange(b); }
        void U16(int v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)v); bytes.AddRange(b); }
        void F32(float v) { var b = new byte[4]; BinaryPrimitives.WriteSingleLittleEndian(b, v); bytes.AddRange(b); }

        I32(0);
        U16(frames.Length);
        foreach (var f in frames)
        {
            bytes.Add(f.Buttons);
            bytes.Add(0);
            F32(f.X);
            F32(f.Y);
            I32(f.Time);
        }
        bytes.Add(action);
        // Score frame: time, id, 300/100/50/geki/katu/miss, score, max combo, combo, perfect, hp, tag.
        I32(1016);
        bytes.Add(0);
        U16(123); U16(5); U16(2); U16(30); U16(9); U16(4);
        I32(987654);
        U16(321); U16(17);
        bytes.Add(0); bytes.Add(200); bytes.Add(0);
        if (todaysLayout)
        {
            bytes.Add(0); // no ScoreV2
            U16(7); // sequence
        }
        return bytes.ToArray();
    }

    private static object? Read(IPlugin plugin, byte[] payload)
    {
        var parser = plugin.GetType().Assembly.GetType("TomYum.Plugins.StableSpectate.StableFrames", throwOnError: true)!;
        var read = parser.GetMethod("Read", BindingFlags.Public | BindingFlags.Static)!;
        // ReadOnlySpan can't be boxed: go through a small generic-free wrapper.
        var wrapper = typeof(StableSpectatePluginTests).GetMethod(nameof(Invoke), BindingFlags.NonPublic | BindingFlags.Static)!;
        return wrapper.Invoke(null, new object[] { read, payload });
    }

    private static object? Invoke(MethodInfo read, byte[] payload)
    {
        var del = read.CreateDelegate<ReadSpan>();
        return del(payload);
    }

    private delegate object? ReadSpan(ReadOnlySpan<byte> payload);

    private static object Get(object target, string property) =>
        target.GetType().GetProperty(property)!.GetValue(target)!;

    private static async Task<(string Root, IPlugin Plugin, PluginLoader Loader)> LoadRealPluginAsync()
    {
        var source = FindRealPluginDir();
        var root = Path.Combine(Path.GetTempPath(), "tomyum-stable-spectate-" + Guid.NewGuid().ToString("N"));
        var dest = Path.Combine(root, "tomyum-stable-spectate");
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)));

        var loader = new PluginLoader(allowLooseSource: true);
        var plugins = await loader.LoadAllAsync(root);
        var plugin = Assert.Single(plugins);
        return (root, plugin, loader);
    }

    private static string FindRealPluginDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "plugins", "tomyum-stable-spectate");
            if (File.Exists(Path.Combine(candidate, "plugin.json")))
                return candidate;
        }

        throw new DirectoryNotFoundException("Could not locate plugins/tomyum-stable-spectate from the test base directory.");
    }

    private sealed class Logger : IPluginLogger
    {
        public List<string> Warnings { get; } = new();

        public void Info(string message)
        {
        }

        public void Warn(string message) => Warnings.Add(message);

        public void Error(string message, Exception? exception = null) => Warnings.Add(message);
    }

    private sealed class Events : IEventBus
    {
        private readonly List<object> _handlers = new();

        public int Subscriptions { get; private set; }

        public IDisposable Subscribe<TEvent>(Func<TEvent, CancellationToken, Task> handler) where TEvent : IPluginEvent
        {
            Subscriptions++;
            _handlers.Add(handler);
            return new Unsub(() =>
            {
                Subscriptions--;
                _handlers.Remove(handler);
            });
        }

        public async Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : IPluginEvent
        {
            foreach (var h in _handlers.OfType<Func<TEvent, CancellationToken, Task>>().ToList())
                await h(@event, cancellationToken);
        }

        private sealed class Unsub(Action dispose) : IDisposable
        {
            public void Dispose() => dispose();
        }
    }

    private sealed class Context(
        IPluginLogger logger,
        IEventBus events,
        IHostPlayerView? playerView = null,
        IHostSpectating? spectating = null,
        IConnectionMultiplexer? redis = null,
        int intervalSeconds = 2) : IPluginContext, IServiceProvider
    {
        public IPluginConfig Config { get; } = new FixedIntervalConfig(intervalSeconds);

        public IPluginLogger Logger { get; } = logger;

        public IEventBus Events { get; } = events;

        public ICommandRegistry Commands => throw new NotSupportedException();

        public IHttpRouteRegistry Http => throw new NotSupportedException();

        public IPluginDataAccess? Data => null;

        public TService? GetHostService<TService>() where TService : class
        {
            if (typeof(TService) == typeof(IHostPlayerView))
                return playerView as TService;
            if (typeof(TService) == typeof(IHostSpectating))
                return spectating as TService;
            if (typeof(TService) == typeof(IServiceProvider) && redis is not null)
                return this as TService;
            return null;
        }

        public object? GetService(Type serviceType) =>
            serviceType == typeof(IConnectionMultiplexer) ? redis : null;
    }

    private sealed class FixedIntervalConfig(int intervalSeconds) : IPluginConfig
    {
        public T? Get<T>(string key, T? defaultValue = default) =>
            key == "intervalSeconds" && typeof(T) == typeof(int) ? (T)(object)intervalSeconds : defaultValue;

        public TOptions Bind<TOptions>() where TOptions : new() => new();
    }

    private sealed class FakePlayerView(IReadOnlyList<PluginPlayerInfo> initial) : IHostPlayerView
    {
        public IReadOnlyList<PluginPlayerInfo> Players { get; set; } = initial;

        public int OnlineCount => Players.Count;

        public IReadOnlyList<PluginPlayerInfo> OnlinePlayers => Players;

        public PluginPlayerInfo? FindByUserId(long userId) => Players.FirstOrDefault(p => p.UserId == userId);

        public PluginPlayerInfo? FindByUsername(string username) =>
            Players.FirstOrDefault(p => string.Equals(p.Username, username, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class FakeSpectating : IHostSpectating
    {
        private readonly HashSet<long> _botWatching = new();
        private readonly Dictionary<long, HashSet<long>> _shown = new();

        public int LoudAttachCalls { get; private set; }

        public int QuietAttachCalls { get; private set; }

        public string BotName => "LimeBot";

        public bool AttachBot(long hostUserId)
        {
            LoudAttachCalls++;
            return _botWatching.Add(hostUserId);
        }

        public bool AttachBotQuietly(long hostUserId)
        {
            QuietAttachCalls++;
            return _botWatching.Add(hostUserId);
        }

        public bool DetachBot(long hostUserId) => _botWatching.Remove(hostUserId);

        public bool IsBotWatching(long hostUserId) => _botWatching.Contains(hostUserId);

        public Task<bool> ShowWatcherAsync(long hostUserId, long watcherUserId, CancellationToken cancellationToken = default)
        {
            if (!_shown.TryGetValue(hostUserId, out var set))
                _shown[hostUserId] = set = new HashSet<long>();
            set.Add(watcherUserId);
            return Task.FromResult(true);
        }

        public bool HideWatcher(long hostUserId, long watcherUserId) =>
            _shown.TryGetValue(hostUserId, out var set) && set.Remove(watcherUserId);

        public IReadOnlyCollection<long> ShownWatchers(long hostUserId) =>
            _shown.TryGetValue(hostUserId, out var set) ? set.ToArray() : Array.Empty<long>();
    }

    private sealed class FakeRedisStore
    {
        public ConcurrentDictionary<string, string> Strings { get; } = new(StringComparer.Ordinal);

        public ConcurrentDictionary<string, ConcurrentDictionary<string, string>> Hashes { get; } = new(StringComparer.Ordinal);

        public List<(string Channel, string Message)> Published { get; } = new();

        public IConnectionMultiplexer Multiplexer { get; }

        public FakeRedisStore()
        {
            var db = DispatchProxy.Create<IDatabase, DbProxy>();
            ((DbProxy)(object)db).Store = this;

            var sub = DispatchProxy.Create<ISubscriber, SubProxy>();
            ((SubProxy)(object)sub).Store = this;

            var mux = DispatchProxy.Create<IConnectionMultiplexer, MuxProxy>();
            ((MuxProxy)(object)mux).Db = db;
            ((MuxProxy)(object)mux).Sub = sub;
            Multiplexer = mux;
        }

        public class MuxProxy : DispatchProxy
        {
            public IDatabase Db { get; set; } = null!;

            public ISubscriber Sub { get; set; } = null!;

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
                targetMethod?.Name switch
                {
                    nameof(IConnectionMultiplexer.GetDatabase) => Db,
                    nameof(IConnectionMultiplexer.GetSubscriber) => Sub,
                    _ => throw new NotSupportedException(targetMethod?.Name),
                };
        }

        public class SubProxy : DispatchProxy
        {
            public FakeRedisStore Store { get; set; } = null!;

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                if (targetMethod?.Name == nameof(ISubscriber.PublishAsync) && args is not null)
                {
                    var ch = ((RedisChannel)args[0]!).ToString();
                    var msg = ((RedisValue)args[1]!).ToString();
                    lock (Store.Published)
                        Store.Published.Add((ch, msg));
                    return Task.FromResult(1L);
                }

                throw new NotSupportedException(targetMethod?.Name);
            }
        }

        public class DbProxy : DispatchProxy
        {
            public FakeRedisStore Store { get; set; } = null!;

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                if (targetMethod is null || args is null)
                    throw new NotSupportedException();

                switch (targetMethod.Name)
                {
                    case nameof(IDatabase.HashSetAsync) when args[1] is RedisValue field && args[2] is RedisValue val:
                    {
                        var key = ((RedisKey)args[0]!).ToString();
                        var map = Store.Hashes.GetOrAdd(key, _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
                        var isNew = !map.ContainsKey(field.ToString());
                        map[field.ToString()] = val.ToString();
                        return Task.FromResult(isNew);
                    }
                    case nameof(IDatabase.HashGetAllAsync):
                    {
                        var key = ((RedisKey)args[0]!).ToString();
                        if (!Store.Hashes.TryGetValue(key, out var map))
                            return Task.FromResult(Array.Empty<HashEntry>());
                        return Task.FromResult(map.Select(kv => new HashEntry(kv.Key, kv.Value)).ToArray());
                    }
                    case nameof(IDatabase.HashDeleteAsync) when args[1] is RedisValue singleField:
                    {
                        var key = ((RedisKey)args[0]!).ToString();
                        var removed = Store.Hashes.TryGetValue(key, out var map) && map.TryRemove(singleField.ToString(), out _);
                        return Task.FromResult(removed);
                    }
                    case nameof(IDatabase.HashDeleteAsync) when args[1] is RedisValue[] fields:
                    {
                        var key = ((RedisKey)args[0]!).ToString();
                        long count = 0;
                        if (Store.Hashes.TryGetValue(key, out var map))
                        {
                            foreach (var f in fields)
                            {
                                if (map.TryRemove(f.ToString(), out _))
                                    count++;
                            }
                        }
                        return Task.FromResult(count);
                    }
                    case nameof(IDatabase.KeyExpireAsync):
                        return Task.FromResult(true);
                    case nameof(IDatabase.KeyDeleteAsync) when args[0] is RedisKey delKey:
                        return Task.FromResult(Store.Strings.TryRemove(delKey.ToString(), out _));
                    case nameof(IDatabase.StringSetAsync):
                    {
                        var key = ((RedisKey)args[0]!).ToString();
                        var val = ((RedisValue)args[1]!).ToString();
                        Store.Strings[key] = val;
                        return Task.FromResult(true);
                    }
                    case nameof(IDatabase.StringGetAsync):
                    {
                        var key = ((RedisKey)args[0]!).ToString();
                        return Task.FromResult(Store.Strings.TryGetValue(key, out var val) ? (RedisValue)val : RedisValue.Null);
                    }
                    default:
                        throw new NotSupportedException(targetMethod.Name);
                }
            }
        }
    }
}

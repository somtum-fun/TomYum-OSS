using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using TomYum.Bancho;
using TomYum.Plugins.Abstractions;
using TomYum.Server.Bancho;
using TomYum.Server.Bancho.Packets;
using TomYum.Server.Bancho.Packets.Spectate;
using TomYum.Server.Plugins;

using Xunit;

namespace TomYum.Server.Tests;

/// <summary>
/// BanchoBot spectating for plugins (<see cref="IHostSpectating"/>, osu!dan): the player's client is
/// told BanchoBot joined, frames raise <see cref="SpectateFrameEvent"/> with the action read, nothing is
/// queued for the bot, and it mixes with human spectators.
/// </summary>
public class BotSpectatingTests
{
    private static (PlayerRegistry Registry, OnlinePlayer Bot) Registry()
    {
        var registry = new PlayerRegistry();
        var bot = registry.Add(BanchoBot.CreatePresence());
        return (registry, bot);
    }

    private static OnlinePlayer AddPlayer(PlayerRegistry registry, int userId, string name) =>
        registry.Add(new BanchoPresence { UserId = userId, Username = name });

    private static ClientPacketContext Context(OnlinePlayer player, PlayerRegistry registry, byte[] payload, IServiceProvider? services = null) =>
        new(player, registry, new ChannelRegistry(), new MatchRegistry(),
            services ?? new ServiceCollection().BuildServiceProvider(), payload, new BanchoPacketWriter(16));

    private static List<ushort> PacketIds(byte[] body)
    {
        var ids = new List<ushort>();
        var reader = new BanchoPacketReader(body);
        while (reader.CanReadHeader)
        {
            var header = reader.ReadHeader();
            ids.Add((ushort)header.Id);
            reader.Skip(checked((int)header.Length));
        }

        return ids;
    }

    private static bool Has(OnlinePlayer p, ServerPacketId id) => PacketIds(p.DequeueAll()).Contains((ushort)id);

    /// <summary>A frame bundle in today's layout: extra, count, frames, action, a 29-byte score frame, sequence.</summary>
    private static byte[] Bundle(byte action, int frames = 2)
    {
        var bundle = new List<byte>();
        bundle.AddRange(BitConverter.GetBytes(0));
        bundle.AddRange(BitConverter.GetBytes((ushort)frames));
        bundle.AddRange(new byte[frames * LegacyFrames.ReplayFrameLength]);
        bundle.Add(action);
        bundle.AddRange(new byte[29]);
        bundle.AddRange(BitConverter.GetBytes((ushort)1));
        return [.. bundle];
    }

    [Fact]
    public void AttachBot_tells_the_player_and_queues_nothing_for_the_bot()
    {
        var (registry, bot) = Registry();
        var host = AddPlayer(registry, 10, "Host");
        var spectating = new HostSpectating(registry);

        Assert.True(spectating.AttachBot(host.UserId));
        Assert.True(spectating.AttachBot(host.UserId)); // idempotent

        Assert.True(spectating.IsBotWatching(host.UserId));
        Assert.Equal(1, host.SpectatorCount);
        Assert.Contains(BanchoBot.UserId, host.Spectators);
        Assert.True(host.IsInChannel("#spectator"));
        var ids = PacketIds(host.DequeueAll());
        Assert.Single(ids, id => id == (ushort)ServerPacketId.SpectatorJoined);
        Assert.Null(bot.SpectatingUserId); // the bot keeps no link: it can watch many players
        Assert.Equal(0, bot.QueuedBytes);
    }

    [Fact]
    public void The_bot_watches_several_players_at_once()
    {
        var (registry, _) = Registry();
        var a = AddPlayer(registry, 10, "A");
        var b = AddPlayer(registry, 11, "B");
        var spectating = new HostSpectating(registry);

        Assert.True(spectating.AttachBot(a.UserId));
        Assert.True(spectating.AttachBot(b.UserId));

        Assert.True(spectating.IsBotWatching(a.UserId));
        Assert.True(spectating.IsBotWatching(b.UserId));
    }

    [Fact]
    public void DetachBot_tells_the_player_and_closes_the_channel()
    {
        var (registry, _) = Registry();
        var host = AddPlayer(registry, 10, "Host");
        var spectating = new HostSpectating(registry);
        spectating.AttachBot(host.UserId);
        host.DequeueAll();

        Assert.True(spectating.DetachBot(host.UserId));
        Assert.False(spectating.DetachBot(host.UserId));

        Assert.False(spectating.IsBotWatching(host.UserId));
        Assert.Equal(0, host.SpectatorCount);
        Assert.False(host.IsInChannel("#spectator"));
        Assert.True(Has(host, ServerPacketId.SpectatorLeft));
    }

    [Fact]
    public void Offline_irc_and_bot_targets_are_refused()
    {
        var (registry, _) = Registry();
        var irc = AddPlayer(registry, 12, "Irc");
        irc.IsIrc = true;
        var spectating = new HostSpectating(registry);

        Assert.False(spectating.AttachBot(99));
        Assert.False(spectating.AttachBot(irc.UserId));
        Assert.False(spectating.AttachBot(BanchoBot.UserId));
        Assert.False(spectating.IsBotWatching(99));
    }

    [Fact]
    public async Task A_human_spectator_alongside_the_bot_keeps_the_channel_until_both_leave()
    {
        var (registry, bot) = Registry();
        var host = AddPlayer(registry, 10, "Host");
        var human = AddPlayer(registry, 20, "Human");
        var spectating = new HostSpectating(registry);
        spectating.AttachBot(host.UserId);

        await new StartSpectatingHandler().HandleAsync(Context(human, registry, new BanchoPacketWriter(8).WriteInt32(host.UserId).ToArray()));
        Assert.Equal(2, host.SpectatorCount);
        Assert.True(Has(human, ServerPacketId.FellowSpectatorJoined)); // the human sees BanchoBot

        // Frames reach the human only; nothing piles up on the bot.
        await new SpectateFramesHandler().HandleAsync(Context(host, registry, Bundle(ReplayActions.Standard)));
        Assert.True(Has(human, ServerPacketId.SpectateFrames));
        Assert.Equal(0, bot.QueuedBytes);

        spectating.DetachBot(host.UserId);
        Assert.True(host.IsInChannel("#spectator")); // the human is still there
        await new StopSpectatingHandler().HandleAsync(Context(human, registry, []));
        Assert.False(host.IsInChannel("#spectator"));
    }

    [Fact]
    public async Task Logout_of_a_watched_player_drops_the_bot()
    {
        var (registry, _) = Registry();
        var host = AddPlayer(registry, 10, "Host");
        var spectating = new HostSpectating(registry);
        spectating.AttachBot(host.UserId);

        host.LoggedInUtc = DateTimeOffset.UtcNow.AddMinutes(-1); // past osu!'s stray logout after login
        await new LogoutHandler().HandleAsync(Context(host, registry, []));

        Assert.Equal(0, host.SpectatorCount);
    }

    [Fact]
    public async Task Frames_with_only_the_bot_watching_raise_the_event_with_the_action()
    {
        var (registry, bot) = Registry();
        var host = AddPlayer(registry, 10, "Host");
        new HostSpectating(registry).AttachBot(host.UserId);

        var bus = new EventBus(NullLogger<EventBus>.Instance);
        var seen = new List<SpectateFrameEvent>();
        bus.Subscribe<SpectateFrameEvent>((e, _) => { seen.Add(e); return Task.CompletedTask; });
        var services = new ServiceCollection().AddSingleton<IEventBus>(bus).BuildServiceProvider();

        await new SpectateFramesHandler().HandleAsync(Context(host, registry, Bundle(ReplayActions.Pause), services));
        await new SpectateFramesHandler().HandleAsync(Context(host, registry, [1, 2, 3], services));

        Assert.Equal(2, seen.Count);
        Assert.Equal(host.UserId, seen[0].HostUserId);
        Assert.Equal(ReplayActions.Pause, seen[0].Action);
        Assert.Null(seen[1].Action); // unreadable bundle
        Assert.Equal(0, bot.QueuedBytes);
    }

    [Theory]
    [InlineData("b20240123.2", true)]
    [InlineData("b20140624", true)]
    [InlineData("b20130513", true)]
    [InlineData("b20130303", false)]
    [InlineData("b1122", false)]
    [InlineData("", true)]
    public void Checkable_frames_follow_the_build(string version, bool checkable) =>
        Assert.Equal(checkable, ClientBuild.Parse(version).HasCheckableFrames);

    [Fact]
    public void ReadAction_reads_todays_layout_and_refuses_short_or_odd_bundles()
    {
        Assert.Equal(ReplayActions.Unpause, LegacyFrames.ReadAction(Bundle(ReplayActions.Unpause, frames: 0)));
        Assert.Equal(ReplayActions.Pause, LegacyFrames.ReadAction(Bundle(ReplayActions.Pause, frames: 5)));
        Assert.Null(LegacyFrames.ReadAction(Bundle(200)));
        Assert.Null(LegacyFrames.ReadAction(Bundle(ReplayActions.Pause).AsSpan(0, 10))); // cut before the action
        Assert.Null(LegacyFrames.ReadAction([]));
    }

    [Fact]
    public async Task A_lazer_watcher_is_shown_and_the_quiet_bot_isnt()
    {
        var (registry, _) = Registry();
        var host = AddPlayer(registry, 10, "Host");
        var watcher = AddPlayer(registry, 20, "Watcher"); // their osu!stable session gives the name
        var spectating = new HostSpectating(registry);

        Assert.True(await spectating.ShowWatcherAsync(host.UserId, watcher.UserId));
        Assert.True(spectating.AttachBotQuietly(host.UserId));

        var ids = PacketIds(host.DequeueAll());
        Assert.Contains((ushort)ServerPacketId.UserPresence, ids);
        Assert.Single(ids, id => id == (ushort)ServerPacketId.SpectatorJoined); // the watcher only, not BanchoBot
        Assert.True(spectating.IsBotWatching(host.UserId));
        Assert.Equal([20L], spectating.ShownWatchers(host.UserId));
        Assert.Empty(watcher.DequeueAll());

        // Shown already: SPECTATOR_JOINED again (stable drops the first one when it comes before the presence is applied,
        // and then never streams), but not the presence.
        Assert.True(await spectating.ShowWatcherAsync(host.UserId, watcher.UserId));
        Assert.Equal([(ushort)ServerPacketId.SpectatorJoined], PacketIds(host.DequeueAll()));
    }

    [Fact]
    public void ReannounceWatcher_only_for_a_shown_watcher()
    {
        var (registry, _) = Registry();
        var host = AddPlayer(registry, 10, "Host");

        Assert.False(SpectatorManager.ReannounceWatcher(host, 20));
        Assert.Empty(host.DequeueAll());

        SpectatorManager.ShowWatcher(host, new BanchoPresence { UserId = 20, Username = "Watcher" });
        host.DequeueAll();
        Assert.True(SpectatorManager.ReannounceWatcher(host, 20));
        Assert.Equal([(ushort)ServerPacketId.SpectatorJoined], PacketIds(host.DequeueAll()));

        SpectatorManager.HideWatcher(host, 20, registry);
        host.DequeueAll();
        Assert.False(SpectatorManager.ReannounceWatcher(host, 20));
        Assert.Empty(host.DequeueAll());
    }

    [Fact]
    public async Task Hiding_the_last_watcher_shows_the_quiet_bot()
    {
        var (registry, _) = Registry();
        var host = AddPlayer(registry, 10, "Host");
        AddPlayer(registry, 20, "Watcher");
        var spectating = new HostSpectating(registry);
        await spectating.ShowWatcherAsync(host.UserId, 20);
        spectating.AttachBotQuietly(host.UserId);
        host.DequeueAll();

        Assert.True(spectating.HideWatcher(host.UserId, 20));

        var ids = PacketIds(host.DequeueAll());
        Assert.Contains((ushort)ServerPacketId.SpectatorLeft, ids);
        Assert.Contains((ushort)ServerPacketId.SpectatorJoined, ids); // BanchoBot, so the client keeps streaming
        Assert.Empty(spectating.ShownWatchers(host.UserId));
        Assert.False(spectating.HideWatcher(host.UserId, 20));
    }

    [Fact]
    public void A_quiet_bot_leaves_quietly_and_shows_when_attached_for_real()
    {
        var (registry, _) = Registry();
        var host = AddPlayer(registry, 10, "Host");
        var spectating = new HostSpectating(registry);

        Assert.True(spectating.AttachBotQuietly(host.UserId));
        Assert.Empty(host.DequeueAll());
        Assert.True(spectating.DetachBot(host.UserId));
        Assert.Empty(host.DequeueAll());

        spectating.AttachBotQuietly(host.UserId);
        spectating.AttachBot(host.UserId); // osu!dan: it must be seen
        Assert.True(Has(host, ServerPacketId.SpectatorJoined));
    }

    [Fact]
    public async Task Nobody_is_shown_for_an_unknown_account_or_the_player_themself()
    {
        var (registry, _) = Registry();
        var host = AddPlayer(registry, 10, "Host");
        var spectating = new HostSpectating(registry);

        Assert.False(await spectating.ShowWatcherAsync(host.UserId, 999)); // not online, no account lookup here
        Assert.False(await spectating.ShowWatcherAsync(host.UserId, host.UserId));
        Assert.Empty(host.DequeueAll());
    }

    [Fact]
    public async Task Spectating_someone_not_on_stable_is_refused_with_a_notice()
    {
        var (registry, _) = Registry();
        var player = AddPlayer(registry, 10, "Player");
        AddPlayer(registry, 20, "Host");
        var spectating = new HostSpectating(registry);
        await spectating.ShowWatcherAsync(20, 10); // 10 is on stable here, so it's the other way round below
        player.DequeueAll();

        // 503: only on lazer (shown to someone as watching), not online in osu!stable.
        await new StartSpectatingHandler().HandleAsync(Context(player, registry, BitConverter.GetBytes(503)));

        Assert.Null(player.SpectatingUserId);
        Assert.True(Has(player, ServerPacketId.Notification));
    }

    [Fact]
    public async Task A_hidden_lazer_watcher_leaves_the_online_list()
    {
        var (registry, _) = Registry();
        var host = AddPlayer(registry, 10, "Host");
        var spectating = new HostSpectating(registry);
        await spectating.ShowWatcherAsync(host.UserId, 20); // not online and no account lookup: not shown
        Assert.Empty(spectating.ShownWatchers(host.UserId));

        AddPlayer(registry, 30, "OnStableToo");
        await spectating.ShowWatcherAsync(host.UserId, 30);
        host.DequeueAll();
        spectating.HideWatcher(host.UserId, 30);
        Assert.DoesNotContain((ushort)ServerPacketId.UserLogout, PacketIds(host.DequeueAll())); // still online in stable
    }

    [Fact]
    public async Task AttachBotQuietly_hides_previously_loud_bot_once_watcher_is_shown()
    {
        var (registry, _) = Registry();
        var host = AddPlayer(registry, 10, "Host");
        AddPlayer(registry, 20, "LazerWatcher");
        var spectating = new HostSpectating(registry);

        // Bot was initially shown loudly (e.g. before watchers key arrived or after a reconnect).
        Assert.True(spectating.AttachBot(host.UserId));
        Assert.Contains((ushort)ServerPacketId.SpectatorJoined, PacketIds(host.DequeueAll()));

        // Watcher arrives -> ShowWatcherAsync + AttachBotQuietly transitions BanchoBot from loud to quiet.
        Assert.True(await spectating.ShowWatcherAsync(host.UserId, 20));
        Assert.True(spectating.AttachBotQuietly(host.UserId));

        var packets = host.DequeueAll();
        var ids = PacketIds(packets);
        Assert.Contains((ushort)ServerPacketId.UserPresence, ids);
        Assert.Contains((ushort)ServerPacketId.UserStats, ids);
        Assert.Contains((ushort)ServerPacketId.SpectatorJoined, ids);
        Assert.Contains((ushort)ServerPacketId.SpectatorLeft, ids); // BanchoBot left the visible spectator list

        // Detaching now leaves quietly (no duplicate SpectatorLeft for BanchoBot).
        Assert.True(spectating.DetachBot(host.UserId));
        Assert.DoesNotContain((ushort)ServerPacketId.SpectatorLeft, PacketIds(host.DequeueAll()));
    }

    [Fact]
    public async Task Lazer_only_watcher_resolves_from_user_repository_when_not_on_stable()
    {
        var (registry, _) = Registry();
        var host = AddPlayer(registry, 10, "Host");

        var users = new InMemoryUserRepository();
        await users.AddAsync(new TomYum.Domain.Entities.User
        {
            Id = 524,
            Username = "lazer_only_user",
            SafeName = "lazer_only_user",
            Email = "lazer@example.com",
            PasswordBcrypt = "x",
            Country = "th",
            Privileges = TomYum.Domain.Enums.UserPrivileges.Normal,
        });

        var services = new ServiceCollection()
            .AddSingleton<TomYum.Domain.Repositories.IUserRepository>(users)
            .BuildServiceProvider();
        var spectating = new HostSpectating(registry, services.GetRequiredService<IServiceScopeFactory>());

        Assert.True(await spectating.ShowWatcherAsync(host.UserId, 524));
        var ids = PacketIds(host.DequeueAll());
        Assert.Contains((ushort)ServerPacketId.UserPresence, ids);
        Assert.Contains((ushort)ServerPacketId.UserStats, ids);
        Assert.Single(ids, id => id == (ushort)ServerPacketId.SpectatorJoined);
        Assert.Equal([524L], spectating.ShownWatchers(host.UserId));
    }
}

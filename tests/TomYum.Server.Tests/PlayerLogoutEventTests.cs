using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using TomYum.Bancho;
using TomYum.Plugins.Abstractions;
using TomYum.Server.Bancho;
using TomYum.Server.Plugins;
using Xunit;

namespace TomYum.Server.Tests;

/// <summary>PlayerLogoutEvent: once per ended session, with why.</summary>
public sealed class PlayerLogoutEventTests
{
    private static (BanchoLoginHandler Login, PlayerRegistry Registry, ServiceProvider Services, List<PlayerLogoutEvent> Seen) New()
    {
        var users = new InMemoryUserRepository();
        var registry = new PlayerRegistry();
        var channels = new ChannelRegistry();
        var bus = new EventBus(NullLogger<EventBus>.Instance);
        var seen = new List<PlayerLogoutEvent>();
        bus.Subscribe<PlayerLogoutEvent>((e, _) => { lock (seen) seen.Add(e); return Task.CompletedTask; });
        var services = new ServiceCollection()
            .AddSingleton(new TomYum.Server.Bancho.Packets.BanchoPacketDispatcher(
                [new TomYum.Server.Bancho.Packets.LogoutHandler()], NullLogger<TomYum.Server.Bancho.Packets.BanchoPacketDispatcher>.Instance))
            .AddSingleton(new MatchRegistry()).AddSingleton(registry).AddSingleton(channels)
            .AddSingleton<IEventBus>(bus).AddSingleton(new BuildRefusals(TimeProvider.System))
            .BuildServiceProvider();
        var login = new BanchoLoginHandler(users, new BcryptPasswordHasher(), new InMemoryUserStatsRepository(), registry, channels,
            NullLogger<BanchoLoginHandler>.Instance, services: services, events: bus);
        Assert.True(new RegistrationService(users, new BcryptPasswordHasher(), NullLogger<RegistrationService>.Instance)
            .RegisterAsync("BlueSky", "bluesky@tomyum.dev", "s3cure-pass", create: true, country: "xx", CancellationToken.None).Result.IsValid);
        return (login, registry, services, seen);
    }

    private static string Body(string uninstall) =>
        $"BlueSky\n{new BcryptPasswordHasher().ComputeMd5Hex("s3cure-pass")}\nb20261118.1|0|0|abc:runningunderwine:def:{uninstall}:jkl:|0\n";

    [Fact]
    public async Task EndedByAPlugin_IsKicked_AndALoginOnTheSameMachine_IsARelog()
    {
        var (login, registry, services, seen) = New();
        const string machine = "0123456789abcdef0123456789abcdef";

        var first = await login.HandleAsync(Body(machine), "TH", CancellationToken.None);
        var second = await login.HandleAsync(Body(machine), "TH", CancellationToken.None); // the same machine: replaces it
        Assert.NotNull(second.Token);
        Assert.Equal("relog", Assert.Single(seen).Reason);

        var player = registry.GetByToken(second.Token)!;
        IHostPlayerControl control = new HostPlayerControl(registry, services.GetRequiredService<BuildRefusals>(), services,
            NullLogger<HostPlayerControl>.Instance);
        Assert.True(await control.EndSessionAsync(player.UserId, "bye", refuseSameBuild: false));
        Assert.Equal(["relog", "kicked"], seen.Select(e => e.Reason));
        Assert.All(seen, e => Assert.Equal(("BlueSky", player.UserId), (e.Username, (int)e.UserId)));
        Assert.Null(registry.GetByToken(first.Token));
    }

    [Fact]
    public async Task TheClientsOwnLogout_IsLogout()
    {
        var (login, registry, services, seen) = New();
        var outcome = await login.HandleAsync(Body("fedcba9876543210fedcba9876543210"), "TH", CancellationToken.None);
        var player = registry.GetByToken(outcome.Token!)!;
        player.LoggedInUtc = DateTimeOffset.UtcNow.AddMinutes(-5); // past the just-logged-in grace

        await services.GetRequiredService<TomYum.Server.Bancho.Packets.BanchoPacketDispatcher>().DispatchAsync(player, registry,
            services.GetRequiredService<ChannelRegistry>(), services.GetRequiredService<MatchRegistry>(), services,
            new BanchoPacketWriter(16).WritePacket((ServerPacketId)ClientPacketId.Logout, w => w.WriteInt32(0)).ToArray());

        Assert.Equal("logout", Assert.Single(seen).Reason);
    }
}


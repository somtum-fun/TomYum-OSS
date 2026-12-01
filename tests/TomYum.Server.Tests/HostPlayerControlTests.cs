using System.Text;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using TomYum.Bancho;
using TomYum.Plugins.Abstractions;
using TomYum.Server.Bancho;
using Xunit;

namespace TomYum.Server.Tests;

/// <summary>A plugin ending a session (IHostPlayerControl), and that build refused at login for a while (BuildRefusals).</summary>
public sealed class HostPlayerControlTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void ARefusal_IsForThatBuild_AndForAnHour()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var refusals = new BuildRefusals(clock);
        refusals.Refuse(5, "b20261118.1", "update please");

        Assert.Equal("update please", refusals.ReasonFor(5, "b20261118.1"));
        Assert.Null(refusals.ReasonFor(5, "b20261119.1"));
        Assert.Null(refusals.ReasonFor(6, "b20261118.1"));
        clock.Now += BuildRefusals.Duration;
        Assert.Null(refusals.ReasonFor(5, "b20261118.1"));
    }

    [Fact]
    public async Task APluginEndsASession_ThenThatBuildIsRefusedAtLogin_AnotherOneLetIn()
    {
        var users = new InMemoryUserRepository();
        var registry = new PlayerRegistry();
        var channels = new ChannelRegistry();
        var services = new ServiceCollection()
            .AddSingleton(new TomYum.Server.Bancho.Packets.BanchoPacketDispatcher(
                [new TomYum.Server.Bancho.Packets.LogoutHandler()], NullLogger<TomYum.Server.Bancho.Packets.BanchoPacketDispatcher>.Instance))
            .AddSingleton(new MatchRegistry()).AddSingleton(registry).AddSingleton(channels)
            .AddSingleton(new BuildRefusals(TimeProvider.System))
            .BuildServiceProvider();
        var handler = new BanchoLoginHandler(users, new BcryptPasswordHasher(), new InMemoryUserStatsRepository(), registry, channels,
            NullLogger<BanchoLoginHandler>.Instance, services: services);
        Assert.True((await new RegistrationService(users, new BcryptPasswordHasher(), NullLogger<RegistrationService>.Instance)
            .RegisterAsync("BlueSky", "bluesky@tomyum.dev", "s3cure-pass", create: true, country: "xx", CancellationToken.None)).IsValid);
        var md5 = new BcryptPasswordHasher().ComputeMd5Hex("s3cure-pass");
        string Body(string version) => $"BlueSky\n{md5}\n{version}|0|0|abc:runningunderwine:def:ghi:jkl:|0\n";

        var first = await handler.HandleAsync(Body("b20261118.1"), "TH", CancellationToken.None);
        Assert.NotNull(first.Token);
        var player = registry.GetByToken(first.Token)!;
        Assert.Equal(("b20261118.1", "stable"), (new TomYum.Server.Plugins.HostPlayerView(registry).FindByUserId(player.UserId)!.ClientVersion,
            new TomYum.Server.Plugins.HostPlayerView(registry).FindByUserId(player.UserId)!.ClientKind));

        IHostPlayerControl control = new TomYum.Server.Plugins.HostPlayerControl(registry, services.GetRequiredService<BuildRefusals>(), services,
            NullLogger<TomYum.Server.Plugins.HostPlayerControl>.Instance);
        Assert.True(await control.EndSessionAsync(player.UserId, "This build is no longer accepted."));
        Assert.Null(registry.GetByToken(first.Token));
        Assert.False(await control.EndSessionAsync(player.UserId, "again"));

        var again = await handler.HandleAsync(Body("b20261118.1"), "TH", CancellationToken.None);
        Assert.Null(again.Token);
        Assert.Contains("This build is no longer accepted.", Encoding.UTF8.GetString(again.Body));
        Assert.NotNull((await handler.HandleAsync(Body("b20261119.1"), "TH", CancellationToken.None)).Token);
    }
}

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TomYum.Bancho;
using TomYum.Domain.Entities;
using TomYum.Domain.Enums;
using TomYum.Domain.Repositories;
using TomYum.Domain.Services;
using TomYum.Server.Bancho;
using TomYum.Server.Tests.Bancho;
using Xunit;

namespace TomYum.Server.Tests.Admin;

/// <summary>Hardware hashes at login and the first-login ban-evasion check (<see cref="BanchoLoginHandler"/>).</summary>
public sealed class BanEvasionTests
{
    private const string PathA = "11111111111111111111111111111111";
    private const string AdaptersA = "22222222222222222222222222222222";
    private const string UninstallA = "33333333333333333333333333333333";
    private const string DiskA = "44444444444444444444444444444444";
    private const string Other = "99999999999999999999999999999999";
    private const string Md5Zero = "cfcd208495d565ef66e7dff9f98764da";

    [Fact]
    public void Match_UsesAllHashes_ButOnlyTheUninstallIdUnderWine()
    {
        Assert.Equal(new ClientHashQuery(AdaptersA, UninstallA, DiskA), ClientHashMatch.For("1c.1b.0d", AdaptersA, UninstallA, DiskA));
        Assert.Equal(new ClientHashQuery(null, UninstallA, null, IsWine: true), ClientHashMatch.For("runningunderwine", AdaptersA, UninstallA, DiskA));
        // Wine's usual disk serial gives it away even with a real-looking adapter list.
        Assert.Equal(new ClientHashQuery(null, UninstallA, null, IsWine: true), ClientHashMatch.For("1c.1b.0d", AdaptersA, UninstallA, ClientHashMatch.WineDisk));
        // Android 11+ / iOS / sandboxed clients where every interface returns an empty MAC ("......").
        Assert.Equal(new ClientHashQuery(null, UninstallA, DiskA), ClientHashMatch.For("......", "db84f1697c9979a605ca74cedba13bf5", UninstallA, DiskA));
        Assert.Equal(new ClientHashQuery(null, UninstallA, DiskA), ClientHashMatch.For(new string('.', 80), AdaptersA, UninstallA, DiskA));
    }

    [Theory]
    [InlineData(Md5Zero)]                               // a disk without a serial
    [InlineData("d41d8cd98f00b204e9800998ecf8427e")]    // md5("")
    [InlineData("5058f1af8388633f609cadb75a75dc9d")]    // md5(".")
    [InlineData("9c6653e1e46054746f465ecda05b9cdb")]    // md5("....")
    [InlineData("db84f1697c9979a605ca74cedba13bf5")]    // md5("......") — Android 6-interface dot-only list
    [InlineData(ClientHashMatch.WineAdapters)]
    [InlineData(ClientHashMatch.WineDisk)]
    [InlineData("")]
    [InlineData("not-a-hash")]
    [InlineData("1234")]
    public void MeaninglessHashes_NeverMatch(string hash) => Assert.Null(ClientHashMatch.Usable(hash));

    [Fact]
    public void Hashes_AreNormalised() =>
        Assert.Equal("abcdef00abcdef00abcdef00abcdef00", ClientHashMatch.Usable(" ABCDEF00abcdef00ABCDEF00abcdef00 "));

    [Fact]
    public async Task NewAccount_OnARestrictedPlayersMachine_IsRefused_WithTheNotice()
    {
        var (handler, registry, users, hashes) = NewLogin();
        var cheater = await AddUserAsync(users, "Cheater");
        await LogInAsync(handler, "Cheater", AdaptersA, UninstallA, DiskA);
        await RestrictAsync(users, cheater);
        var fresh = await AddUserAsync(users, "Fresh");

        // A reinstalled osu!: new uninstall id, same adapters and disk.
        var outcome = await LogInAsync(handler, "Fresh", AdaptersA, Other, DiskA);

        Assert.Null(outcome.Token);
        Assert.Null(registry.GetByUserId(fresh.Id));
        Assert.Equal(BanchoLoginHandler.EvasionNotice, Notice(outcome.Body));
        Assert.Equal(-1, UserIdPacket(outcome.Body));
        // Still recorded, so staff see the attempt with !alts; still unverified.
        Assert.Single(await hashes.ListAsync(fresh.Id));
        Assert.False(await hashes.IsVerifiedAsync(fresh.Id));
    }

    [Fact]
    public async Task BotAccount_IsRefused_WithTheIrcNotice()
    {
        var (handler, registry, users, _) = NewLogin();
        var hasher = new BcryptPasswordHasher();
        var bot = await users.AddAsync(new User
        {
            Username = "HelperBot",
            Email = "bot@bots.invalid",
            PasswordBcrypt = hasher.HashPassword(hasher.ComputeMd5Hex("password")),
            IsBot = true,
        });

        var outcome = await LogInAsync(handler, "HelperBot", AdaptersA, UninstallA, DiskA);

        Assert.Null(outcome.Token);
        Assert.Null(registry.GetByUserId(bot.Id));
        Assert.Equal(BanchoLoginHandler.BotNotice, Notice(outcome.Body));
        Assert.Equal(-1, UserIdPacket(outcome.Body));
    }

    [Fact]
    public async Task DeletedAccount_IsRefused_WithTheNotice()
    {
        var (handler, registry, users, _) = NewLogin();
        var hasher = new BcryptPasswordHasher();
        var gone = await users.AddAsync(new User
        {
            Username = "DeletedUser_99",
            Email = string.Empty,
            PasswordBcrypt = hasher.HashPassword(hasher.ComputeMd5Hex("password")),
            IsDeleted = true,
        });

        var outcome = await LogInAsync(handler, "DeletedUser_99", AdaptersA, UninstallA, DiskA);

        Assert.Null(outcome.Token);
        Assert.Null(registry.GetByUserId(gone.Id));
        Assert.Equal(BanchoLoginHandler.DeletedNotice, Notice(outcome.Body));
    }

    [Fact]
    public async Task NewAccount_SharingWithAnUnrestrictedPlayer_GetsIn_AndIsVerified()
    {
        var (handler, _, users, hashes) = NewLogin();
        await AddUserAsync(users, "Sibling");
        await LogInAsync(handler, "Sibling", AdaptersA, UninstallA, DiskA);
        var fresh = await AddUserAsync(users, "Fresh");

        var outcome = await LogInAsync(handler, "Fresh", AdaptersA, UninstallA, DiskA);

        Assert.NotNull(outcome.Token);
        Assert.True(await hashes.IsVerifiedAsync(fresh.Id));
    }

    [Fact]
    public async Task VerifiedAccount_GetsIn_ButStaffAreToldOnce()
    {
        var staffLog = new RecordingStaffLog();
        var (handler, registry, users, _) = NewLogin(staffLog);
        var cheater = await AddUserAsync(users, "Cheater");
        var regular = await AddUserAsync(users, "Regular");
        registry.Remove((await LogInAsync(handler, "Regular", Other, Other, Other)).Token!);

        // Later the regular's machine turns out to be shared with a restricted account.
        await LogInAsync(handler, "Cheater", AdaptersA, UninstallA, DiskA);
        await RestrictAsync(users, cheater);
        var outcome = await LogInAsync(handler, "Regular", AdaptersA, UninstallA, DiskA);

        Assert.NotNull(outcome.Token);
        Assert.NotNull(registry.GetByUserId(regular.Id));
        var alert = Assert.Single(staffLog.Entries);
        Assert.Equal((BanchoLoginHandler.SharedMachineAction, regular.Id, cheater.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            (alert.Action, (int)alert.TargetId!, alert.Result));
        Assert.Contains("same machine as restricted Cheater", alert.Summary, StringComparison.Ordinal);

        // Once per pair: logging in again says nothing new.
        registry.Remove(outcome.Token!);
        Assert.NotNull((await LogInAsync(handler, "Regular", AdaptersA, UninstallA, DiskA)).Token);
        Assert.Single(staffLog.Entries);
    }

    [Theory]
    [InlineData("runningunderwine", AdaptersA, Other, DiskA, true)]  // Wine: adapters and disk don't count
    [InlineData("runningunderwine", Other, UninstallA, Other, false)]
    [InlineData("1c.1b", Other, Other, Md5Zero, true)]              // md5("0") disk: everyone has it
    [InlineData("1c.1b", AdaptersA, Other, Other, true)]             // one hash: let in (staff told)
    [InlineData("1c.1b", AdaptersA, Other, DiskA, false)]            // two: refused
    [InlineData("1c.1b", Other, UninstallA, DiskA, false)]
    public async Task Guards(string adaptersStr, string adapters, string uninstall, string disk, bool getsIn)
    {
        var (handler, _, users, _) = NewLogin();
        var cheater = await AddUserAsync(users, "Cheater");
        await LogInAsync(handler, "Cheater", AdaptersA, UninstallA, DiskA);
        await LogInAsync(handler, "Cheater", Other.Replace('9', '8'), Other.Replace('9', '7'), Md5Zero);
        await RestrictAsync(users, cheater);
        await AddUserAsync(users, "Fresh");

        var outcome = await LogInAsync(handler, "Fresh", adapters, uninstall, disk, adaptersStr);

        Assert.Equal(getsIn, outcome.Token is not null);
    }

    [Fact]
    public async Task WeakMatch_GetsIn_Unverified_StaffToldOnce_AndAStrongMatchLaterIsRefused()
    {
        var staffLog = new RecordingStaffLog();
        var (handler, registry, users, hashes) = NewLogin(staffLog);
        var cheater = await AddUserAsync(users, "Cheater");
        await LogInAsync(handler, "Cheater", AdaptersA, UninstallA, DiskA);
        await RestrictAsync(users, cheater);
        var fresh = await AddUserAsync(users, "Fresh");

        var first = await LogInAsync(handler, "Fresh", Other, Other, DiskA);

        Assert.NotNull(first.Token);
        Assert.False(await hashes.IsVerifiedAsync(fresh.Id));
        var alert = Assert.Single(staffLog.Entries);
        Assert.Equal(BanchoLoginHandler.SharedMachineAction, alert.Action);
        Assert.Contains("may be an alt of restricted Cheater", alert.Summary, StringComparison.Ordinal);

        registry.Remove(first.Token!);
        Assert.NotNull((await LogInAsync(handler, "Fresh", Other, Other, DiskA)).Token);
        Assert.Single(staffLog.Entries);
        registry.Remove((await LogInAsync(handler, "Fresh", Other, Other, DiskA)).Token!);

        Assert.Null((await LogInAsync(handler, "Fresh", AdaptersA, Other, DiskA)).Token);
    }

    [Fact]
    public async Task CommonDiskSerial_SeenOnManyDifferentMachines_DoesNotCount()
    {
        var (handler, registry, users, _) = NewLogin();
        for (var i = 0; i < ClientHashMatch.CommonMachines; i++)
        {
            await AddUserAsync(users, $"Player{i}");
            var adapters = new string((char)('a' + i), 32);
            registry.Remove((await LogInAsync(handler, $"Player{i}", adapters, new string((char)('a' + i), 31) + "0", DiskA)).Token!);
        }
        await RestrictAsync(users, (await users.GetByUsernameAsync("Player0"))!);
        await AddUserAsync(users, "Fresh");

        // The disk serial alone would be weak anyway; with the adapters too it would be strong,
        // but the disk serial is too common to count, so only the adapters match.
        var outcome = await LogInAsync(handler, "Fresh", new string('a', 32), Other, DiskA);

        Assert.NotNull(outcome.Token);
    }

    [Fact]
    public async Task ManyAltsOnOneMachine_DoNotMakeItsHashesCommon()
    {
        var (handler, registry, users, _) = NewLogin();
        for (var i = 0; i < ClientHashMatch.CommonMachines + 2; i++)
        {
            await AddUserAsync(users, $"Alt{i}");
            registry.Remove((await LogInAsync(handler, $"Alt{i}", AdaptersA, new string((char)('a' + i), 32), DiskA)).Token!);
        }
        await RestrictAsync(users, (await users.GetByUsernameAsync("Alt0"))!);
        await AddUserAsync(users, "Fresh");

        Assert.Null((await LogInAsync(handler, "Fresh", AdaptersA, Other, DiskA)).Token);
    }

    [Fact]
    public async Task Wine_SameUninstallId_RefusedOnlyInTheSameFolder()
    {
        var (handler, _, users, _) = NewLogin();
        var cheater = await AddUserAsync(users, "Cheater");
        await LogInAsync(handler, "Cheater", ClientHashMatch.WineAdapters, UninstallA, DiskA, "runningunderwine");
        await RestrictAsync(users, cheater);
        await AddUserAsync(users, "OtherFolder");
        await AddUserAsync(users, "SameFolder");

        Assert.NotNull((await LogInAsync(handler, "OtherFolder", ClientHashMatch.WineAdapters, UninstallA, DiskA, "runningunderwine", Other)).Token);
        Assert.Null((await LogInAsync(handler, "SameFolder", ClientHashMatch.WineAdapters, UninstallA, DiskA, "runningunderwine")).Token);
    }

    [Fact]
    public async Task WindowsLogin_DoesNotMatchAWinePlayersDiskSerial()
    {
        var (handler, _, users, _) = NewLogin();
        var cheater = await AddUserAsync(users, "Cheater");
        await LogInAsync(handler, "Cheater", ClientHashMatch.WineAdapters, UninstallA, DiskA, "runningunderwine");
        await RestrictAsync(users, cheater);
        var fresh = await AddUserAsync(users, "Fresh");

        Assert.NotNull((await LogInAsync(handler, "Fresh", AdaptersA, Other, DiskA)).Token);
    }

    [Fact]
    public async Task HardwareBan_OneHashInCommon_LetsInAndTellsStaff()
    {
        var staffLog = new RecordingStaffLog();
        var bans = new BannedAccounts();
        var (handler, _, users, _) = NewLogin(staffLog, bans);
        var cheater = await AddUserAsync(users, "Cheater");
        await LogInAsync(handler, "Cheater", AdaptersA, UninstallA, DiskA);
        bans.Banned.Add(cheater.Id);
        await RestrictAsync(users, cheater);
        await AddUserAsync(users, "Fresh");

        Assert.NotNull((await LogInAsync(handler, "Fresh", Other, Other, DiskA)).Token);
        Assert.Contains(staffLog.Entries, e => e.Action == BanchoLoginHandler.SharedMachineAction);
        Assert.DoesNotContain(staffLog.Entries, e => e.Action == BanchoLoginHandler.BannedMachineAction);
    }

    [Fact]
    public async Task Staff_AreNeverChecked()
    {
        var (handler, _, users, _) = NewLogin();
        var cheater = await AddUserAsync(users, "Cheater");
        await LogInAsync(handler, "Cheater", AdaptersA, UninstallA, DiskA);
        await RestrictAsync(users, cheater);
        await AddUserAsync(users, "Helper", UserPrivileges.Normal | UserPrivileges.Moderator);

        Assert.NotNull((await LogInAsync(handler, "Helper", AdaptersA, UninstallA, DiskA)).Token);
    }

    [Fact]
    public async Task Occurrences_Count_PerCombination()
    {
        var (handler, registry, users, hashes) = NewLogin();
        var player = await AddUserAsync(users, "Player");
        for (var i = 0; i < 3; i++)
            registry.Remove((await LogInAsync(handler, "Player", AdaptersA, UninstallA, DiskA)).Token!);
        await LogInAsync(handler, "Player", Other, UninstallA, DiskA);

        var seen = await hashes.ListAsync(player.Id);
        Assert.Equal([1, 3], seen.Select(h => h.Occurrences).Order());
    }

    [Fact]
    public async Task StaffCommands_ListAlts_AndVerifyARefusedAccount()
    {
        var (handler, registry, users, hashes) = NewLogin();
        var cheater = await AddUserAsync(users, "Cheater");
        await LogInAsync(handler, "Cheater", AdaptersA, UninstallA, DiskA);
        await RestrictAsync(users, cheater);
        await AddUserAsync(users, "Fresh");
        Assert.Null((await LogInAsync(handler, "Fresh", AdaptersA, Other, DiskA)).Token);
        var gmt = await AddUserAsync(users, "Gmt", UserPrivileges.Normal | UserPrivileges.Moderator);
        var staffLog = new RecordingStaffLog();
        var services = new ServiceCollection()
            .AddSingleton<IUserRepository>(users)
            .AddSingleton<IClientHashRepository>(hashes)
            .AddSingleton<IStaffLogRepository>(staffLog)
            .BuildServiceProvider();
        var commands = new ModerationCommands(services.GetRequiredService<IServiceScopeFactory>(), registry);

        Assert.Equal("Same machine as Fresh: Cheater (restricted).", await commands.RunAsync(gmt.Id, "alts", ["Fresh"]));
        Assert.Equal("No other accounts seen on Gmt's machine(s).", await commands.RunAsync(gmt.Id, "alts", ["Gmt"]));
        Assert.Equal("That command is staff-only.", await commands.RunAsync(cheater.Id, "verify", ["Cheater"]));
        Assert.StartsWith("Verified Fresh", await commands.RunAsync(gmt.Id, "verify", ["Fresh"]));
        Assert.Equal("Fresh is already verified.", await commands.RunAsync(gmt.Id, "verify", ["Fresh"]));
        Assert.Equal("user.verify", Assert.Single(staffLog.Entries).Action);

        Assert.NotNull((await LogInAsync(handler, "Fresh", AdaptersA, Other, Other)).Token);
    }

    [Fact]
    public async Task BannedAccount_GetsMinusThree_AndNoSession()
    {
        var bans = new BannedAccounts();
        var (handler, registry, users, _) = NewLogin(bans: bans);
        var cheater = await AddUserAsync(users, "Cheater");
        bans.Banned.Add(cheater.Id);

        var outcome = await LogInAsync(handler, "Cheater", AdaptersA, UninstallA, DiskA);

        Assert.Null(outcome.Token);
        Assert.Null(registry.GetByUserId(cheater.Id));
        Assert.Equal(-3, UserIdPacket(outcome.Body));
    }

    [Fact]
    public async Task BannedAccount_WrongPassword_StaysAPlainFailure()
    {
        var bans = new BannedAccounts();
        var (handler, _, users, _) = NewLogin(bans: bans);
        var cheater = await AddUserAsync(users, "Cheater");
        bans.Banned.Add(cheater.Id);

        var body = $"Cheater\n{new BcryptPasswordHasher().ComputeMd5Hex("wrong")}\nb20231228.1|0|0|{PathA}:1c.1b.0d:{AdaptersA}:{UninstallA}:{DiskA}:|0\n";
        var outcome = await handler.HandleAsync(body, "TH", CancellationToken.None);

        Assert.Equal(-1, UserIdPacket(outcome.Body));
    }

    [Fact]
    public async Task HardwareBan_RefusesOldAndNewAccountsOnTheMachine_OncePerPairInTheLog()
    {
        var staffLog = new RecordingStaffLog();
        var bans = new BannedAccounts();
        var (handler, registry, users, _) = NewLogin(staffLog, bans);
        var cheater = await AddUserAsync(users, "Cheater");
        var alt = await AddUserAsync(users, "VerifiedAlt");
        registry.Remove((await LogInAsync(handler, "Cheater", AdaptersA, UninstallA, DiskA)).Token!);
        registry.Remove((await LogInAsync(handler, "VerifiedAlt", AdaptersA, UninstallA, DiskA)).Token!);
        bans.Banned.Add(cheater.Id);
        var fresh = await AddUserAsync(users, "Fresh");

        var oldAccount = await LogInAsync(handler, "VerifiedAlt", AdaptersA, UninstallA, DiskA);
        await LogInAsync(handler, "VerifiedAlt", AdaptersA, UninstallA, DiskA);
        var newAccount = await LogInAsync(handler, "Fresh", Other, UninstallA, DiskA);

        Assert.Equal(-3, UserIdPacket(oldAccount.Body));
        Assert.Equal(-3, UserIdPacket(newAccount.Body));
        Assert.Null(registry.GetByUserId(alt.Id));
        Assert.Null(registry.GetByUserId(fresh.Id));
        Assert.Equal(2, staffLog.Entries.Count(e => e.Action == BanchoLoginHandler.BannedMachineAction));
    }

    [Fact]
    public async Task HardwareBan_FollowsTheMachinesABannedAccountTriesFrom()
    {
        var bans = new BannedAccounts();
        var (handler, _, users, _) = NewLogin(bans: bans);
        var cheater = await AddUserAsync(users, "Cheater");
        await AddUserAsync(users, "SecondPc");
        bans.Banned.Add(cheater.Id);

        await LogInAsync(handler, "Cheater", AdaptersA, UninstallA, DiskA);
        var outcome = await LogInAsync(handler, "SecondPc", AdaptersA, UninstallA, DiskA);

        Assert.Equal(-3, UserIdPacket(outcome.Body));
    }

    [Fact]
    public async Task HardwareBan_LeavesStaffWhitelistedAndOtherMachinesAlone()
    {
        var bans = new BannedAccounts();
        var (handler, _, users, _) = NewLogin(bans: bans);
        var cheater = await AddUserAsync(users, "Cheater");
        await LogInAsync(handler, "Cheater", AdaptersA, UninstallA, DiskA);
        bans.Banned.Add(cheater.Id);
        await AddUserAsync(users, "Helper", UserPrivileges.Normal | UserPrivileges.Moderator);
        var cafe = await AddUserAsync(users, "CafePlayer");
        await AddUserAsync(users, "Stranger");
        bans.Whitelisted.Add(cafe.Id);

        Assert.NotNull((await LogInAsync(handler, "Helper", AdaptersA, UninstallA, DiskA)).Token);
        Assert.NotNull((await LogInAsync(handler, "CafePlayer", AdaptersA, UninstallA, DiskA)).Token);
        Assert.NotNull((await LogInAsync(handler, "Stranger", Other, Other, Other)).Token);

        // Unbanning lifts the hardware ban with it.
        bans.Banned.Clear();
        await AddUserAsync(users, "Unbanned");
        Assert.NotNull((await LogInAsync(handler, "Unbanned", AdaptersA, UninstallA, DiskA)).Token);
    }

    private static (BanchoLoginHandler, PlayerRegistry, InMemoryUserRepository, InMemoryClientHashRepository) NewLogin(IStaffLogRepository? staffLog = null, IAccountBans? bans = null)
    {
        var users = new InMemoryUserRepository();
        var registry = new PlayerRegistry();
        var hashes = new InMemoryClientHashRepository();
        var handler = new BanchoLoginHandler(users, new BcryptPasswordHasher(), new InMemoryUserStatsRepository(), registry,
            new ChannelRegistry(), NullLogger<BanchoLoginHandler>.Instance, clientHashes: hashes, staffLog: staffLog, bans: bans);
        return (handler, registry, users, hashes);
    }

    private static Task<BanchoLoginHandler.LoginOutcome> LogInAsync(
        BanchoLoginHandler handler, string username, string adapters, string uninstall, string disk, string adaptersStr = "1c.1b.0d", string path = PathA)
    {
        var body = $"{username}\n{new BcryptPasswordHasher().ComputeMd5Hex("password")}\nb20231228.1|0|0|{path}:{adaptersStr}:{adapters}:{uninstall}:{disk}:|0\n";
        return handler.HandleAsync(body, "TH", CancellationToken.None);
    }

    private static async Task<User> AddUserAsync(InMemoryUserRepository users, string name, UserPrivileges privileges = UserPrivileges.Normal)
    {
        var hasher = new BcryptPasswordHasher();
        return await users.AddAsync(new User
        {
            Username = name,
            Email = $"{name.ToLowerInvariant()}@tomyum.dev",
            PasswordBcrypt = hasher.HashPassword(hasher.ComputeMd5Hex("password")),
            Privileges = privileges,
        });
    }

    private static Task<User> RestrictAsync(InMemoryUserRepository users, User user) =>
        users.UpdateAsync(new User
        {
            Id = user.Id,
            Username = user.Username,
            SafeName = user.SafeName,
            Email = user.Email,
            PasswordBcrypt = user.PasswordBcrypt,
            Privileges = user.Privileges,
            IsRestricted = true,
        });

    private static string? Notice(byte[] body)
    {
        var reader = new BanchoPacketReader(body);
        while (reader.CanReadHeader)
        {
            var header = reader.ReadHeader();
            if ((ushort)header.Id == (ushort)ServerPacketId.Notification)
                return reader.ReadString();
            reader.ReadBytes((int)header.Length);
        }
        return null;
    }

    private static int? UserIdPacket(byte[] body)
    {
        var reader = new BanchoPacketReader(body);
        while (reader.CanReadHeader)
        {
            var header = reader.ReadHeader();
            if ((ushort)header.Id == (ushort)ServerPacketId.UserId)
                return reader.ReadInt32();
            reader.ReadBytes((int)header.Length);
        }
        return null;
    }

    private sealed class RecordingStaffLog : IStaffLogRepository
    {
        public List<StaffLogEntry> Entries { get; } = [];

        public Task AddAsync(StaffLogEntry entry, CancellationToken cancellationToken = default)
        {
            Entries.Add(entry);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<StaffLogEntry>> ListAsync(StaffLogQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<StaffLogEntry>>(Entries
                .Where(e => (query.Action is null || e.Action == query.Action) && (query.TargetId is null || e.TargetId == query.TargetId))
                .Reverse().Take(query.Limit).ToList());
    }
}

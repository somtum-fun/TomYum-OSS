using TomYum.Domain.Entities;
using TomYum.Persistence.OsuWeb;
using Xunit;

namespace TomYum.Server.Tests.OsuWeb;

/// <summary>The website's names-and-countries lookup for leaderboards: one query for many players.</summary>
public sealed class UserNamesTests : OsuWebDatabaseTest
{
    [MySqlFact]
    public async Task ManyPlayers_TheirNamesAndCountries_InOneAnswer()
    {
        var users = new OsuWebUserRepository(NewOsuWebContext());
        var a = await users.AddAsync(new User { Username = "Alpha", SafeName = "alpha", Email = "a@x.dev", PasswordBcrypt = "x", Country = "nl" });
        var b = await users.AddAsync(new User { Username = "Beta", SafeName = "beta", Email = "b@x.dev", PasswordBcrypt = "x", Country = "th" });

        var names = await new OsuWebUserRepository(NewOsuWebContext()).GetNamesAsync([a.Id, b.Id, a.Id, 999_999, 0]);

        Assert.Equal(2, names.Count); // unknown and invalid ids left out, duplicates once
        Assert.Equal(("Alpha", a.Country), (names[a.Id].Username, names[a.Id].Country));
        Assert.Equal(("Beta", b.Country), (names[b.Id].Username, names[b.Id].Country));
        // The same as a full lookup gives (the board used GetByIdAsync before).
        Assert.Equal((await users.GetByIdAsync(b.Id))!.Country, names[b.Id].Country);
        Assert.Empty(await users.GetNamesAsync([]));
    }
}

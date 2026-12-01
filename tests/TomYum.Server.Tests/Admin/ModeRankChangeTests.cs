using TomYum.Server.Admin;
using Xunit;

namespace TomYum.Server.Tests.Admin;

/// <summary>Relax/Autopilot rank arrows: now against 30 days ago.</summary>
public class ModeRankChangeTests
{
    [Fact]
    public void A_drop_is_positive_a_climb_negative_and_a_missing_day_has_none()
    {
        var now = new Dictionary<int, int> { [1] = 5, [2] = 1, [3] = 7 };
        var then = new Dictionary<int, int> { [1] = 2, [2] = 4 };

        var changes = AdminModeRankingsEndpoints.RankChanges(now, then);

        Assert.Equal(3, changes[1]);   // 2 → 5: dropped three places
        Assert.Equal(-3, changes[2]);  // 4 → 1: climbed three
        Assert.False(changes.ContainsKey(3)); // not ranked 30 days ago: no arrow
        Assert.Equal(30, AdminModeRankingsEndpoints.RankChangeDays);
    }
}

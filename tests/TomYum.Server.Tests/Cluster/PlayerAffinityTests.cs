using TomYum.Server.Cluster;
using Xunit;

namespace TomYum.Server.Tests.Cluster;

public sealed class PlayerAffinityTests
{
    private static readonly string[] Names = Enumerable.Range(0, 3000).Select(i => $"player{i}").ToArray();

    [Fact]
    public void TheHomeIsTheSameForTheSameName_InAnyOrderOfNodes_AndAnySpelling()
    {
        Assert.Equal(PlayerAffinity.Pick("Some Player", ["a", "b", "c"]), PlayerAffinity.Pick("some_player", ["c", "a", "b"]));
        Assert.Null(PlayerAffinity.Pick("x", []));
        Assert.Equal("only", PlayerAffinity.Pick("x", ["only"]));
    }

    [Fact]
    public void PlayersSpreadOverTheNodes()
    {
        var counts = Names.GroupBy(n => PlayerAffinity.Pick(n, ["node-1", "node-2", "node-3"])).ToDictionary(g => g.Key!, g => g.Count());
        Assert.Equal(3, counts.Count);
        Assert.All(counts.Values, c => Assert.InRange(c, 850, 1150));
    }

    [Fact]
    public void ANewNode_TakesOnlyItsShare()
    {
        var before = Names.ToDictionary(n => n, n => PlayerAffinity.Pick(n, ["node-1", "node-2", "node-3"]));
        var after = Names.ToDictionary(n => n, n => PlayerAffinity.Pick(n, ["node-1", "node-2", "node-3", "node-4"]));
        var moved = Names.Where(n => before[n] != after[n]).ToArray();
        Assert.All(moved, n => Assert.Equal("node-4", after[n]));
        Assert.InRange(moved.Length, 600, 900); // about a quarter
    }
}

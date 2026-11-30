using TomYum.Bancho;
using TomYum.Server.Bancho;

using Xunit;

namespace TomYum.Server.Tests.Bancho;

/// <summary>The budget is one for the whole process: these run alone, not beside other tests' queues.</summary>
[CollectionDefinition(nameof(QueueBudgetTests), DisableParallelization = true)]
public sealed class QueueBudgetCollection;

[Collection(nameof(QueueBudgetTests))]
public sealed class QueueBudgetTests
{
    private static OnlinePlayer Player(int id) => new("t" + id, new BanchoPresence { UserId = id, Username = "P" + id });

    [Fact]
    public void PastTheTotal_TheSessionsFurthestBehindAreEnded_TheOnesKeepingUpStillGetEverything()
    {
        var before = OnlinePlayer.TotalQueueBudget;
        var slow = Player(1);
        var fast = Player(2);
        try
        {
            var chunk = new byte[64 * 1024];
            for (var i = 0; i < OnlinePlayer.SlowQueueBytes / chunk.Length; i++)
                slow.Enqueue(chunk); // 256 KB: behind
            fast.Enqueue(chunk);
            OnlinePlayer.TotalQueueBudget = OnlinePlayer.TotalQueuedBytes + chunk.Length; // one more chunk fits

            fast.Enqueue(chunk); // fills the budget; a session keeping up is never ended for it
            fast.Enqueue(chunk);
            Assert.False(fast.QueueOverflowed);
            Assert.Equal(3 * chunk.Length, fast.QueuedBytes);

            slow.Enqueue(chunk);
            Assert.True(slow.QueueOverflowed);
            Assert.Equal(0, slow.QueuedBytes);
        }
        finally
        {
            OnlinePlayer.TotalQueueBudget = before;
            slow.ReleaseQueue();
            fast.ReleaseQueue();
        }
    }

    [Fact]
    public void TheTotal_FollowsWhatIsQueued_TakenAndReleased()
    {
        var a = Player(3);
        var b = Player(4);
        var start = OnlinePlayer.TotalQueuedBytes;
        a.Enqueue(new byte[1000]);
        b.Enqueue(new byte[500]);
        Assert.Equal(start + 1500, OnlinePlayer.TotalQueuedBytes);
        Assert.Equal(1000, a.DequeueAll().Length);
        Assert.Equal(start + 500, OnlinePlayer.TotalQueuedBytes);
        b.ReleaseQueue();
        Assert.Equal(start, OnlinePlayer.TotalQueuedBytes);
        b.Enqueue(new byte[100]); // gone: nothing more is queued for it
        Assert.Equal(0, b.QueuedBytes);
        Assert.Equal(start, OnlinePlayer.TotalQueuedBytes);
    }

    [Fact]
    public void ASessionRemovedOrReplaced_GivesBackItsQueue()
    {
        var registry = new PlayerRegistry();
        var start = OnlinePlayer.TotalQueuedBytes;
        var first = registry.Add(new BanchoPresence { UserId = 5, Username = "P5" });
        first.Enqueue(new byte[2000]);
        var second = registry.Add(new BanchoPresence { UserId = 5, Username = "P5" }); // a new login replaces it
        Assert.Equal(start, OnlinePlayer.TotalQueuedBytes);
        second.Enqueue(new byte[700]);
        registry.Remove(second.Token);
        Assert.Equal(start, OnlinePlayer.TotalQueuedBytes);
    }
}

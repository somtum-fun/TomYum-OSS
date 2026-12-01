using System.Collections.Concurrent;

namespace TomYum.Server;

/// <summary>
/// At most <c>limit</c> of something per player in any <c>window</c> (screenshot uploads, say). Kept in
/// memory (a restart starts everyone over), or, in a cluster, in Redis so the limit is the cluster's, not each
/// node's (<see cref="TryTakeAsync"/>).
/// </summary>
public sealed class PerUserLimit
{
    private readonly int _limit;
    private readonly TimeSpan _window;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<int, Queue<DateTimeOffset>> _taken = new();

    /// <param name="limit">How many are allowed in a window.</param>
    /// <param name="window">How long the window is.</param>
    /// <param name="time">The clock (tests give their own).</param>
    public PerUserLimit(int limit, TimeSpan window, TimeProvider? time = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        _limit = limit;
        _window = window;
        _time = time ?? TimeProvider.System;
    }

    // A sliding window in a sorted set: drop what's older than the window, count, add when under the limit.
    private const string TakeScript = """
        redis.call('ZREMRANGEBYSCORE', KEYS[1], '-inf', ARGV[1] - ARGV[2])
        if redis.call('ZCARD', KEYS[1]) >= tonumber(ARGV[3]) then return 0 end
        redis.call('ZADD', KEYS[1], ARGV[1], ARGV[4])
        redis.call('PEXPIRE', KEYS[1], ARGV[2])
        return 1
        """;

    /// <summary>
    /// <see cref="TryTake"/> for the whole cluster: counted in Redis under <c>tomyum:limit:&lt;name&gt;:&lt;user&gt;</c>
    /// when <paramref name="redis"/> is given; this node's memory when it isn't, or when Redis can't be reached.
    /// </summary>
    /// <param name="userId">The player.</param>
    /// <param name="name">What's limited (part of the key), e.g. <c>screenshots</c>.</param>
    /// <param name="redis">The cluster's Redis, or null on a lone server.</param>
    public async Task<bool> TryTakeAsync(int userId, string name, StackExchange.Redis.IConnectionMultiplexer? redis)
    {
        if (redis is null)
            return TryTake(userId);
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        try
        {
            var taken = await redis.GetDatabase().ScriptEvaluateAsync(TakeScript,
                [(StackExchange.Redis.RedisKey)$"tomyum:limit:{name}:{userId}"],
                [now, (long)_window.TotalMilliseconds, _limit, $"{now}:{Guid.NewGuid():N}"]).ConfigureAwait(false);
            return (int)taken == 1;
        }
        catch (StackExchange.Redis.RedisException)
        {
            return TryTake(userId);
        }
    }

    /// <summary>Counts one for <paramref name="userId"/> if they're under the limit; false when they aren't.</summary>
    public bool TryTake(int userId)
    {
        var now = _time.GetUtcNow();
        var taken = _taken.GetOrAdd(userId, _ => new Queue<DateTimeOffset>());
        lock (taken)
        {
            while (taken.Count > 0 && now - taken.Peek() >= _window)
                taken.Dequeue();
            if (taken.Count >= _limit)
                return false;
            taken.Enqueue(now);
            return true;
        }
    }
}

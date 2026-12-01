using System.Collections.Concurrent;

namespace TomYum.Server.Bancho;

/// <summary>
/// Client builds refused at login for a while after their session was ended (<see cref="Plugins.HostPlayerControl"/>):
/// per account and exact version string, so the reason is shown when the client logs in again and a newer build gets
/// in at once. In memory, per node.
/// </summary>
public sealed class BuildRefusals(TimeProvider time)
{
    /// <summary>How long a refusal lasts.</summary>
    public static readonly TimeSpan Duration = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<int, (string Version, string Reason, DateTimeOffset Until)> _refused = new();

    /// <summary>Refuses <paramref name="userId"/>'s logins on <paramref name="version"/> for <see cref="Duration"/>.</summary>
    public void Refuse(int userId, string version, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var now = time.GetUtcNow();
        _refused[userId] = (version, reason, now + Duration);
        // Expired ones don't pile up.
        if (_refused.Count > 1000)
        {
            foreach (var (id, entry) in _refused)
            {
                if (entry.Until <= now)
                    _refused.TryRemove(id, out _);
            }
        }
    }

    /// <summary>Why a login from <paramref name="userId"/> on <paramref name="version"/> is refused, or null.</summary>
    public string? ReasonFor(int userId, string? version)
    {
        if (string.IsNullOrEmpty(version) || !_refused.TryGetValue(userId, out var entry))
            return null;
        if (entry.Until <= time.GetUtcNow())
        {
            _refused.TryRemove(userId, out _);
            return null;
        }
        return string.Equals(entry.Version, version, StringComparison.Ordinal) ? entry.Reason : null;
    }
}

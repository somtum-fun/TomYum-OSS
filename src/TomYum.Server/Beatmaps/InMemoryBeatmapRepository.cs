using System.Collections.Concurrent;
using TomYum.Domain.Entities;
using TomYum.Domain.Enums;
using TomYum.Domain.Repositories;

namespace TomYum.Server.Beatmaps;

/// <summary>
/// Beatmaps kept in memory, for running without a database (<c>DB=off</c>, development). Like the real repository, a
/// status staff froze survives an update of the map's metadata. Gone when the server stops.
/// </summary>
public sealed class InMemoryBeatmapRepository : IBeatmapRepository
{
    private readonly ConcurrentDictionary<int, Beatmap> _byId = new();

    public Task<Beatmap?> GetByMd5Async(string md5, CancellationToken cancellationToken = default) =>
        Task.FromResult(_byId.Values.FirstOrDefault(b => string.Equals(b.Md5, md5, StringComparison.OrdinalIgnoreCase)));

    public Task<Beatmap?> GetByIdAsync(int id, CancellationToken cancellationToken = default) =>
        Task.FromResult(_byId.TryGetValue(id, out var beatmap) ? beatmap : null);

    public Task<IReadOnlyList<Beatmap>> GetBySetAsync(int setId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Beatmap>>(_byId.Values.Where(b => b.SetId == setId).OrderBy(b => b.Id).ToList());

    public Task<bool> SetStatusAsync(int beatmapId, RankedStatus status, CancellationToken cancellationToken = default)
    {
        if (!_byId.TryGetValue(beatmapId, out var beatmap))
            return Task.FromResult(false);
        beatmap.Status = status;
        beatmap.StatusFrozen = true;
        return Task.FromResult(true);
    }

    public Task<bool> UnfreezeStatusAsync(int beatmapId, CancellationToken cancellationToken = default)
    {
        if (!_byId.TryGetValue(beatmapId, out var beatmap))
            return Task.FromResult(false);
        beatmap.StatusFrozen = false;
        return Task.FromResult(true);
    }

    public Task UpsertAsync(Beatmap beatmap, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(beatmap);
        _byId.AddOrUpdate(beatmap.Id, beatmap, (_, existing) =>
        {
            if (existing.StatusFrozen)
            {
                beatmap.Status = existing.Status;
                beatmap.StatusFrozen = true;
            }
            return beatmap;
        });
        return Task.CompletedTask;
    }

    public Task<int> ReserveCustomSetIdAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(_byId.Values.Where(b => b.SetId >= Beatmap.CustomIdFloor).Select(b => b.SetId).DefaultIfEmpty(Beatmap.CustomIdFloor - 1).Max() + 1);

    public Task<int> ReserveCustomBeatmapIdAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(_byId.Keys.Where(id => id >= Beatmap.CustomIdFloor).DefaultIfEmpty(Beatmap.CustomIdFloor - 1).Max() + 1);
}

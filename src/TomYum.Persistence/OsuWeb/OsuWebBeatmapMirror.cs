using Microsoft.EntityFrameworkCore;
using TomYum.Domain.Entities;

namespace TomYum.Persistence.OsuWeb;

/// <summary>
/// Copies TomYum's beatmaps into osu-web's <c>osu_beatmapsets</c>/<c>osu_beatmaps</c> so the website
/// can show them. TomYum's own <c>beatmaps</c> table stays the working copy the server and tools
/// read; this is a one-way mirror (docs/osu-web.md).
/// </summary>
/// <remarks>
/// The server imports a whole set the first time one of its maps is played. Maps that came from the
/// osu! API carry <see cref="Beatmap.Details"/> (AR/OD/CS/HP, BPM, tags, …), which fill the matching
/// columns; without them those columns keep osu-web's defaults and <c>hit_length</c> is the total
/// length.
/// </remarks>
public sealed class OsuWebBeatmapMirror
{
    private readonly OsuWebDbContext _db;
    private readonly bool _importPacks;

    /// <summary>Mirrors into <paramref name="db"/>.</summary>
    /// <param name="db">osu-web's database.</param>
    /// <param name="importPacks">
    /// Whether the osu! API's pack tags create packs and set pack membership
    /// (<see cref="DatabaseOptions.OsuWebImportPacks"/>); off, staff manage the packs on the website.
    /// </param>
    public OsuWebBeatmapMirror(OsuWebDbContext db, bool importPacks = false)
    {
        _db = db;
        _importPacks = importPacks;
    }

    /// <summary>Inserts or updates <paramref name="beatmap"/> and its set on osu-web.</summary>
    public Task WriteAsync(Beatmap beatmap, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(beatmap);

        // Two requests writing the same new map or set at once: the second updates what the first inserted.
        return DuplicateKey.RetryAsync(_db, () => WriteOnceAsync(beatmap, cancellationToken));
    }

    private async Task WriteOnceAsync(Beatmap beatmap, CancellationToken cancellationToken)
    {
        var set = await LoadSetAsync(beatmap, cancellationToken).ConfigureAwait(false);
        var map = await _db.Beatmaps.FirstOrDefaultAsync(b => b.BeatmapId == (uint)beatmap.Id, cancellationToken).ConfigureAwait(false);
        sbyte? setStatus = set?.Approved, mapStatus = map?.Approved;
        short? setOffset = set?.Offset;

        if (!Apply(beatmap, set, map))
            return;

        // A new map or a status/offset that changed (an osu! set's status refreshed, say): lazer looks it up again.
        bool changed = set is null || map is null || set.Approved != setStatus || map.Approved != mapStatus || set.Offset != setOffset;

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _db.ChangeTracker.Clear();

        if (changed)
            await OsuWebBeatmapsetUpdates.QueueAsync(_db, beatmap.SetId, cancellationToken).ConfigureAwait(false);

        if (_importPacks && beatmap.Details?.PackTags is { } packTags)
            await SyncPacksAsync(beatmap.SetId, packTags, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Puts set <paramref name="setId"/> in exactly the packs <paramref name="tags"/> (creating packs
    /// the website doesn't have yet; the osu! API only gives their tags, which then serve as name).
    /// </summary>
    public async Task SyncPacksAsync(int setId, IReadOnlyList<string> tags, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tags);

        var packs = await _db.BeatmapPacks.Where(p => tags.Contains(p.Tag)).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var tag in tags.Where(t => packs.All(p => p.Tag != t)))
        {
            var pack = new OsuWebBeatmapPack { Tag = tag, Name = OsuWebBeatmaps.PackName(tag), Date = DateTime.UtcNow };
            _db.BeatmapPacks.Add(pack);
            packs.Add(pack);
        }
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var set = (uint)setId;
        var wanted = packs.Select(p => (ushort)p.PackId).ToHashSet();
        var current = await _db.BeatmapPackItems.Where(i => i.BeatmapsetId == set).ToListAsync(cancellationToken).ConfigureAwait(false);
        _db.BeatmapPackItems.RemoveRange(current.Where(i => !wanted.Contains(i.PackId)));
        foreach (var packId in wanted.Where(id => current.All(i => i.PackId != id)))
            _db.BeatmapPackItems.Add(new OsuWebBeatmapPackItem { PackId = packId, BeatmapsetId = set });

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _db.ChangeTracker.Clear();
    }

    /// <summary>
    /// Mirrors every beatmap in <paramref name="beatmaps"/> that osu-web doesn't have yet (existing
    /// rows are left alone). Returns how many were added. Used at startup for maps played before
    /// the osu-web link existed.
    /// </summary>
    public async Task<int> BackfillAsync(IReadOnlyCollection<Beatmap> beatmaps, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(beatmaps);

        var existing = (await _db.Beatmaps.AsNoTracking().Select(b => b.BeatmapId)
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToHashSet();
        var missing = beatmaps
            .Where(b => b.Id is > 0 and <= OsuWebBeatmaps.MaxId && !existing.Contains((uint)b.Id))
            .DistinctBy(b => b.Id)
            .ToList();

        var added = 0;
        foreach (var batch in missing.Chunk(500))
        {
            foreach (var beatmap in batch)
            {
                if (Apply(beatmap, await LoadSetAsync(beatmap, cancellationToken).ConfigureAwait(false), existingMap: null))
                    added++;
            }
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            _db.ChangeTracker.Clear();
        }
        return added;
    }

    /// <summary>osu-web's <c>approved</c> for qualified.</summary>
    private const sbyte QualifiedApproved = 3;

    /// <summary>
    /// Sets a set's <c>approved</c> from its difficulties after they were changed one by one (staff
    /// status changes): the "best" status any difficulty has, in osu!'s order ranked, approved,
    /// loved, qualified, pending, WIP, graveyard. Gives it a ranked date when it gets one, and a
    /// queue date when it becomes qualified (the BN panel, <c>!map qualify</c>, Discord's
    /// <c>/qualify</c>), so osu-web's <c>modding:rank</c> ranks it after the qualified period like a
    /// set qualified by nominations; back to pending, WIP or graveyard, it leaves the queue.
    /// </summary>
    public async Task SyncSetStatusAsync(int setId, CancellationToken cancellationToken = default)
    {
        var set = await _db.Beatmapsets.FirstOrDefaultAsync(s => s.BeatmapsetId == (uint)setId, cancellationToken).ConfigureAwait(false);
        if (set is null)
            return;

        var statuses = await _db.Beatmaps.AsNoTracking()
            .Where(b => b.BeatmapsetId == (uint)setId)
            .Select(b => b.Approved)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (statuses.Count == 0)
            return;

        var best = OsuWebBeatmaps.SetStatusFor(statuses);
        if (best != set.Approved)
        {
            set.Approved = best;
            set.ApprovedDate = OsuWebBeatmaps.HasApprovedDate(best) ? set.ApprovedDate ?? DateTime.UtcNow : null;
        }
        // Pending, WIP or graveyard: out of the ranking queue (a staff-set qualified difficulty put
        // it there in Apply). Checked even when approved didn't change: Apply already wrote it.
        if (best <= 0)
            set.QueuedAt = null;
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _db.ChangeTracker.Clear();

        // Its difficulties changed even when the set's status stayed.
        await OsuWebBeatmapsetUpdates.QueueAsync(_db, setId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<OsuWebBeatmapset?> LoadSetAsync(Beatmap beatmap, CancellationToken cancellationToken)
    {
        var setId = (uint)beatmap.SetId;
        // Several maps of one set can be pending in the same batch: prefer the tracked instance.
        return _db.Beatmapsets.Local.FirstOrDefault(s => s.BeatmapsetId == setId)
            ?? await _db.Beatmapsets.FirstOrDefaultAsync(s => s.BeatmapsetId == setId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stages the set + map rows for <paramref name="beatmap"/>; false when it isn't mirrored.</summary>
    private bool Apply(Beatmap beatmap, OsuWebBeatmapset? set, OsuWebBeatmap? existingMap)
    {
        if (beatmap.Id is <= 0 or > OsuWebBeatmaps.MaxId || beatmap.SetId is <= 0 or > OsuWebBeatmaps.MaxId)
        {
            throw new ArgumentOutOfRangeException(
                nameof(beatmap),
                $"Beatmap {beatmap.Id} (set {beatmap.SetId}) is outside osu-web's id range 1-{OsuWebBeatmaps.MaxId}.");
        }

        if (OsuWebBeatmaps.ToApproved(beatmap) is not { } approved)
            return false;

        var now = DateTime.UtcNow;
        var lastUpdate = OsuWebBeatmaps.ToTimestamp(beatmap.LastUpdate, now);

        if (set is null)
        {
            set = new OsuWebBeatmapset { BeatmapsetId = (uint)beatmap.SetId, SubmitDate = lastUpdate };
            _db.Beatmapsets.Add(set);
        }
        if (!string.IsNullOrEmpty(beatmap.Artist) || string.IsNullOrEmpty(set.Artist))
            set.Artist = OsuWebBeatmaps.Truncate(beatmap.Artist);
        if (!string.IsNullOrEmpty(beatmap.Title) || string.IsNullOrEmpty(set.Title))
            set.Title = OsuWebBeatmaps.Truncate(beatmap.Title);
        if (!string.IsNullOrEmpty(beatmap.Creator) || string.IsNullOrEmpty(set.Creator))
            set.Creator = OsuWebBeatmaps.Truncate(beatmap.Creator);
        // A status staff set here (not osu!'s): qualified enters osu-web's ranking queue once, so
        // later writes (refreshes of a set with other difficulties still pending, or a set osu-web
        // qualified from nominations with its own queue date) keep the date; coming back from
        // ranked or loved, it queues again. SyncSetStatusAsync takes it out when the set leaves
        // qualified for pending. Sets osu! has qualified are left to osu!'s own status.
        if (beatmap.StatusFrozen && approved == QualifiedApproved && (set.QueuedAt is null || set.Approved is 1 or 2 or 4))
            set.QueuedAt = DateTime.UtcNow;
        set.Approved = approved;
        set.ApprovedDate = OsuWebBeatmaps.HasApprovedDate(approved) ? set.ApprovedDate ?? lastUpdate : null;
        if (lastUpdate > set.LastUpdate)
            set.LastUpdate = lastUpdate;
        // Official sets have a cover on ppy's asset server; custom ones only once one is uploaded.
        if (!beatmap.IsCustom)
            set.CoverUpdatedAt ??= set.LastUpdate;

        var map = existingMap;
        if (map is null)
        {
            map = new OsuWebBeatmap { BeatmapId = (uint)beatmap.Id };
            _db.Beatmaps.Add(map);
        }
        map.BeatmapsetId = (uint)beatmap.SetId;
        map.Checksum = beatmap.Md5;
        if (!string.IsNullOrEmpty(beatmap.Artist) || !string.IsNullOrEmpty(beatmap.Title))
            map.Filename = OsuWebBeatmaps.Truncate(TomYum.Domain.Services.OsuFileName.For(beatmap.Artist, beatmap.Title, beatmap.Creator, beatmap.Version), 150);
        map.Version = OsuWebBeatmaps.Truncate(beatmap.Version);
        map.TotalLength = (uint)Math.Max(0, beatmap.TotalLength);
        map.HitLength = map.TotalLength;
        map.Playmode = (byte)Math.Clamp(beatmap.Mode, 0, 3);
        map.Approved = approved;
        map.LastUpdate = lastUpdate;
        map.Difficultyrating = (float)beatmap.StarRating;
        map.MaxCombo = (uint)Math.Max(0, beatmap.MaxCombo);

        if (beatmap.Details is { } details)
            ApplyDetails(details, set, map);
        return true;
    }

    /// <summary>
    /// Copies the website-only metadata. Only values the API actually gave overwrite a column, so a
    /// later source with less data (the keyless mirror has no object counts) never blanks one.
    /// </summary>
    private static void ApplyDetails(BeatmapDetails details, OsuWebBeatmapset set, OsuWebBeatmap map)
    {
        map.DiffSize = Math.Max(0, details.CircleSize ?? map.DiffSize);
        map.DiffApproach = Math.Max(0, details.ApproachRate ?? map.DiffApproach);
        map.DiffOverall = Math.Max(0, details.OverallDifficulty ?? map.DiffOverall);
        map.DiffDrain = Math.Max(0, details.DrainRate ?? map.DiffDrain);
        map.Bpm = details.Bpm ?? map.Bpm;
        if (details.HitLength is { } hitLength)
            map.HitLength = (uint)Math.Max(0, hitLength);
        if (details is { CountCircles: { } circles, CountSliders: { } sliders, CountSpinners: { } spinners })
        {
            map.CountNormal = (uint)Math.Max(0, circles);
            map.CountSlider = (uint)Math.Max(0, sliders);
            map.CountSpinner = (uint)Math.Max(0, spinners);
            map.CountTotal = map.CountNormal + map.CountSlider + map.CountSpinner;
        }

        set.Bpm = details.Bpm ?? set.Bpm;
        if (details.Offset is { } offset && offset != 0 && set.Offset == 0)
            set.Offset = offset;
        set.GenreId = (ushort)Math.Clamp(details.GenreId ?? set.GenreId, 1, ushort.MaxValue);
        set.LanguageId = (ushort)Math.Clamp(details.LanguageId ?? set.LanguageId, 1, ushort.MaxValue);
        if (details.Source is { } source)
            set.Source = OsuWebBeatmaps.Truncate(source, 200);
        if (details.Tags is { } tags)
            set.Tags = OsuWebBeatmaps.Truncate(tags, 1000);
        set.Video = details.Video ?? set.Video;
        set.Nsfw = details.Nsfw ?? set.Nsfw;
        if (details.AiGenerated == true)
            set.AiGenerated = true;
        set.Storyboard = details.Storyboard ?? set.Storyboard;
        if (details.ApprovedDate is { } approvedDate && set.ApprovedDate is not null)
            set.ApprovedDate = OsuWebBeatmaps.ToTimestamp(approvedDate, set.ApprovedDate.Value);
    }
}

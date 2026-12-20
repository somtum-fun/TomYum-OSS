namespace TomYum.Persistence.OsuWeb;

/// <summary>A map's star rating in a ruleset with mods (the server's difficulty calculator).</summary>
public interface IStarRatings
{
    /// <summary>Whether <paramref name="mods"/> may change the map's star rating.</summary>
    bool AffectsStarRating(IReadOnlyList<string> mods) => mods.Any(OsuWebCommunity.StarRatingMods.Contains);

    /// <summary>The star rating, or null when it can't be worked out (the card keeps the map's own).</summary>
    Task<double?> GetAsync(int beatmapId, int ruleset, IReadOnlyList<string> mods, CancellationToken cancellationToken = default);
}

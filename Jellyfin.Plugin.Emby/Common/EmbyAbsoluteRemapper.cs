namespace Jellyfin.Plugin.Emby.Common;

/// <summary>
/// Safely reconciles Emby absolute episode numbering (e.g. S01E13..E25) against existing
/// contiguous split seasons (e.g. S01E01..E12, S02E01..E13) without misrouting episodes
/// when local seasons have gaps or missing intermediate seasons.
/// </summary>
public static class EmbyAbsoluteRemapper
{
    public static bool TryRemapAbsoluteEpisode(
        int seasonNum,
        int epNum,
        IReadOnlyCollection<(int Season, int Episode)> localVideos,
        out int mappedSeason,
        out int mappedEpisode)
    {
        mappedSeason = seasonNum;
        mappedEpisode = epNum;

        if (seasonNum != 1 || epNum <= 1 || localVideos.Count == 0)
        {
            return false;
        }

        var bySeason = localVideos
            .Where(v => v.Season >= 1 && v.Episode >= 1)
            .GroupBy(v => v.Season)
            .ToDictionary(g => g.Key, g => g.Select(v => v.Episode).Distinct().ToList());

        if (!bySeason.TryGetValue(1, out var s1Eps) || s1Eps.Count == 0)
        {
            return false;
        }

        if (!bySeason.Keys.Any(s => s >= 2))
        {
            return false;
        }

        var s1Max = s1Eps.Max();
        // Require Season 1 to be contiguous from 1..s1Max before inferring absolute offsets.
        if (epNum <= s1Max || s1Eps.Min() != 1 || s1Eps.Count != s1Max)
        {
            return false;
        }

        var remaining = epNum - s1Max;
        var nextSeason = 2;
        while (remaining > 0)
        {
            if (!bySeason.TryGetValue(nextSeason, out var nextEps) || nextEps.Count == 0)
            {
                // Intermediate season missing locally; never guess across a gap.
                return false;
            }

            var nextMax = nextEps.Max();
            if (nextEps.Min() != 1 || nextEps.Count != nextMax)
            {
                return false;
            }

            if (remaining <= nextMax)
            {
                mappedSeason = nextSeason;
                mappedEpisode = remaining;
                return true;
            }

            remaining -= nextMax;
            nextSeason++;
        }

        return false;
    }
}

using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Emby.Models;

namespace Jellyfin.Plugin.Emby.Common;

/// <summary>
/// Detects incomplete non-merged remote series folders (missing S01E01 or internal episode gaps)
/// so incremental syncs can backfill full episode lists, and flags doubled-year folder names.
/// </summary>
public static class SeriesGapBackfillHelper
{
    private static readonly Regex SeasonEpisodeRx = new(@"[sS](?<s>\d{1,2})[eE](?<e>\d{1,4})", RegexOptions.Compiled);
    private static readonly Regex DoubledYearRx = new(@"\((?<y>\d{4})\)\s+\(\k<y>\)", RegexOptions.Compiled);
    private static readonly HashSet<string> MediaExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".strm", ".mkv", ".mp4", ".avi", ".m4v", ".mov", ".wmv", ".ts", ".webm"
    };

    public static bool HasDoubledYear(string? pathOrName)
    {
        if (string.IsNullOrWhiteSpace(pathOrName)) return false;
        var name = Path.GetFileName(pathOrName.TrimEnd('/', '\\'));
        return DoubledYearRx.IsMatch(name);
    }

    public static bool HasMissingEpisodesOrGaps(string seriesDir, out int existingEpisodeCount)
    {
        existingEpisodeCount = 0;
        if (string.IsNullOrWhiteSpace(seriesDir) || !Directory.Exists(seriesDir)) return true;

        var bySeason = new Dictionary<int, HashSet<int>>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(seriesDir, "*.*", SearchOption.AllDirectories))
            {
                if (!MediaExts.Contains(Path.GetExtension(file))) continue;
                var m = SeasonEpisodeRx.Match(Path.GetFileName(file));
                if (!m.Success) continue;
                var s = int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture);
                var e = int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture);
                if (s < 1 || e < 1) continue;
                if (!bySeason.TryGetValue(s, out var eps)) bySeason[s] = eps = new HashSet<int>();
                eps.Add(e);
                existingEpisodeCount++;
            }
        }
        catch (IOException) { return false; }

        if (bySeason.Count == 0) return false;
        if (bySeason.TryGetValue(1, out var s1) && s1.Count > 0 && !s1.Contains(1)) return true;
        return bySeason.Values.Any(eps => eps.Count > 0 && (eps.Min() > 1 || (eps.Max() - eps.Min() + 1) > eps.Count));
    }

    public static List<string> GetSeriesIdsNeedingBackfill(
        Dictionary<string, (string Path, bool IsMerged, HashSet<(int, int)> LocalVideos)> seriesMap,
        Dictionary<string, List<EmbyItemDto>> episodesBySeriesId,
        int maxPerRun = 150)
    {
        var candidates = new List<(string SeriesId, int LocalCount)>();
        foreach (var (seriesId, info) in seriesMap)
        {
            if (string.IsNullOrWhiteSpace(seriesId) || info.IsMerged) continue;

            var dirExists = Directory.Exists(info.Path);
            if (dirExists && HasMissingEpisodesOrGaps(info.Path, out var localCount))
            {
                candidates.Add((seriesId, localCount));
                continue;
            }

            if (episodesBySeriesId.TryGetValue(seriesId, out var eps) && eps.Count > 0)
            {
                var hasOnlyHigh = eps.Any(e => (e.ParentIndexNumber ?? 1) == 1 && (e.IndexNumber ?? 1) > 1)
                    && !eps.Any(e => (e.ParentIndexNumber ?? 1) == 1 && (e.IndexNumber ?? 1) == 1);
                if (!dirExists && hasOnlyHigh) candidates.Add((seriesId, 0));
            }
        }

        return candidates
            .OrderBy(c => c.LocalCount)
            .ThenBy(c => c.SeriesId, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(1, maxPerRun))
            .Select(c => c.SeriesId)
            .ToList();
    }
}

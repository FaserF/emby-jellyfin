using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Emby.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Common;

/// <summary>
/// Prunes locally stored Emby/federated movie and series directories that violate
/// global exclusions, profile exclusions, MaxEpisodeCount, or MinReleaseYear rules.
/// Designed to run unconditionally even when the remote profile/server is offline.
/// </summary>
public static class EmbyLocalExclusionPruner
{
    private static readonly Regex DirYearRx = new(@"\((\d{4})\)", RegexOptions.Compiled);
    private static readonly Regex NfoStatusRx = new(@"<status>\s*(?:Continuing|Ongoing)\s*</status>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NfoYearRx = new(@"<year>\s*(\d{4})\s*</year>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NfoTitleRx = new(@"<title>\s*([^<]+?)\s*</title>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static int PruneLocalDirectories(
        string moviesDir,
        string tvDir,
        PluginConfiguration config,
        EmbyServerProfile? profile,
        ILogger? logger = null)
    {
        var removed = 0;
        var profileLabel = profile?.Name ?? "default";

        if (!string.IsNullOrWhiteSpace(moviesDir) && Directory.Exists(moviesDir))
        {
            foreach (var dir in Directory.GetDirectories(moviesDir))
            {
                var dirName = Path.GetFileName(dir);
                var (year, nfoTitle, _) = ExtractDirectoryMetadata(dir, isSeries: false);

                var excluded = MediaExclusionFilter.IsExcluded(dirName, config.ExcludedMovieTitles, config.ExcludeMakingOfAndBts, year)
                    || (!string.IsNullOrWhiteSpace(nfoTitle) && MediaExclusionFilter.IsExcluded(nfoTitle, config.ExcludedMovieTitles, config.ExcludeMakingOfAndBts, year));

                var belowMinYear = profile is { MinReleaseYear: > 0 } && !profile.MatchesYearFilter(year);

                if (excluded || belowMinYear)
                {
                    if (TryDeleteDirectory(dir, logger))
                    {
                        removed++;
                        logger?.LogInformation("Media Federation: Pruned movie '{Dir}' in '{Profile}' (excluded={Excluded}, belowMinYear={BelowMinYear}).", dirName, profileLabel, excluded, belowMinYear);
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(tvDir) && Directory.Exists(tvDir))
        {
            foreach (var dir in Directory.GetDirectories(tvDir))
            {
                var dirName = Path.GetFileName(dir);
                var (year, nfoTitle, isOngoing) = ExtractDirectoryMetadata(dir, isSeries: true);

                // Exclusions ALWAYS take precedence over Status == "Continuing" / "Ongoing".
                var policyExcluded = dirName.StartsWith("Unknown Series", StringComparison.OrdinalIgnoreCase)
                    || MediaExclusionFilter.IsExcluded(dirName, config.ExcludedSeriesTitles, config.ExcludeMakingOfAndBts, year)
                    || (!string.IsNullOrWhiteSpace(nfoTitle) && MediaExclusionFilter.IsExcluded(nfoTitle, config.ExcludedSeriesTitles, config.ExcludeMakingOfAndBts, year))
                    || (profile != null && (profile.IsSeriesTitleExcluded(dirName, year)
                        || (!string.IsNullOrWhiteSpace(nfoTitle) && profile.IsSeriesTitleExcluded(nfoTitle, year))));

                if (!policyExcluded && profile is { MaxEpisodeCount: > 0 })
                {
                    var strmCount = Directory.EnumerateFiles(dir, "*.strm", SearchOption.AllDirectories)
                        .Count(f => !string.Equals(Path.GetFileName(f), "trailer.strm", StringComparison.OrdinalIgnoreCase));
                    if (strmCount > profile.MaxEpisodeCount)
                    {
                        policyExcluded = true;
                    }
                }

                if (policyExcluded)
                {
                    if (TryDeleteDirectory(dir, logger))
                    {
                        removed++;
                        logger?.LogInformation("Media Federation: Pruned series '{Dir}' in '{Profile}' (excluded or > MaxEpisodeCount).", dirName, profileLabel);
                    }
                    continue;
                }

                if (profile is { MinReleaseYear: > 0 } && !isOngoing && !profile.MatchesYearFilter(year))
                {
                    if (TryDeleteDirectory(dir, logger))
                    {
                        removed++;
                        logger?.LogInformation("Media Federation: Pruned series '{Dir}' in '{Profile}' (below MinReleaseYear {MinYear}).", dirName, profileLabel, profile.MinReleaseYear);
                    }
                }
            }
        }

        return removed;
    }

    internal static (int? Year, string? NfoTitle, bool IsOngoing) ExtractDirectoryMetadata(string dir, bool isSeries)
    {
        var isOngoing = false;
        string? nfoTitle = null;
        var dirName = Path.GetFileName(dir);
        int? year = null;

        var m = DirYearRx.Match(dirName);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var parsedDirYear))
        {
            year = parsedDirYear;
        }

        try
        {
            var nfoPath = Path.Combine(dir, isSeries ? "tvshow.nfo" : "movie.nfo");
            if (!File.Exists(nfoPath))
            {
                nfoPath = Directory.EnumerateFiles(dir, "*.nfo", SearchOption.TopDirectoryOnly).FirstOrDefault() ?? string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(nfoPath) && File.Exists(nfoPath))
            {
                var xml = File.ReadAllText(nfoPath, Encoding.UTF8);
                if (isSeries && NfoStatusRx.IsMatch(xml))
                {
                    isOngoing = true;
                }

                var tm = NfoTitleRx.Match(xml);
                if (tm.Success)
                {
                    nfoTitle = WebUtility.HtmlDecode(tm.Groups[1].Value).Trim();
                }

                if (!year.HasValue)
                {
                    var ym = NfoYearRx.Match(xml);
                    if (ym.Success && int.TryParse(ym.Groups[1].Value, out var parsedNfoYear))
                    {
                        year = parsedNfoYear;
                    }
                }
            }
        }
        catch (IOException)
        {
            // Ignore transient NFO read errors
        }

        return (year, nfoTitle, isOngoing);
    }

    private static bool TryDeleteDirectory(string dir, ILogger? logger)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogDebug(ex, "Could not prune directory {Dir}", dir);
            return false;
        }
    }
}

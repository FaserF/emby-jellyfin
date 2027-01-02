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
    private static readonly Regex DirTmdbIdRx = new(@"\[tmdbid-(\d+)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NfoStatusRx = new(@"<status>\s*(?:Continuing|Ongoing)\s*</status>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NfoYearRx = new(@"<year>\s*(\d{4})\s*</year>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NfoTitleRx = new(@"<title>\s*([^<]+?)\s*</title>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NfoOriginalTitleRx = new(@"<originaltitle>\s*([^<]+?)\s*</originaltitle>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NfoTmdbIdRx = new(@"<(?:tmdbid|uniqueid[^>]+type=""tmdb""[^>]*)>\s*(\d+)\s*</", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NfoImdbIdRx = new(@"<imdbid>\s*(tt\d+)\s*</imdbid>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NfoTvdbIdRx = new(@"<tvdbid>\s*(\d+)\s*</tvdbid>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static int PruneLocalDirectories(
        string moviesDir,
        string tvDir,
        PluginConfiguration config,
        EmbyServerProfile? profile,
        ILogger? logger = null)
    {
        var removed = 0;
        var profileLabel = profile?.Name ?? "default";
        var excludedIds = ParseExcludedIds(config.ExcludedTmdbIds);

        if (!string.IsNullOrWhiteSpace(moviesDir) && Directory.Exists(moviesDir))
        {
            foreach (var dir in Directory.GetDirectories(moviesDir))
            {
                var dirName = Path.GetFileName(dir);
                var meta = ExtractDirectoryMetadata(dir, isSeries: false);

                var idExcluded = IsIdExcluded(excludedIds, meta.TmdbId, meta.ImdbId, meta.TvdbId);
                var excluded = idExcluded
                    || MediaExclusionFilter.IsExcluded(dirName, config.ExcludedMovieTitles, config.ExcludeMakingOfAndBts, meta.Year)
                    || (!string.IsNullOrWhiteSpace(meta.NfoTitle) && MediaExclusionFilter.IsExcluded(meta.NfoTitle, config.ExcludedMovieTitles, config.ExcludeMakingOfAndBts, meta.Year))
                    || (!string.IsNullOrWhiteSpace(meta.NfoOriginalTitle) && MediaExclusionFilter.IsExcluded(meta.NfoOriginalTitle, config.ExcludedMovieTitles, config.ExcludeMakingOfAndBts, meta.Year));

                var belowMinYear = profile is { MinReleaseYear: > 0 } && !profile.MatchesYearFilter(meta.Year, meta.TmdbId);

                if (excluded || belowMinYear)
                {
                    if (TryDeleteDirectory(dir, logger))
                    {
                        removed++;
                        logger?.LogInformation("Media Federation: Pruned movie '{Dir}' in '{Profile}' (excluded={Excluded}, idExcluded={IdExcluded}, belowMinYear={BelowMinYear}).", dirName, profileLabel, excluded, idExcluded, belowMinYear);
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(tvDir) && Directory.Exists(tvDir))
        {
            foreach (var dir in Directory.GetDirectories(tvDir))
            {
                var dirName = Path.GetFileName(dir);
                var meta = ExtractDirectoryMetadata(dir, isSeries: true);

                // Exclusions ALWAYS take precedence over Status == "Continuing" / "Ongoing".
                var idExcluded = IsIdExcluded(excludedIds, meta.TmdbId, meta.ImdbId, meta.TvdbId);
                var policyExcluded = idExcluded
                    || dirName.StartsWith("Unknown Series", StringComparison.OrdinalIgnoreCase)
                    || MediaExclusionFilter.IsExcluded(dirName, config.ExcludedSeriesTitles, config.ExcludeMakingOfAndBts, meta.Year)
                    || (!string.IsNullOrWhiteSpace(meta.NfoTitle) && MediaExclusionFilter.IsExcluded(meta.NfoTitle, config.ExcludedSeriesTitles, config.ExcludeMakingOfAndBts, meta.Year))
                    || (!string.IsNullOrWhiteSpace(meta.NfoOriginalTitle) && MediaExclusionFilter.IsExcluded(meta.NfoOriginalTitle, config.ExcludedSeriesTitles, config.ExcludeMakingOfAndBts, meta.Year))
                    || (profile != null && (profile.IsSeriesTitleExcluded(dirName, meta.Year)
                        || (!string.IsNullOrWhiteSpace(meta.NfoTitle) && profile.IsSeriesTitleExcluded(meta.NfoTitle, meta.Year))
                        || (!string.IsNullOrWhiteSpace(meta.NfoOriginalTitle) && profile.IsSeriesTitleExcluded(meta.NfoOriginalTitle, meta.Year))));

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

                if (profile is { MinReleaseYear: > 0 } && !meta.IsOngoing && !profile.MatchesYearFilter(meta.Year, meta.TmdbId))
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

    internal static (int? Year, string? NfoTitle, string? NfoOriginalTitle, bool IsOngoing, string? TmdbId, string? ImdbId, string? TvdbId) ExtractDirectoryMetadata(string dir, bool isSeries)
    {
        var isOngoing = false;
        string? nfoTitle = null;
        string? nfoOriginalTitle = null;
        string? tmdbId = null;
        string? imdbId = null;
        string? tvdbId = null;
        var dirName = Path.GetFileName(dir);
        int? year = null;

        var m = DirYearRx.Match(dirName);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var parsedDirYear))
        {
            year = parsedDirYear;
        }

        var tmDir = DirTmdbIdRx.Match(dirName);
        if (tmDir.Success)
        {
            tmdbId = tmDir.Groups[1].Value;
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

                var otm = NfoOriginalTitleRx.Match(xml);
                if (otm.Success)
                {
                    nfoOriginalTitle = WebUtility.HtmlDecode(otm.Groups[1].Value).Trim();
                }

                if (string.IsNullOrWhiteSpace(tmdbId))
                {
                    var tmdbM = NfoTmdbIdRx.Match(xml);
                    if (tmdbM.Success) tmdbId = tmdbM.Groups[1].Value.Trim();
                }

                var imdbM = NfoImdbIdRx.Match(xml);
                if (imdbM.Success) imdbId = imdbM.Groups[1].Value.Trim();

                var tvdbM = NfoTvdbIdRx.Match(xml);
                if (tvdbM.Success) tvdbId = tvdbM.Groups[1].Value.Trim();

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

        return (year, nfoTitle, nfoOriginalTitle, isOngoing, tmdbId, imdbId, tvdbId);
    }

    private static HashSet<string> ParseExcludedIds(string? raw)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return set;
        }

        foreach (var part in raw.Split([',', ';', ' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Length > 0)
            {
                set.Add(part);
            }
        }

        return set;
    }

    private static bool IsIdExcluded(HashSet<string> excludedIds, string? tmdbId, string? imdbId, string? tvdbId)
    {
        if (excludedIds.Count == 0)
        {
            return false;
        }

        return (!string.IsNullOrWhiteSpace(tmdbId) && excludedIds.Contains(tmdbId))
            || (!string.IsNullOrWhiteSpace(imdbId) && excludedIds.Contains(imdbId))
            || (!string.IsNullOrWhiteSpace(tvdbId) && excludedIds.Contains(tvdbId));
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

using System.Net;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Emby.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Common;

/// <summary>
/// Priority-aware cross-source deduplicator and partial-series merger across:
/// 1. Local real video files (highest priority, never deleted)
/// 2. Remote server profiles ordered by Priority (e.g. Primary Emby = 10, Blessed Media = 20)
/// 3. StreamHub (.strm) libraries (lowest priority, cleaned up when covered by higher-priority sources)
/// </summary>
public static class CrossSourceDeduplicator
{
    private static readonly Regex TmdbTagRegex = new(@"\[tmdbid-(\d+)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TvdbTagRegex = new(@"\[tvdbid-(\d+)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ImdbTagRegex = new(@"\[imdbid-(tt\d+)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SeasonEpRegex = new(@"S(\d{1,3})E(\d{1,4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BracketTagRegex = new(@"\s*\[[^\]]+\]", RegexOptions.Compiled);
    private static readonly Regex YearSuffixRegex = new(@"\s*\((\d{4})\)\s*$", RegexOptions.Compiled);
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".avi", ".mov", ".m4v", ".ts", ".webm", ".wmv"
    };

    public sealed record DedupSummary(int RemovedMovies, int RemovedEpisodes, int MergedEpisodes, int RemovedEmptyDirs);

    public sealed record SourceTier(string Name, int Priority, string MoviesDir, string TvDir, bool IsReadOnly);

    public static DedupSummary Run(
        PluginConfiguration config,
        IReadOnlyList<EmbyServerProfile> orderedProfiles,
        IReadOnlyList<string> localMovieRoots,
        IReadOnlyList<string> localTvRoots,
        ILogger? logger = null)
    {
        var tiers = BuildTiers(config, orderedProfiles, localMovieRoots, localTvRoots);
        if (tiers.Count == 0)
        {
            return new DedupSummary(0, 0, 0, 0);
        }

        var qualityLanguageFirst = !string.Equals(config.DedupPriorityMode, "ServerPriorityFirst", StringComparison.OrdinalIgnoreCase);
        var (removedMovies, removedMovieDirs) = DeduplicateMovies(tiers, qualityLanguageFirst, logger);
        var (removedEps, mergedEps, removedTvDirs) = DeduplicateAndMergeSeries(tiers, qualityLanguageFirst, logger);
        var summary = new DedupSummary(removedMovies, removedEps, mergedEps, removedMovieDirs + removedTvDirs);

        if (summary.RemovedMovies > 0 || summary.RemovedEpisodes > 0 || summary.MergedEpisodes > 0)
        {
            logger?.LogInformation(
                "CrossSourceDeduplicator: removed {Movies} duplicate movies, {Eps} duplicate episodes, merged {Merged} partial-series episodes, cleaned {Dirs} empty dirs.",
                summary.RemovedMovies, summary.RemovedEpisodes, summary.MergedEpisodes, summary.RemovedEmptyDirs);
        }

        return summary;
    }

    private static List<SourceTier> BuildTiers(
        PluginConfiguration config,
        IReadOnlyList<EmbyServerProfile> orderedProfiles,
        IReadOnlyList<string> localMovieRoots,
        IReadOnlyList<string> localTvRoots)
    {
        var tiers = new List<SourceTier>();
        var rootDir = !string.IsNullOrWhiteSpace(config.StrmLibraryPath) ? config.StrmLibraryPath.Trim() : "/data/emby";
        var streamHubRoot = !string.IsNullOrWhiteSpace(config.StreamHubRootPath) ? config.StreamHubRootPath.Trim() : "/data/animekai";

        // Tier 0: Local real video files (never deleted) — filter movie & tv roots independently
        var idx = 0;
        foreach (var mDir in localMovieRoots.Where(p => !string.IsNullOrWhiteSpace(p) && !IsStreamHubPath(p, streamHubRoot)))
        {
            tiers.Add(new SourceTier($"Local-Movies-{idx++}", 0, mDir, string.Empty, IsReadOnly: true));
        }

        idx = 0;
        foreach (var tDir in localTvRoots.Where(p => !string.IsNullOrWhiteSpace(p) && !IsStreamHubPath(p, streamHubRoot)))
        {
            tiers.Add(new SourceTier($"Local-Tv-{idx++}", 0, string.Empty, tDir, IsReadOnly: true));
        }

        // Tier 1..N: Ordered server profiles (lower Priority value = higher priority)
        foreach (var profile in orderedProfiles.Where(p => p.Enabled && p.EnableLibraryFederation))
        {
            var (mDir, tDir) = profile.GetStorageDirectories(rootDir);
            tiers.Add(new SourceTier(profile.Name, Math.Max(1, profile.Priority), mDir, tDir, IsReadOnly: false));
        }

        // Lowest Tier: StreamHub (.strm) — AnimeKai + Dexter/Streams
        if (!string.IsNullOrWhiteSpace(streamHubRoot))
        {
            tiers.Add(new SourceTier(
                "StreamHub",
                int.MaxValue,
                Path.Combine(streamHubRoot, "movies"),
                Path.Combine(streamHubRoot, "tv"),
                IsReadOnly: false));
        }

        var dexterRoot = "/data/streams/dexter";
        if (Directory.Exists(dexterRoot))
        {
            tiers.Add(new SourceTier(
                "StreamHub-Dexter",
                int.MaxValue,
                Path.Combine(dexterRoot, "movies"),
                Path.Combine(dexterRoot, "tv"),
                IsReadOnly: false));
        }

        return tiers.OrderBy(t => t.Priority).ToList();
    }

    private static bool IsStreamHubPath(string path, string streamHubRoot)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(streamHubRoot))
        {
            return false;
        }
        var normPath = path.Replace('\\', '/').TrimEnd('/');
        var normHub = streamHubRoot.Replace('\\', '/').TrimEnd('/');
        return normPath.StartsWith(normHub, StringComparison.OrdinalIgnoreCase);
    }

    private static (int RemovedMovies, int RemovedDirs) DeduplicateMovies(List<SourceTier> tiers, bool qualityLanguageFirst, ILogger? logger)
    {
        var seenMovies = new Dictionary<string, (string Dir, SourceTier Tier, int Score)>(StringComparer.OrdinalIgnoreCase);
        var removedMovies = 0;
        var removedDirs = 0;

        foreach (var tier in tiers)
        {
            if (string.IsNullOrWhiteSpace(tier.MoviesDir) || !Directory.Exists(tier.MoviesDir))
            {
                continue;
            }

            foreach (var dir in Directory.GetDirectories(tier.MoviesDir))
            {
                var hasStrm = Directory.EnumerateFiles(dir, "*.strm", SearchOption.TopDirectoryOnly).Any();
                var hasRealVideo = Directory.EnumerateFiles(dir, "*.*", SearchOption.TopDirectoryOnly)
                    .Any(f => VideoExtensions.Contains(Path.GetExtension(f)));

                if (!hasStrm && !hasRealVideo)
                {
                    continue;
                }

                var keys = ExtractIdentityKeys(dir, isMovie: true);
                var score = ScoreDirectoryNfo(dir);
                (string Dir, SourceTier Tier, int Score)? existing = null;
                foreach (var k in keys)
                {
                    if (seenMovies.TryGetValue(k, out var hit))
                    {
                        existing = hit;
                        break;
                    }
                }

                if (existing.HasValue)
                {
                    var canReplaceExisting = !existing.Value.Tier.IsReadOnly &&
                        Directory.Exists(existing.Value.Dir) &&
                        score > existing.Value.Score &&
                        (qualityLanguageFirst || existing.Value.Tier.Priority == tier.Priority);

                    if (canReplaceExisting)
                    {
                        try
                        {
                            Directory.Delete(existing.Value.Dir, recursive: true);
                            removedMovies++;
                            removedDirs++;
                            logger?.LogInformation("Dedup: replaced lower-quality/language movie '{OldDir}' ({OldTier}, score={OldScore}) with '{NewDir}' ({NewTier}, score={NewScore})",
                                Path.GetFileName(existing.Value.Dir), existing.Value.Tier.Name, existing.Value.Score, Path.GetFileName(dir), tier.Name, score);
                        }
                        catch (Exception ex)
                        {
                            logger?.LogDebug(ex, "Could not delete replaced movie dir {Dir}", existing.Value.Dir);
                        }
                    }
                    else if (!tier.IsReadOnly && hasStrm && !hasRealVideo)
                    {
                        try
                        {
                            Directory.Delete(dir, recursive: true);
                            removedMovies++;
                            removedDirs++;
                            logger?.LogInformation("Dedup: removed lower-priority movie '{Dir}' in {Tier}", Path.GetFileName(dir), tier.Name);
                        }
                        catch (Exception ex)
                        {
                            logger?.LogDebug(ex, "Could not delete duplicate movie dir {Dir}", dir);
                        }
                        continue;
                    }
                }

                foreach (var k in keys)
                {
                    seenMovies[k] = (dir, tier, score);
                }
            }
        }

        return (removedMovies, removedDirs);
    }

    public static int ScoreDirectoryNfo(string dirOrFile)
    {
        try
        {
            var nfoPath = Directory.Exists(dirOrFile)
                ? Directory.EnumerateFiles(dirOrFile, "*.nfo", SearchOption.TopDirectoryOnly).FirstOrDefault()
                : (File.Exists(Path.ChangeExtension(dirOrFile, ".nfo")) ? Path.ChangeExtension(dirOrFile, ".nfo") : null);

            if (string.IsNullOrWhiteSpace(nfoPath) || !File.Exists(nfoPath))
            {
                return 0;
            }

            var xml = File.ReadAllText(nfoPath);
            var hasDe = Regex.IsMatch(xml, @"<language>\s*(?:deu|ger|de)\s*</language>", RegexOptions.IgnoreCase);
            var hasEn = Regex.IsMatch(xml, @"<language>\s*(?:eng|en)\s*</language>", RegexOptions.IgnoreCase);
            var hasAnyLang = Regex.IsMatch(xml, @"<language>\s*[^<\s]+\s*</language>", RegexOptions.IgnoreCase);
            var langScore = (hasDe && hasEn) ? 400 : hasDe ? 300 : hasEn ? 200 : hasAnyLang ? 100 : 0;

            var resScore = 0;
            var heightMatch = Regex.Match(xml, @"<height>\s*(\d+)\s*</height>", RegexOptions.IgnoreCase);
            if (heightMatch.Success && int.TryParse(heightMatch.Groups[1].Value, out var h))
            {
                resScore = h >= 2100 ? 40 : h >= 1000 ? 30 : h >= 700 ? 20 : 10;
            }

            return langScore + resScore;
        }
        catch
        {
            return 0;
        }
    }

    private static (int RemovedEpisodes, int MergedEpisodes, int RemovedDirs) DeduplicateAndMergeSeries(
        List<SourceTier> tiers,
        bool qualityLanguageFirst,
        ILogger? logger)
    {
        var removedEps = 0;
        var mergedEps = 0;
        var removedDirs = 0;
        var candidates = new List<SeriesCandidate>();

        foreach (var tier in tiers)
        {
            if (string.IsNullOrWhiteSpace(tier.TvDir) || !Directory.Exists(tier.TvDir))
            {
                continue;
            }

            foreach (var dir in Directory.GetDirectories(tier.TvDir))
            {
                var dirName = Path.GetFileName(dir);
                var keys = ExtractIdentityKeys(dir, isMovie: false);
                if (keys.Count == 0)
                {
                    continue;
                }

                var episodes = IndexEpisodes(dir, tier.IsReadOnly);
                if (episodes.Count == 0)
                {
                    if (!tier.IsReadOnly && DeleteIfEmptySeriesDir(dir))
                    {
                        removedDirs++;
                        logger?.LogInformation("Dedup: removed empty 0-episode series '{Dir}' in {Tier}", dirName, tier.Name);
                    }
                    continue;
                }

                // Always remove redundant .strm files in the same folder when a real video OR multiple .strm files exist for the same SxxExx.
                if (!tier.IsReadOnly)
                {
                    removedEps += DeduplicateEpisodesWithinFolder(episodes, logger);
                }

                var hasRealVideos = tier.IsReadOnly || Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories)
                    .Any(f => VideoExtensions.Contains(Path.GetExtension(f)));
                var qualityScore = ScoreSeriesQuality(dir, episodes);
                var hasS01E01 = episodes.ContainsKey((1, 1));
                var hasRichNfo = HasRichTvShowNfo(dir);

                candidates.Add(new SeriesCandidate(
                    dir,
                    tier,
                    keys,
                    episodes,
                    hasRealVideos,
                    qualityScore,
                    hasS01E01,
                    hasRichNfo));
            }
        }

        if (candidates.Count == 0)
        {
            return (removedEps, mergedEps, removedDirs);
        }

        // Group same-tier and cross-tier series folders transitively by any shared identity key (tvdb/tmdb/imdb/title).
        var parent = Enumerable.Range(0, candidates.Count).ToArray();
        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }
        void Union(int a, int b)
        {
            var ra = Find(a);
            var rb = Find(b);
            if (ra != rb)
            {
                parent[rb] = ra;
            }
        }

        var keyOwner = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < candidates.Count; i++)
        {
            foreach (var k in candidates[i].Keys)
            {
                if (keyOwner.TryGetValue(k, out var existingIdx))
                {
                    Union(existingIdx, i);
                }
                else
                {
                    keyOwner[k] = i;
                }
            }
        }

        var groups = new Dictionary<int, List<SeriesCandidate>>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var root = Find(i);
            if (!groups.TryGetValue(root, out var list))
            {
                list = new List<SeriesCandidate>();
                groups[root] = list;
            }
            list.Add(candidates[i]);
        }

        foreach (var group in groups.Values)
        {
            if (group.Count < 2)
            {
                continue;
            }

            var ranked = RankSeriesCandidates(group, qualityLanguageFirst);
            var master = ranked[0];
            var masterEpisodes = master.Episodes.Keys.ToHashSet();

            foreach (var loser in ranked.Skip(1))
            {
                if (loser.Tier.IsReadOnly && loser.HasRealVideos)
                {
                    foreach (var epKey in loser.Episodes.Keys)
                    {
                        masterEpisodes.Add(epKey);
                    }
                    continue;
                }

                // Preserve tvshow.nfo if master is writable and lacks one.
                if (!master.Tier.IsReadOnly)
                {
                    var masterNfo = Path.Combine(master.Dir, "tvshow.nfo");
                    var loserNfo = Path.Combine(loser.Dir, "tvshow.nfo");
                    if (!File.Exists(masterNfo) && File.Exists(loserNfo))
                    {
                        try
                        {
                            File.Copy(loserNfo, masterNfo, overwrite: false);
                        }
                        catch (Exception ex)
                        {
                            logger?.LogDebug(ex, "Could not copy tvshow.nfo from {Src} to {Dest}", loserNfo, masterNfo);
                        }
                    }
                }

                foreach (var (epKey, epFiles) in loser.Episodes)
                {
                    var strmFiles = epFiles.Where(f => string.Equals(Path.GetExtension(f), ".strm", StringComparison.OrdinalIgnoreCase)).ToList();
                    if (strmFiles.Count == 0)
                    {
                        masterEpisodes.Add(epKey);
                        continue;
                    }

                    if (masterEpisodes.Contains(epKey))
                    {
                        foreach (var f in strmFiles)
                        {
                            DeleteStrmAndNfo(f, logger);
                            removedEps++;
                        }
                    }
                    else if (!master.Tier.IsReadOnly)
                    {
                        try
                        {
                            var targetSeasonDir = LocalLibraryMatcher.ResolveSeasonDirectory(master.Dir, epKey.Season);
                            Directory.CreateDirectory(targetSeasonDir);
                            foreach (var srcStrm in strmFiles)
                            {
                                var destStrm = Path.Combine(targetSeasonDir, Path.GetFileName(srcStrm));
                                if (!File.Exists(destStrm))
                                {
                                    File.Move(srcStrm, destStrm, overwrite: true);
                                    var srcNfo = Path.ChangeExtension(srcStrm, ".nfo");
                                    var destNfo = Path.ChangeExtension(destStrm, ".nfo");
                                    if (File.Exists(srcNfo) && !File.Exists(destNfo))
                                    {
                                        File.Move(srcNfo, destNfo, overwrite: true);
                                    }
                                    mergedEps++;
                                }
                                else
                                {
                                    DeleteStrmAndNfo(srcStrm, logger);
                                    removedEps++;
                                }
                            }
                            masterEpisodes.Add(epKey);
                        }
                        catch (Exception ex)
                        {
                            logger?.LogDebug(ex, "Could not merge missing episode into {SeriesDir}", master.Dir);
                        }
                    }
                }

                if (!loser.Tier.IsReadOnly && DeleteIfEmptySeriesDir(loser.Dir))
                {
                    removedDirs++;
                    logger?.LogInformation(
                        "Dedup: consolidated series '{LoserDir}' ({LoserTier}, eps={LoserEps}) into '{MasterDir}' ({MasterTier}, eps={MasterEps})",
                        Path.GetFileName(loser.Dir), loser.Tier.Name, loser.Episodes.Count,
                        Path.GetFileName(master.Dir), master.Tier.Name, master.Episodes.Count);
                }
            }
        }

        return (removedEps, mergedEps, removedDirs);
    }

    private static int DeduplicateEpisodesWithinFolder(
        Dictionary<(int Season, int Episode), List<string>> episodes,
        ILogger? logger)
    {
        var removed = 0;
        foreach (var epKey in episodes.Keys.ToList())
        {
            var files = episodes[epKey];
            var strmList = files.Where(f => string.Equals(Path.GetExtension(f), ".strm", StringComparison.OrdinalIgnoreCase)).ToList();
            var hasReal = files.Any(f => VideoExtensions.Contains(Path.GetExtension(f)));
            if (hasReal)
            {
                foreach (var strmFile in strmList)
                {
                    DeleteStrmAndNfo(strmFile, logger);
                    removed++;
                }
                episodes[epKey] = files.Where(f => VideoExtensions.Contains(Path.GetExtension(f))).ToList();
                continue;
            }

            if (strmList.Count > 1)
            {
                var ranked = strmList
                    .OrderByDescending(f => !f.Contains("[AnimeKai-Fill]", StringComparison.OrdinalIgnoreCase) && !f.Contains("[AnimeKai-EN-Dub]", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(ScoreDirectoryNfo)
                    .ThenByDescending(f => f.Contains("[EmbyEpisode-", StringComparison.OrdinalIgnoreCase))
                    .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                foreach (var dupStrm in ranked.Skip(1))
                {
                    DeleteStrmAndNfo(dupStrm, logger);
                    removed++;
                }
                episodes[epKey] = new List<string> { ranked[0] };
            }
        }
        return removed;
    }

    private static List<SeriesCandidate> RankSeriesCandidates(List<SeriesCandidate> group, bool qualityLanguageFirst)
    {
        if (qualityLanguageFirst)
        {
            return group
                .OrderByDescending(c => c.Tier.IsReadOnly && c.HasRealVideos)
                .ThenByDescending(c => c.QualityScore)
                .ThenBy(c => c.Tier.Priority)
                .ThenByDescending(c => c.Episodes.Count)
                .ThenByDescending(c => c.HasS01E01)
                .ThenByDescending(c => c.HasRichNfo)
                .ThenBy(c => c.Dir, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return group
            .OrderByDescending(c => c.Tier.IsReadOnly && c.HasRealVideos)
            .ThenBy(c => c.Tier.Priority)
            .ThenByDescending(c => c.Episodes.Count)
            .ThenByDescending(c => c.QualityScore)
            .ThenByDescending(c => c.HasS01E01)
            .ThenByDescending(c => c.HasRichNfo)
            .ThenBy(c => c.Dir, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int ScoreSeriesQuality(string dir, Dictionary<(int Season, int Episode), List<string>> episodes)
    {
        var best = ScoreDirectoryNfo(dir);
        if (best > 0)
        {
            return best;
        }

        var checkedCount = 0;
        foreach (var files in episodes.Values)
        {
            foreach (var f in files)
            {
                var s = ScoreDirectoryNfo(f);
                if (s > best)
                {
                    best = s;
                }
                checkedCount++;
                if (checkedCount >= 5)
                {
                    return best;
                }
            }
        }

        return best;
    }

    private static bool HasRichTvShowNfo(string dir)
    {
        try
        {
            var nfo = Path.Combine(dir, "tvshow.nfo");
            if (!File.Exists(nfo))
            {
                return false;
            }
            var xml = File.ReadAllText(nfo);
            return xml.Contains("<plot>", StringComparison.OrdinalIgnoreCase) ||
                   xml.Contains("<thumb", StringComparison.OrdinalIgnoreCase) ||
                   xml.Contains("<tmdbid>", StringComparison.OrdinalIgnoreCase) ||
                   xml.Contains("<tvdbid>", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static Dictionary<(int Season, int Episode), List<string>> IndexEpisodes(string seriesDir, bool includeRealVideos)
    {
        var map = new Dictionary<(int Season, int Episode), List<string>>();
        foreach (var file in Directory.EnumerateFiles(seriesDir, "*.*", SearchOption.AllDirectories))
        {
            var ext = Path.GetExtension(file);
            var isStrm = string.Equals(ext, ".strm", StringComparison.OrdinalIgnoreCase);
            var isReal = VideoExtensions.Contains(ext);
            if (!isStrm && !(includeRealVideos && isReal))
            {
                continue;
            }

            var match = SeasonEpRegex.Match(Path.GetFileNameWithoutExtension(file));
            if (!match.Success)
            {
                continue;
            }

            if (int.TryParse(match.Groups[1].Value, out var s) && int.TryParse(match.Groups[2].Value, out var e))
            {
                var key = (s, e);
                if (!map.TryGetValue(key, out var list))
                {
                    list = new List<string>();
                    map[key] = list;
                }
                list.Add(file);
            }
        }
        return map;
    }

    private static readonly Regex NfoTmdbRegex = new(@"<(?:tmdbid|uniqueid[^>]+type=""tmdb""[^>]*)>\s*(\d+)\s*</", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NfoTvdbRegex = new(@"<(?:tvdbid|uniqueid[^>]+type=""tvdb""[^>]*)>\s*(\d+)\s*</", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NfoImdbRegex = new(@"<(?:imdbid|imdb|uniqueid[^>]+type=""imdb""[^>]*)>\s*(tt\d+)\s*</", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NfoTitleRegex = new(@"<(?:title|originaltitle)>\s*([^<]+?)\s*</(?:title|originaltitle)>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string NormalizeDedupTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        // Decode HTML entities (e.g. &#39;) and collapse apostrophes so "Journey&#39;s" / "God's" matches "journeys" / "gods"
        var decoded = WebUtility.HtmlDecode(title);
        var collapsed = decoded.Replace("'", string.Empty).Replace("\u2019", string.Empty);
        return LocalLibraryMatcher.NormalizeTitle(collapsed);
    }

    private static void AddTitleKeys(HashSet<string> keys, string rawTitle, bool isMovie, string? year)
    {
        var withoutTags = BracketTagRegex.Replace(rawTitle, string.Empty).Trim();
        var yearMatch = YearSuffixRegex.Match(withoutTags);
        var effectiveYear = !string.IsNullOrWhiteSpace(year) ? year : (yearMatch.Success ? yearMatch.Groups[1].Value : null);
        var titleOnly = YearSuffixRegex.Replace(withoutTags, string.Empty).Trim();
        var normTitle = NormalizeDedupTitle(titleOnly);

        if (!string.IsNullOrWhiteSpace(normTitle))
        {
            if (isMovie && !string.IsNullOrWhiteSpace(effectiveYear))
            {
                keys.Add($"title:{normTitle}:{effectiveYear}");
            }
            keys.Add($"title:{normTitle}");
        }

        // Also emit prefix before trailing " - Subtitle" when title has multiple dash segments (e.g. "Konosuba - God's Blessing... - Legend of Crimson")
        var lastDash = titleOnly.LastIndexOf(" - ", StringComparison.Ordinal);
        if (lastDash > 10)
        {
            var prefix = NormalizeDedupTitle(titleOnly[..lastDash]);
            if (prefix.Length >= 10)
            {
                keys.Add($"title:{prefix}");
            }
        }
    }

    internal static List<string> ExtractIdentityKeys(string dirPathOrFolderName, bool isMovie)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var isExistingDir = Directory.Exists(dirPathOrFolderName);
        var folderName = isExistingDir ? Path.GetFileName(dirPathOrFolderName) : dirPathOrFolderName;

        var tmdb = TmdbTagRegex.Match(folderName);
        if (tmdb.Success) keys.Add($"tmdb:{tmdb.Groups[1].Value}");
        var tvdb = TvdbTagRegex.Match(folderName);
        if (tvdb.Success) keys.Add($"tvdb:{tvdb.Groups[1].Value}");
        var imdb = ImdbTagRegex.Match(folderName);
        if (imdb.Success) keys.Add($"imdb:{imdb.Groups[1].Value.ToLowerInvariant()}");

        var yearMatch = YearSuffixRegex.Match(BracketTagRegex.Replace(folderName, string.Empty).Trim());
        var year = yearMatch.Success ? yearMatch.Groups[1].Value : null;
        AddTitleKeys(keys, folderName, isMovie, year);

        if (isExistingDir)
        {
            try
            {
                var nfoFile = Path.Combine(dirPathOrFolderName, isMovie ? "movie.nfo" : "tvshow.nfo");
                if (!File.Exists(nfoFile))
                {
                    nfoFile = Directory.EnumerateFiles(dirPathOrFolderName, "*.nfo", SearchOption.TopDirectoryOnly).FirstOrDefault() ?? string.Empty;
                }

                if (!string.IsNullOrWhiteSpace(nfoFile) && File.Exists(nfoFile))
                {
                    var xml = File.ReadAllText(nfoFile);
                    var nTmdb = NfoTmdbRegex.Match(xml);
                    if (nTmdb.Success) keys.Add($"tmdb:{nTmdb.Groups[1].Value}");
                    var nTvdb = NfoTvdbRegex.Match(xml);
                    if (nTvdb.Success) keys.Add($"tvdb:{nTvdb.Groups[1].Value}");
                    var nImdb = NfoImdbRegex.Match(xml);
                    if (nImdb.Success) keys.Add($"imdb:{nImdb.Groups[1].Value.ToLowerInvariant()}");

                    foreach (Match tm in NfoTitleRegex.Matches(xml))
                    {
                        AddTitleKeys(keys, tm.Groups[1].Value, isMovie, year);
                    }
                }
            }
            catch
            {
                // Ignore transient NFO read errors
            }
        }

        return keys.ToList();
    }

    private static void DeleteStrmAndNfo(string strmPath, ILogger? logger)
    {
        try
        {
            if (File.Exists(strmPath)) File.Delete(strmPath);
            var nfo = Path.ChangeExtension(strmPath, ".nfo");
            if (File.Exists(nfo)) File.Delete(nfo);
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Could not delete duplicate strm {Path}", strmPath);
        }
    }

    private static bool DeleteIfEmptySeriesDir(string seriesDir)
    {
        if (!Directory.Exists(seriesDir)) return false;
        var hasMedia = Directory.EnumerateFiles(seriesDir, "*.*", SearchOption.AllDirectories)
            .Any(f => (string.Equals(Path.GetExtension(f), ".strm", StringComparison.OrdinalIgnoreCase) &&
                       !string.Equals(Path.GetFileName(f), "trailer.strm", StringComparison.OrdinalIgnoreCase)) ||
                      VideoExtensions.Contains(Path.GetExtension(f)));
        if (hasMedia) return false;

        try
        {
            Directory.Delete(seriesDir, recursive: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private sealed record SeriesCandidate(
        string Dir,
        SourceTier Tier,
        List<string> Keys,
        Dictionary<(int Season, int Episode), List<string>> Episodes,
        bool HasRealVideos,
        int QualityScore,
        bool HasS01E01,
        bool HasRichNfo);
}

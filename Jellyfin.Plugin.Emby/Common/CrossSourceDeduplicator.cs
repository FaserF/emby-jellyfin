using Jellyfin.Plugin.Emby.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Common;

/// <summary>
/// Priority-aware cross-source deduplicator and partial-series merger across:
/// 1. Local real video files (highest priority, never deleted)
/// 2. Remote server profiles ordered by Priority (e.g. Primary Emby = 10, Blessed Media = 20)
/// 3. StreamHub (.strm) libraries (lowest priority, cleaned up when covered by higher-priority sources)
/// </summary>
public static partial class CrossSourceDeduplicator
{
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

        if (summary.RemovedMovies > 0 || summary.RemovedEpisodes > 0 || summary.MergedEpisodes > 0 || summary.RemovedEmptyDirs > 0)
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
        var seenLocal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Tier 0: Local real video files (never deleted). Include /data/merged/{movies,tv} if present so symlinked roots never miss local MKVs.
        var idx = 0;
        foreach (var mDir in localMovieRoots.Where(p => !string.IsNullOrWhiteSpace(p) && !IsStreamHubPath(p, streamHubRoot)))
        {
            var norm = mDir.Trim().TrimEnd('/', '\\');
            if (seenLocal.Add($"m:{norm}"))
            {
                tiers.Add(new SourceTier($"Local-Movies-{idx++}", 0, mDir, string.Empty, IsReadOnly: true));
            }
        }

        idx = 0;
        foreach (var tDir in localTvRoots.Where(p => !string.IsNullOrWhiteSpace(p) && !IsStreamHubPath(p, streamHubRoot)))
        {
            var norm = tDir.Trim().TrimEnd('/', '\\');
            if (seenLocal.Add($"t:{norm}"))
            {
                tiers.Add(new SourceTier($"Local-Tv-{idx++}", 0, string.Empty, tDir, IsReadOnly: true));
            }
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
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normPath = path.Replace('\\', '/').TrimEnd('/');
        if (normPath.Contains("/streams/dexter", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(streamHubRoot))
        {
            return false;
        }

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
                        !string.Equals(existing.Value.Dir, dir, StringComparison.OrdinalIgnoreCase) &&
                        score > existing.Value.Score &&
                        (qualityLanguageFirst || existing.Value.Tier.Priority == tier.Priority);

                    if (canReplaceExisting)
                    {
                        try
                        {
                            Directory.Delete(existing.Value.Dir, recursive: true);
                            removedMovies++;
                            removedDirs++;
                            logger?.LogInformation(
                                "Dedup: replaced lower-quality/language movie '{OldDir}' ({OldTier}, score={OldScore}) with '{NewDir}' ({NewTier}, score={NewScore})",
                                Path.GetFileName(existing.Value.Dir), existing.Value.Tier.Name, existing.Value.Score, Path.GetFileName(dir), tier.Name, score);
                        }
                        catch (Exception ex)
                        {
                            logger?.LogDebug(ex, "Could not delete replaced movie dir {Dir}", existing.Value.Dir);
                        }
                    }
                    else if (!tier.IsReadOnly && hasStrm && !hasRealVideo && !string.Equals(existing.Value.Dir, dir, StringComparison.OrdinalIgnoreCase))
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

                if (!tier.IsReadOnly)
                {
                    removedEps += DeduplicateEpisodesWithinFolder(episodes, logger);
                }

                var hasRealVideos = tier.IsReadOnly || Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories)
                    .Any(f => VideoExtensions.Contains(Path.GetExtension(f)));
                candidates.Add(new SeriesCandidate(
                    dir,
                    tier,
                    keys,
                    episodes,
                    hasRealVideos,
                    ScoreSeriesQuality(dir, episodes),
                    episodes.ContainsKey((1, 1)),
                    HasRichTvShowNfo(dir)));
            }
        }

        if (candidates.Count == 0)
        {
            return (removedEps, mergedEps, removedDirs);
        }

        // Union-Find groups both same-profile duplicates and cross-profile duplicates transitively.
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
            if (ra != rb) parent[rb] = ra;
        }

        // Never union two series candidates that carry different explicit tvdb/tmdb/imdb IDs of the same provider type.
        bool HaveConflictingExternalIds(SeriesCandidate a, SeriesCandidate b)
        {
            foreach (var prefix in new[] { "tvdb:", "tmdb:", "imdb:" })
            {
                var aIds = a.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var bIds = b.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (aIds.Count > 0 && bIds.Count > 0 && !aIds.Overlaps(bIds))
                {
                    return true;
                }
            }
            return false;
        }

        var keyOwner = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < candidates.Count; i++)
        {
            foreach (var k in candidates[i].Keys)
            {
                if (keyOwner.TryGetValue(k, out var owners))
                {
                    foreach (var existingIdx in owners)
                    {
                        if (!HaveConflictingExternalIds(candidates[existingIdx], candidates[i]))
                        {
                            Union(existingIdx, i);
                        }
                    }
                    owners.Add(i);
                }
                else
                {
                    keyOwner[k] = new List<int> { i };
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
            if (group.Count < 2) continue;

            var ranked = RankSeriesCandidates(group, qualityLanguageFirst);
            var master = ranked[0];
            var masterEpisodes = master.Episodes.Keys.ToHashSet();

            foreach (var loser in ranked.Skip(1))
            {
                if (loser.Tier.IsReadOnly && loser.HasRealVideos)
                {
                    foreach (var epKey in loser.Episodes.Keys) masterEpisodes.Add(epKey);
                    continue;
                }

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

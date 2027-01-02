using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Jellyfin.Plugin.Emby.Services;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.ScheduledTasks;

public partial class SyncEmbyLibraryTask
{
    private static async Task<(int Changes, bool HadPartialFetch)> SyncMoviesAsync(
        EmbyApiClient client,
        PluginConfiguration config,
        ILogger logger,
        IProgress<double>? progress,
        CancellationToken cancellationToken,
        EmbyServerProfile? profile,
        EmbyTransferService? transferService,
        HashSet<string>? seenExternalIds,
        object? seenLock,
        string baseUrl,
        string token,
        string serverId,
        string? remoteBadge,
        string moviesDir,
        HashSet<string> ignored,
        DateTime? minDate,
        bool isFullDownload,
        bool shouldCrossProfileDedupe,
        List<LocalMediaInfo> localMoviesList)
    {
        var changes = 0;
        var hadPartialFetch = false;

        var movies = profile != null
            ? await client.GetItemsForProfileAsync(profile, "Movie", minDateLastSaved: minDate, cancellationToken: cancellationToken).ConfigureAwait(false)
            : await client.GetItemsAsync("Movie", minDateLastSaved: minDate, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (client.LastFetchWasPartial) hadPartialFetch = true;
        logger.LogInformation("Emby Federation: fetched {Count} movies (minDate: {MinDate})", movies.Count, minDate);
        if (config.ApiRequestDelayMs > 0)
        {
            await Task.Delay(config.ApiRequestDelayMs, cancellationToken).ConfigureAwait(false);
        }
        progress?.Report(30);

        var activeMovieDirs = new HashSet<string>(StringComparer.Ordinal);
        var repeatingMoviePlots = EmbyNfoFormatter.DetectRepeatingBoilerplateOverviews(movies, minOccurrences: 3);

        foreach (var m in movies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(m.Id)
                || IsIgnored(m, ignored)
                || MediaExclusionFilter.IsExcluded(m.Name, config.ExcludedMovieTitles, config.ExcludeMakingOfAndBts, m.ProductionYear ?? m.PremiereDate?.Year)
                || MediaExclusionFilter.IsExcluded(m.OriginalTitle, config.ExcludedMovieTitles, config.ExcludeMakingOfAndBts, m.ProductionYear ?? m.PremiereDate?.Year)
                || !m.IsPlayableRemoteItem()
                || (profile != null && !profile.MatchesYearFilter(m.ProductionYear ?? m.PremiereDate?.Year, m.ProviderIds != null && m.ProviderIds.TryGetValue("Tmdb", out var mtmdb) ? mtmdb : null)))
            {
                continue;
            }

            var matchedLocal = LocalLibraryMatcher.MatchLocalMovie(m, localMoviesList);
            var folderName = BuildMovieFolderName(m);
            var embyMovieDir = Path.Combine(moviesDir, folderName);

            if (matchedLocal != null)
            {
                if (Directory.Exists(embyMovieDir))
                {
                    try
                    {
                        Directory.Delete(embyMovieDir, recursive: true);
                        changes++;
                        logger.LogInformation("Pruned duplicate Emby movie directory {Path} (Prio 1 local copy exists at {LocalPath})", embyMovieDir, matchedLocal.Path);
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(ex, "Could not delete merged Emby movie dir {Path}", embyMovieDir);
                    }
                }
                continue;
            }

            activeMovieDirs.Add(folderName);
            var movieStem = Path.Combine(embyMovieDir, folderName);
            var movieStrm = $"{movieStem}.strm";
            if (shouldCrossProfileDedupe && !TryMarkExternalId(seenExternalIds!, "movie", m, seenLock))
            {
                continue;
            }

            if (isFullDownload && transferService != null && profile != null)
            {
                if (transferService.EnqueueSyncItem(profile, m, movieStem, movieStrm))
                {
                    changes++;
                }
            }
            else
            {
                var streamUrl = BuildStrmContent(config, baseUrl, token, m.Id, profile);
                if (WriteIfChanged(movieStrm, streamUrl, logger))
                {
                    changes++;
                }
            }

            var movieNfoContent = FormatMovieNfo(m, baseUrl, serverId, remoteBadge, repeatingMoviePlots, profile?.GetEffectiveServerType() ?? RemoteServerType.Auto);
            if (WriteIfChanged(Path.Combine(embyMovieDir, $"{folderName}.nfo"), movieNfoContent, logger))
            {
                changes++;
            }

            // Also emit canonical movie.nfo so Jellyfin always resolves <title> instead of raw [tmdbid-...]/[EmbyMovie-...] filenames.
            if (WriteIfChanged(Path.Combine(embyMovieDir, "movie.nfo"), movieNfoContent, logger))
            {
                changes++;
            }
        }

        if (minDate == null && activeMovieDirs.Count > 0)
        {
            var existingDirs = Directory.GetDirectories(moviesDir);
            if (existingDirs.Length > 20 && activeMovieDirs.Count < (existingDirs.Length / 2))
            {
                logger.LogWarning(
                    "Emby Federation: Movie prune aborted! Fetched {ActiveCount} but library has {ExistingCount} directories.",
                    activeMovieDirs.Count, existingDirs.Length);
            }
            else
            {
                foreach (var dir in existingDirs)
                {
                    var dName = Path.GetFileName(dir);
                    if (!activeMovieDirs.Contains(dName))
                    {
                        try
                        {
                            if ((config.AutoMode?.EnableFallbackReplacementOnDelete ?? true) && seenExternalIds != null)
                            {
                                foreach (var k in CrossSourceDeduplicator.ExtractIdentityKeys(dir, isMovie: true))
                                {
                                    var idx = k.IndexOf(':');
                                    if (idx > 0) seenExternalIds.Remove($"movie:{k[(idx + 1)..]}");
                                }
                            }
                            Directory.Delete(dir, recursive: true);
                            changes++;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            logger.LogDebug(ex, "Could not delete stale movie dir {Dir}", dir);
                        }
                    }
                }
            }
        }

        var colChanges = await EmbyBoxSetSyncService.SyncCollectionsAsync(
            client, baseUrl, token, movies, moviesDir, logger, cancellationToken).ConfigureAwait(false);
        changes += colChanges;

        return (changes, hadPartialFetch);
    }

    private static async Task<(int Changes, bool HadPartialFetch)> SyncSeriesAsync(
        EmbyApiClient client,
        PluginConfiguration config,
        ILogger logger,
        IProgress<double>? progress,
        CancellationToken cancellationToken,
        EmbyServerProfile? profile,
        EmbyTransferService? transferService,
        HashSet<string>? seenExternalIds,
        object? seenLock,
        string baseUrl,
        string token,
        string serverId,
        string? remoteBadge,
        string tvDir,
        HashSet<string> ignored,
        DateTime? minDate,
        bool isFullDownload,
        List<LocalMediaInfo> localSeriesList)
    {
        var changes = 0;
        var hadPartialFetch = false;

        var seriesList = profile != null
            ? await client.GetItemsForProfileAsync(profile, "Series", minDateLastSaved: minDate, cancellationToken: cancellationToken).ConfigureAwait(false)
            : await client.GetItemsAsync("Series", minDateLastSaved: minDate, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (config.ApiRequestDelayMs > 0)
        {
            await EmbyApiClient.DelayWithJitterAsync(config.ApiRequestDelayMs, cancellationToken).ConfigureAwait(false);
        }
        var episodes = profile != null
            ? await client.GetItemsForProfileAsync(profile, "Episode", minDateLastSaved: minDate, cancellationToken: cancellationToken).ConfigureAwait(false)
            : await client.GetItemsAsync("Episode", minDateLastSaved: minDate, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (config.ApiRequestDelayMs > 0)
        {
            await EmbyApiClient.DelayWithJitterAsync(config.ApiRequestDelayMs, cancellationToken).ConfigureAwait(false);
        }
        progress?.Report(80);

        if (client.LastFetchWasPartial) hadPartialFetch = true;
        var episodesBySeriesId = episodes
            .Where(ep => !string.IsNullOrWhiteSpace(ep.SeriesId) && ep.IsPlayableRemoteItem())
            .GroupBy(ep => ep.SeriesId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var repeatingEpisodePlots = EmbyNfoFormatter.DetectRepeatingBoilerplateOverviews(episodes, minOccurrences: 3);

        var seriesMap = new Dictionary<string, (string Path, bool IsMerged, HashSet<(int, int)> LocalVideos)>(StringComparer.OrdinalIgnoreCase);
        var activeSeriesDirs = new HashSet<string>(StringComparer.Ordinal);
        var skippedSeriesIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var seriesById = seriesList
            .Where(s => !string.IsNullOrWhiteSpace(s.Id))
            .GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var s in seriesList)
        {
            cancellationToken.ThrowIfCancellationRequested();
            episodesBySeriesId.TryGetValue(s.Id ?? string.Empty, out var sEpisodes);
            if (string.IsNullOrWhiteSpace(s.Id)
                || IsIgnored(s, ignored)
                || MediaExclusionFilter.IsExcluded(s.Name, config.ExcludedSeriesTitles, config.ExcludeMakingOfAndBts, s.ProductionYear)
                || MediaExclusionFilter.IsExcluded(s.OriginalTitle, config.ExcludedSeriesTitles, config.ExcludeMakingOfAndBts, s.ProductionYear)
                || !s.IsPlayableRemoteItem()
                || sEpisodes == null
                || sEpisodes.Count == 0
                || (profile != null && (!profile.MatchesSeriesPolicy(s, sEpisodes) || !profile.MatchesSeriesYearFilter(s, sEpisodes))))
            {
                if (!string.IsNullOrWhiteSpace(s.Id))
                {
                    skippedSeriesIds.Add(s.Id);
                }
                continue;
            }

            var matchedLocal = LocalLibraryMatcher.MatchLocalSeries(s, localSeriesList);
            await TmdbFallbackService.EnrichSeriesAndEpisodesAsync(
                client.HttpClient,
                s,
                sEpisodes,
                repeatingEpisodePlots,
                null,
                logger,
                cancellationToken).ConfigureAwait(false);
            if (matchedLocal != null)
            {
                var sDir = matchedLocal.Path;
                var localVideos = LocalLibraryMatcher.IndexLocalVideos(sDir);
                seriesMap[s.Id] = (sDir, true, localVideos);

                var embyDuplicateDir = Path.Combine(tvDir, BuildSeriesFolderName(s));
                if (Directory.Exists(embyDuplicateDir))
                {
                    try
                    {
                        Directory.Delete(embyDuplicateDir, recursive: true);
                        changes++;
                        logger.LogInformation("Deleted duplicate Emby series dir {Path} - merged into local {LocalPath}", embyDuplicateDir, sDir);
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(ex, "Could not delete old Emby dir {Path}", embyDuplicateDir);
                    }
                }

                try
                {
                    foreach (var existingFolder in Directory.GetDirectories(tvDir))
                    {
                        if (existingFolder.Contains($"[EmbySeries-{s.Id}]", StringComparison.OrdinalIgnoreCase))
                        {
                            Directory.Delete(existingFolder, recursive: true);
                            changes++;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "Could not clean lingering series folders in {TvDir}", tvDir);
                }

                var localNfo = Path.Combine(sDir, "tvshow.nfo");
                if (!File.Exists(localNfo) && WriteIfChanged(localNfo, FormatSeriesNfo(s, baseUrl, serverId, remoteBadge, profile?.GetEffectiveServerType() ?? RemoteServerType.Auto), logger))
                {
                    changes++;
                }
            }
            else
            {
                var folderName = BuildSeriesFolderName(s);
                activeSeriesDirs.Add(folderName);
                var sDir = Path.Combine(tvDir, folderName);
                seriesMap[s.Id] = (sDir, false, new HashSet<(int, int)>());

                if (WriteIfChanged(Path.Combine(sDir, "tvshow.nfo"), FormatSeriesNfo(s, baseUrl, serverId, remoteBadge, profile?.GetEffectiveServerType() ?? RemoteServerType.Auto), logger))
                {
                    changes++;
                }
            }
        }

        if (minDate.HasValue && seriesMap.Count > 0)
        {
            var backfillIds = SeriesGapBackfillHelper.GetSeriesIdsNeedingBackfill(seriesMap, episodesBySeriesId);
            if (backfillIds.Count > 0)
            {
                var knownEpIds = new HashSet<string>(episodes.Where(e => !string.IsNullOrWhiteSpace(e.Id)).Select(e => e.Id), StringComparer.OrdinalIgnoreCase);
                var addedCount = 0;
                foreach (var bfSid in backfillIds)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var fullEps = profile != null
                        ? await client.GetItemsForProfileAsync(profile, "Episode", parentId: bfSid, minDateLastSaved: null, cancellationToken: cancellationToken).ConfigureAwait(false)
                        : await client.GetItemsAsync("Episode", parentId: bfSid, minDateLastSaved: null, cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (client.LastFetchWasPartial) hadPartialFetch = true;
                    foreach (var fe in fullEps)
                    {
                        if (!string.IsNullOrWhiteSpace(fe.Id) && knownEpIds.Add(fe.Id))
                        {
                            episodes.Add(fe);
                            addedCount++;
                        }
                    }
                    if (config.ApiRequestDelayMs > 0)
                    {
                        await EmbyApiClient.DelayWithJitterAsync(config.ApiRequestDelayMs, cancellationToken).ConfigureAwait(false);
                    }
                }
                if (addedCount > 0)
                {
                    logger.LogInformation("Emby Federation: backfilled {Added} missing episodes across {Series} incomplete series.", addedCount, backfillIds.Count);
                }
            }
        }

        foreach (var ep in episodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(ep.Id) || !ep.IsPlayableRemoteItem())
            {
                continue;
            }

            var sid = ep.SeriesId ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(sid) && skippedSeriesIds.Contains(sid))
            {
                continue;
            }

            if (profile != null && !string.IsNullOrWhiteSpace(sid) && seriesById.TryGetValue(sid, out var parentSeries) && (!profile.MatchesSeriesPolicy(parentSeries, null) || !profile.MatchesSeriesYearFilter(parentSeries)))
            {
                continue;
            }

            if (!seriesMap.TryGetValue(sid, out var seriesInfo))
            {
                // Never synthesize "Unknown Series" fallback folders for excluded/filtered or orphan episodes.
                continue;
            }

            var sDir = seriesInfo.Path;
            var isMerged = seriesInfo.IsMerged;
            var localVideos = seriesInfo.LocalVideos;
            var seasonNum = ep.ParentIndexNumber ?? 1;
            var epNum = ep.IndexNumber ?? 1;

            if (isMerged && EmbyAbsoluteRemapper.TryRemapAbsoluteEpisode(seasonNum, epNum, localVideos, out var mappedSeason, out var mappedEpisode))
            {
                seasonNum = mappedSeason;
                epNum = mappedEpisode;
            }

            var seasonDir = LocalLibraryMatcher.ResolveSeasonDirectory(sDir, seasonNum);
            if (isMerged && localVideos.Contains((seasonNum, epNum)))
            {
                LocalLibraryMatcher.CleanupStaleStrm(seasonDir, seasonNum, epNum, logger);
                continue;
            }

            if (isMerged && LocalLibraryMatcher.HasExistingNonEmbyEpisodeFile(seasonDir, seasonNum, epNum))
            {
                continue;
            }

            var epNfo = FormatEpisodeNfo(ep, repeatingEpisodePlots, baseUrl);
            if (isMerged && LocalLibraryMatcher.TryGetExistingEpisodeStrm(seasonDir, seasonNum, epNum, ep.Id, out var existingStrmPath) && !string.IsNullOrWhiteSpace(existingStrmPath))
            {
                var qualityLanguageFirst = !string.Equals(config.DedupPriorityMode, "ServerPriorityFirst", StringComparison.OrdinalIgnoreCase);
                if (!qualityLanguageFirst)
                {
                    continue;
                }

                var incomingScore = CrossSourceDeduplicator.ScoreNfoXml(epNfo);
                var existingScore = CrossSourceDeduplicator.ScoreDirectoryNfo(existingStrmPath);
                if (incomingScore <= existingScore)
                {
                    continue;
                }

                CrossSourceDeduplicator.DeleteStrmAndNfo(existingStrmPath, logger);
                changes++;
                logger.LogInformation(
                    "Emby Federation: upgrading merged gap-fill episode S{Season:D2}E{Episode:D2} ({OldScore} -> {NewScore}) with '{EpId}'.",
                    seasonNum, epNum, existingScore, incomingScore, ep.Id);
            }

            var cleanedEpTitle = EmbyNfoFormatter.CleanEpisodeTitle(ep.Name);
            var safeEpTitle = SanitizeFileName(string.IsNullOrWhiteSpace(cleanedEpTitle) ? $"Episode {epNum}" : cleanedEpTitle);
            var epStem = Path.Combine(seasonDir, $"S{seasonNum:D2}E{epNum:D2} - {safeEpTitle} [EmbyEpisode-{ep.Id}]");
            var epStrm = $"{epStem}.strm";
            if (isFullDownload && transferService != null && profile != null)
            {
                if (transferService.EnqueueSyncItem(profile, ep, epStem, epStrm))
                {
                    changes++;
                }
            }
            else
            {
                var streamUrl = BuildStrmContent(config, baseUrl, token, ep.Id, profile);
                if (WriteIfChanged(epStrm, streamUrl, logger))
                {
                    changes++;
                }
            }

            if (WriteIfChanged($"{epStem}.nfo", epNfo, logger))
            {
                changes++;
            }
        }

        if (minDate == null && activeSeriesDirs.Count > 0)
        {
            var existingDirs = Directory.GetDirectories(tvDir);
            if (existingDirs.Length > 20 && activeSeriesDirs.Count < (existingDirs.Length / 2))
            {
                logger.LogWarning(
                    "Emby Federation: Series prune aborted! Fetched {ActiveCount} but library has {ExistingCount} directories.",
                    activeSeriesDirs.Count, existingDirs.Length);
            }
            else
            {
                foreach (var dir in existingDirs)
                {
                    var dName = Path.GetFileName(dir);
                    if (!activeSeriesDirs.Contains(dName))
                    {
                        try
                        {
                            if ((config.AutoMode?.EnableFallbackReplacementOnDelete ?? true) && seenExternalIds != null)
                            {
                                foreach (var k in CrossSourceDeduplicator.ExtractIdentityKeys(dir, isMovie: false))
                                {
                                    var idx = k.IndexOf(':');
                                    if (idx > 0) seenExternalIds.Remove($"series:{k[(idx + 1)..]}");
                                }
                            }
                            Directory.Delete(dir, recursive: true);
                            changes++;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            logger.LogDebug(ex, "Could not delete stale series dir {Dir}", dir);
                        }
                    }
                }
            }
        }

        return (changes, hadPartialFetch);
    }
}

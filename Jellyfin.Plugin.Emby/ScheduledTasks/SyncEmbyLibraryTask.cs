using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Common;
using FaserF.Jellyfin.Common.Concurrency;
using FaserF.Jellyfin.Common.IO;
using FaserF.Jellyfin.Common.Library;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Jellyfin.Plugin.Emby.Providers;
using Jellyfin.Plugin.Emby.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.ScheduledTasks;

public class SyncEmbyLibraryTask : IScheduledTask
{
    private static DateTimeOffset _lastSeerrAvailabilitySyncUtc = DateTimeOffset.MinValue;
    private static readonly SemaphoreSlim SyncLock = new(1, 1);
    private static readonly SemaphoreSlim SyncLock = new(1, 1);
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly IMediaStreamRepository _mediaStreamRepository;
    private readonly EmbyMediaSourceProvider _mediaSourceProvider;
    private readonly ILogger<SyncEmbyLibraryTask> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly EmbyMultiServerCoordinator? _coordinator;
    private readonly EmbyTransferService? _transferService;
    private readonly IDirectoryService? _directoryService;

    private static readonly Regex UnsafeFileChars = new(@"[<>:""/\\|?*\x00-\x1f]", RegexOptions.Compiled);

    public SyncEmbyLibraryTask(
        IHttpClientFactory httpClientFactory,
        ILibraryManager libraryManager,
        IMediaSourceManager mediaSourceManager,
        IMediaStreamRepository mediaStreamRepository,
        EmbyMediaSourceProvider mediaSourceProvider,
        ILogger<SyncEmbyLibraryTask> logger,
        ILoggerFactory loggerFactory,
        EmbyMultiServerCoordinator? coordinator = null,
        EmbyTransferService? transferService = null,
        IDirectoryService? directoryService = null)
    {
        _httpClientFactory = httpClientFactory;
        _libraryManager = libraryManager;
        _mediaSourceManager = mediaSourceManager;
        _mediaStreamRepository = mediaStreamRepository;
        _mediaSourceProvider = mediaSourceProvider;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _coordinator = coordinator;
        _transferService = transferService;
        _directoryService = directoryService;
    }

    public string Name => "Sync Federated Media Libraries to Jellyfin (.strm & .nfo)";
    public string Key => "SyncEmbyLibraryTask";
    public string Description => "Synchronizes Movies, Series, Seasons, and Episodes from configured Emby, Jellyfin, and Silo servers into lightweight .strm and .nfo pointers with priority-aware merging.";
    public string Category => "Media Federation";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
    [
        new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromMinutes(90).Ticks,
            MaxRuntimeTicks = TimeSpan.FromMinutes(30).Ticks
        }
    ];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!await SyncLock.WaitAsync(0, cancellationToken).ConfigureAwait(false)) { _logger.LogInformation("Emby Federation sync already running; skipping overlapping execution."); return; }
        try
        {
        if (!await SyncLock.WaitAsync(0, cancellationToken).ConfigureAwait(false)) { _logger.LogInformation("Emby Federation sync already running; skipping overlapping execution."); return; }
        try
        {
        progress.Report(5);
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!config.EnableLibraryFederation)
        {
            progress.Report(100);
            return;
        }

        using var client = new EmbyApiClient(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());
        var profiles = _coordinator?.GetOrderedProfiles() ?? Array.Empty<EmbyServerProfile>();
        var changes = 0;
        var changedProfiles = new System.Collections.Concurrent.ConcurrentBag<EmbyServerProfile>();
        if (profiles.Count > 0)
        {
            var seenExternalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var enabledProfiles = profiles.Where(p => p.EnableLibraryFederation).ToList();
            // Serialize shared seenExternalIds access via seenLock inside TryMarkExternalId
            var seenLock = new object();
            await BoundedParallel.ForEachAsync(enabledProfiles, maxConcurrency: 2, async (profile, ct) =>
            {
                if (!profile.IsOnline &&
                    profile.OfflineCleanupGraceDays > 0 &&
                    profile.LastOnlineUtc.HasValue &&
                    (DateTime.UtcNow - profile.LastOnlineUtc.Value).TotalDays >= profile.OfflineCleanupGraceDays)
                {
                    var removed = CleanupOfflineProfileStorage(config, profile, _logger);
                    if (removed > 0)
                    {
                        Interlocked.Add(ref changes, removed);
                        changedProfiles.Add(profile);
                    }
                    return;
                }

                var profileChanges = await PerformSyncAsync(client, config, _logger, progress, ct, isManual: false, libraryManager: _libraryManager, profile: profile, transferService: _transferService, seenExternalIds: seenExternalIds, seenLock: seenLock).ConfigureAwait(false);
                if (profile.IsOnline)
                {
                    profile.LastOnlineUtc = DateTime.UtcNow;
                }
                if (profileChanges > 0)
                {
                    Interlocked.Add(ref changes, profileChanges);
                    changedProfiles.Add(profile);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            changes = await PerformSyncAsync(client, config, _logger, progress, cancellationToken, isManual: false, libraryManager: _libraryManager, transferService: _transferService).ConfigureAwait(false);
        }

        if (config.EnableSmartCrossSourceDedup)
        {
            var localMovies = LocalLibraryMatcher.GetLocalLocations(_libraryManager, "movies", "/data/movies");
            var localSeries = LocalLibraryMatcher.GetLocalLocations(_libraryManager, "tvshows", "/data/tv");
            var dedup = CrossSourceDeduplicator.Run(config, profiles, localMovies, localSeries, _logger);
            changes += dedup.RemovedMovies + dedup.RemovedEpisodes + dedup.MergedEpisodes;
        }
        var streamUpdates = changes > 0
            ? await EmbyMediaStreamPersistence.BackfillMissingStreamsAsync(
                _libraryManager,
                _mediaSourceManager,
                _mediaStreamRepository,
                _mediaSourceProvider,
                _logger,
                cancellationToken).ConfigureAwait(false)
            : 0;
        changes += StripExpiredArtworkFromNfos(!string.IsNullOrWhiteSpace(config.StrmLibraryPath) ? config.StrmLibraryPath.Trim() : "/data/emby", _logger);
        if (changes > 0 || streamUpdates > 0)
        {
            var rootDir = !string.IsNullOrWhiteSpace(config.StrmLibraryPath) ? config.StrmLibraryPath.Trim() : "/data/emby";
            var changedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (profiles.Count > 0)
            {
                foreach (var p in changedProfiles)
                {
                    var (pm, pt) = p.GetStorageDirectories(rootDir);
                    changedRoots.Add(pm);
                    changedRoots.Add(pt);
                }
            }
            else
            {
                changedRoots.Add(Path.Combine(rootDir, "movies"));
                changedRoots.Add(Path.Combine(rootDir, "tv"));
            }

            if (changedRoots.Count > 0)
            {
                await QueueTargetedRefreshAsync(_libraryManager, _directoryService, _logger, changedRoots, cancellationToken).ConfigureAwait(false);
            }
            await TriggerSeerrScanAsync(client.HttpClient, config, _logger, cancellationToken).ConfigureAwait(false);
        }


        progress.Report(100);
        }
        finally
        {
            SyncLock.Release();
        }
    }_REPLACE

    public static async Task<int> PerformSyncAsync(
        EmbyApiClient client,
        PluginConfiguration config,
        ILogger logger,
        IProgress<double>? progress,
        CancellationToken cancellationToken,
        bool isManual = false,
        ILibraryManager? libraryManager = null,
        EmbyServerProfile? profile = null,
        EmbyTransferService? transferService = null,
        HashSet<string>? seenExternalIds = null,
        object? seenLock = null)
    {
        var rootDir = !string.IsNullOrWhiteSpace(config.StrmLibraryPath) ? config.StrmLibraryPath.Trim() : "/data/emby";
        var (preMoviesDir, preTvDir) = profile != null
            ? profile.GetStorageDirectories(rootDir)
            : (Path.Combine(rootDir, "movies"), Path.Combine(rootDir, "tv"));
        var hasEmptyTarget = (config.EnableSeriesFederation && (!Directory.Exists(preTvDir) || Directory.GetDirectories(preTvDir).Length == 0))
            || (config.EnableMoviesFederation && (!Directory.Exists(preMoviesDir) || Directory.GetDirectories(preMoviesDir).Length == 0));

        var lastSync = profile != null ? profile.LastSyncUtc : config.LastSyncUtc;
        if (!isManual && !hasEmptyTarget && config.EnableIncrementalSync && lastSync.HasValue)
        {
            var interval = TimeSpan.FromHours(config.SyncIntervalHours > 0 ? config.SyncIntervalHours : 24);
            if (DateTime.UtcNow - lastSync.Value < interval)
            {
                logger.LogInformation("Emby library sync skipped: last sync was at {LastSync} UTC (protection interval is {Hours}h).", lastSync.Value, config.SyncIntervalHours);
                return 0;
            }
        }

        if (profile != null && !await client.CheckServerHealthAsync(profile, cancellationToken).ConfigureAwait(false))
        {
            logger.LogWarning("Federation sync skipped for '{Server}': server is offline/unreachable ({Error}). Existing library entries preserved.", profile.Name, profile.LastError);
            Plugin.Instance?.SaveConfiguration();
            return 0;
        }

        var (baseUrl, token, _, serverId) = profile != null
            ? await client.EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false)
            : await client.EnsureAuthenticatedAsync(null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
        {
            if (profile == null && config.GetEffectiveServerProfiles().Count > 0)
            {
                logger.LogDebug("Legacy single-server Emby sync skipped because multi-server profiles are configured.");
            }
            else
            {
                logger.LogWarning("Emby library sync skipped: server URL or credentials are not configured.");
            }

            return 0;
        }

        var (moviesDir, tvDir) = (preMoviesDir, preTvDir);
        Directory.CreateDirectory(moviesDir);
        Directory.CreateDirectory(tvDir);
        var remoteBadge = profile?.GetEffectiveBadgeName();
        var shouldCrossProfileDedupe = seenExternalIds != null && (config.EnableSmartCrossSourceDedup || profile == null || profile.LibraryMode == ProfileLibraryMode.Shared);

        var ignored = LoadIgnoredIdentifiers(rootDir, config);
        var changes = 0;
        var hadPartialFetch = false;
        var minDate = !isManual && config.EnableIncrementalSync && !hasEmptyTarget ? lastSync : null;
        var isFullDownload = config.GetEffectiveSyncMode(profile) == EmbySyncMode.FullDownload;

        var localSeriesLocs = LocalLibraryMatcher.GetLocalLocations(libraryManager, "tvshows", "/data/tv");
        var localSeriesList = LocalLibraryMatcher.ScanLocalSeries(localSeriesLocs, logger);
        var localMovieLocs = LocalLibraryMatcher.GetLocalLocations(libraryManager, "movies", "/data/movies");
        var localMoviesList = LocalLibraryMatcher.ScanLocalMovies(localMovieLocs, logger);

        logger.LogInformation("Emby Federation: Found {LocalSeriesCount} local series across {LocCount} folders for smart merge.", localSeriesList.Count, localSeriesLocs.Count);

        if (config.EnableMoviesFederation)
        {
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
                if (string.IsNullOrWhiteSpace(m.Id) || IsIgnored(m, ignored) || MediaExclusionFilter.IsExcluded(m.Name, config.ExcludedMovieTitles, config.ExcludeMakingOfAndBts, m.ProductionYear) || !m.IsPlayableRemoteItem() || (profile != null && !profile.MatchesYearFilter(m.ProductionYear)))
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

                var movieNfoContent = FormatMovieNfo(m, baseUrl, serverId, remoteBadge, repeatingMoviePlots);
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
                            catch
                            {
                                // Ignore deletion errors
                            }
                        }
                    }
                }
            }

            var colChanges = await Jellyfin.Plugin.Emby.Services.EmbyBoxSetSyncService.SyncCollectionsAsync(
                client, baseUrl, token, movies, moviesDir, logger, cancellationToken).ConfigureAwait(false);
            changes += colChanges;
        }

        progress?.Report(55);

        if (config.EnableSeriesFederation)
        {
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
            var repeatingSeriesPlots = EmbyNfoFormatter.DetectRepeatingBoilerplateOverviews(seriesList, minOccurrences: 3);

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
                if (string.IsNullOrWhiteSpace(s.Id) || IsIgnored(s, ignored) || MediaExclusionFilter.IsExcluded(s.Name, config.ExcludedSeriesTitles, config.ExcludeMakingOfAndBts, s.ProductionYear) || !s.IsPlayableRemoteItem() || sEpisodes == null || sEpisodes.Count == 0 || (profile != null && (!profile.MatchesSeriesYearFilter(s, sEpisodes) || !profile.MatchesSeriesPolicy(s, sEpisodes))))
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

                    // Look for any other lingering folder for this series id in tvDir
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
                    catch
                    {
                        // ignore
                    }

                    var localNfo = Path.Combine(sDir, "tvshow.nfo");
                    if (!File.Exists(localNfo))
                    {
                        if (WriteIfChanged(localNfo, FormatSeriesNfo(s, baseUrl, serverId, remoteBadge), logger))
                        {
                            changes++;
                        }
                    }
                }
                else
                {
                    var folderName = BuildSeriesFolderName(s);
                    activeSeriesDirs.Add(folderName);
                    var sDir = Path.Combine(tvDir, folderName);
                    seriesMap[s.Id] = (sDir, false, new HashSet<(int, int)>());

                    if (WriteIfChanged(Path.Combine(sDir, "tvshow.nfo"), FormatSeriesNfo(s, baseUrl, serverId, remoteBadge), logger))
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
                            await EmbyApiClient.DelayWithJitterAsync(config.ApiRequestDelayMs, cancellationToken).ConfigureAwait(false);
                    }
                    if (addedCount > 0)
                        logger.LogInformation("Emby Federation: backfilled {Added} missing episodes across {Series} incomplete series.", addedCount, backfillIds.Count);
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

                if (profile != null && !string.IsNullOrWhiteSpace(sid) && seriesById.TryGetValue(sid, out var parentSeries) && !profile.MatchesSeriesYearFilter(parentSeries))
                {
                    continue;
                }
                string sDir;
                bool isMerged = false;
                HashSet<(int, int)> localVideos;

                if (seriesMap.TryGetValue(sid, out var seriesInfo))
                {
                    sDir = seriesInfo.Path;
                    isMerged = seriesInfo.IsMerged;
                    localVideos = seriesInfo.LocalVideos;
                }
                else
                {
                    // Never synthesize "Unknown Series" fallback folders for excluded/filtered or orphan episodes.
                    continue;
                }

                var seasonNum = ep.ParentIndexNumber ?? 1;
                var epNum = ep.IndexNumber ?? 1;

                // Reconcile Emby absolute numbering (e.g. S01E13..E25) against existing split seasons (e.g. S02E01..E13) in merged libraries.
                if (isMerged && seasonNum == 1 && localVideos.Count > 0)
                {
                    var s1Max = localVideos.Where(v => v.Item1 == 1).Select(v => v.Item2).DefaultIfEmpty(0).Max();
                    var hasSplitSeason = localVideos.Any(v => v.Item1 >= 2);
                    if (hasSplitSeason && s1Max > 0 && epNum > s1Max)
                    {
                        var remaining = epNum - s1Max;
                        var nextSeason = 2;
                        while (remaining > 0)
                        {
                            var nextMax = localVideos.Where(v => v.Item1 == nextSeason).Select(v => v.Item2).DefaultIfEmpty(0).Max();
                            if (nextMax <= 0)
                            {
                                seasonNum = nextSeason;
                                epNum = remaining;
                                break;
                            }

                            if (remaining <= nextMax)
                            {
                                seasonNum = nextSeason;
                                epNum = remaining;
                                break;
                            }

                            remaining -= nextMax;
                            nextSeason++;
                        }
                    }
                }

                var seasonDir = LocalLibraryMatcher.ResolveSeasonDirectory(sDir, seasonNum);

                if (isMerged && localVideos.Contains((seasonNum, epNum)))
                {
                    // Prio 1: Local video exists! Clean up any stale strm and skip
                    LocalLibraryMatcher.CleanupStaleStrm(seasonDir, seasonNum, epNum, logger);
                    continue;
                }

                if (isMerged && LocalLibraryMatcher.HasExistingNonEmbyEpisodeFile(seasonDir, seasonNum, epNum))
                {
                    continue;
                }

                // Prio 2: Emby stream pointer or full download
                var epStem = Path.Combine(seasonDir, $"S{seasonNum:D2}E{epNum:D2} - {SanitizeFileName(System.Text.RegularExpressions.Regex.Replace(ep.Name ?? string.Empty, @"^[sS]d{1,2}[eE]d{1,4}s*[-:]s*", string.Empty))} [EmbyEpisode-{ep.Id}]");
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

                if (WriteIfChanged($"{epStem}.nfo", FormatEpisodeNfo(ep, repeatingEpisodePlots), logger))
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
                            catch
                            {
                                // Ignore deletion errors
                            }
                        }
                    }
                }
            }
        }

        if (profile != null && (profile.MinReleaseYear > 0 || profile.MaxEpisodeCount > 0 || !string.IsNullOrWhiteSpace(profile.ExcludedSeriesTitles)))
        {
            changes += PruneItemsBelowMinReleaseYear(moviesDir, tvDir, profile, logger);
        }

        if (!hadPartialFetch)
        {
            if (profile != null)
            {
                profile.LastSyncUtc = DateTime.UtcNow;
                profile.LastSyncItemCount = changes;
            }
            config.LastSyncUtc = DateTime.UtcNow;
            config.LastSyncItemCount = changes;
        }
        else
        {
            logger.LogWarning("Emby Federation: skipping LastSyncUtc advance because one or more remote fetches were partial.");
        }
        Plugin.Instance?.SaveConfiguration();

        logger.LogInformation("Emby Federation sync completed with {Changes} file updates.", changes);
        return changes;
    }

    private static string BuildStrmContent(PluginConfiguration config, string baseUrl, string token, string embyItemId, EmbyServerProfile? profile = null)
    {
        // Always emit stable token-free plugin URLs. When UseDirectEmbyStreamUrls is enabled,
        // EmbyPluginController.StreamEmbyItem resolves the active token and returns HTTP 302.
        var pubUrl = config.GetPublicServerUrl();
        var profileQuery = profile != null && !string.IsNullOrWhiteSpace(profile.Id)
            ? $"?profileId={Uri.EscapeDataString(profile.Id)}"
            : string.Empty;
        return $"{pubUrl.TrimEnd('/')}/api/embyPlugin/stream/{Uri.EscapeDataString(embyItemId)}/stream.mkv{profileQuery}\n";
    }

    public static string BuildMovieFolderName(EmbyItemDto m)
    {
        var baseName = SanitizeFileName(EmbyNfoFormatter.CleanTitle(m.Name, m.ProductionYear));
        baseName = CrossSourceDeduplicator.StripTrailingYears(baseName, out var existingYear);
        var effectiveYear = m.ProductionYear?.ToString() ?? existingYear;
        var yearPart = !string.IsNullOrWhiteSpace(effectiveYear) ? $" ({effectiveYear})" : string.Empty;
        var tmdb = m.GetProviderId("Tmdb");
        var imdb = m.GetProviderId("Imdb");
        var idTag = !string.IsNullOrWhiteSpace(tmdb)
            ? $" [tmdbid-{tmdb}]"
            : !string.IsNullOrWhiteSpace(imdb)
                ? $" [imdbid-{imdb}]"
                : string.Empty;
        return $"{baseName}{yearPart}{idTag} [EmbyMovie-{m.Id}]";
    }

    public static string BuildSeriesFolderName(EmbyItemDto s)
    {
        var baseName = SanitizeFileName(EmbyNfoFormatter.CleanTitle(s.Name, s.ProductionYear));
        baseName = CrossSourceDeduplicator.StripTrailingYears(baseName, out var existingYear);
        var effectiveYear = s.ProductionYear?.ToString() ?? existingYear;
        var yearPart = !string.IsNullOrWhiteSpace(effectiveYear) ? $" ({effectiveYear})" : string.Empty;
        var tvdb = s.GetProviderId("Tvdb");
        var tmdb = s.GetProviderId("Tmdb");
        var idTag = !string.IsNullOrWhiteSpace(tvdb)
            ? $" [tvdbid-{tvdb}]"
            : !string.IsNullOrWhiteSpace(tmdb)
                ? $" [tmdbid-{tmdb}]"
                : string.Empty;
        return $"{baseName}{yearPart}{idTag} [EmbySeries-{s.Id}]";
    }

    public static string SanitizeFileName(string? name) => PathSanitizer.SanitizeFileName(name, maxLength: 140);

    public static bool WriteIfChanged(string path, string content, ILogger? logger = null)
        => StrmFileWriter.WriteIfChangedAsync(path, content, logger, CancellationToken.None).GetAwaiter().GetResult();

    private static int CleanupOfflineProfileStorage(PluginConfiguration config, EmbyServerProfile profile, ILogger logger)
    {
        var rootDir = !string.IsNullOrWhiteSpace(config.StrmLibraryPath) ? config.StrmLibraryPath.Trim() : "/data/emby";
        var (moviesDir, tvDir) = profile.GetStorageDirectories(rootDir);
        var removed = 0;

        foreach (var dir in new[] { moviesDir, tvDir })
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                continue;
            }

            foreach (var sub in Directory.GetDirectories(dir))
            {
                try
                {
                    Directory.Delete(sub, recursive: true);
                    removed++;
                }
                catch
                {
                    // Ignore transient lock
                }
            }
        }

        if (removed > 0)
        {
            profile.LastSyncUtc = null;
            Plugin.Instance?.SaveConfiguration();
            logger.LogWarning(
                "Offline grace period ({Days}d) exceeded for '{Profile}'; removed {Count} stale directories (will re-sync when back online).",
                profile.OfflineCleanupGraceDays, profile.Name, removed);
        }

        return removed;
    }

    public static string FormatMovieNfo(EmbyItemDto item, string baseUrl, string serverId, string? remoteBadgeName = null, IReadOnlySet<string>? repeatingBoilerplates = null) =>
        EmbyNfoFormatter.FormatMovieNfo(item, baseUrl, serverId, remoteBadgeName, repeatingBoilerplates);

    public static string FormatSeriesNfo(EmbyItemDto item, string baseUrl, string serverId, string? remoteBadgeName = null) =>
        EmbyNfoFormatter.FormatSeriesNfo(item, baseUrl, serverId, remoteBadgeName);

    public static string FormatEpisodeNfo(EmbyItemDto item, IReadOnlySet<string>? repeatingBoilerplates = null) =>
        EmbyNfoFormatter.FormatEpisodeNfo(item, repeatingBoilerplates);

    private static async Task TriggerSeerrScanAsync(HttpClient http, PluginConfiguration config, ILogger logger, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(config.SeerrUrl) || string.IsNullOrWhiteSpace(config.SeerrApiKey))
        {
            return;
        }

        try
        {
            var seerrBase = config.SeerrUrl.TrimEnd('/');
            var apiKey = config.SeerrApiKey.Trim();
            var enabledNewLibs = false;

            using (var syncLibsReq = new HttpRequestMessage(HttpMethod.Post, $"{seerrBase}/api/v1/settings/jellyfin/library/sync"))
            {
                syncLibsReq.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
                using var syncResp = await http.SendAsync(syncLibsReq, cancellationToken).ConfigureAwait(false);
                if (syncResp.IsSuccessStatusCode)
                {
                    var libsJson = await syncResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    using var doc = System.Text.Json.JsonDocument.Parse(libsJson);
                    var desiredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    {
                        !string.IsNullOrWhiteSpace(config.TargetMoviesLibraryName) ? config.TargetMoviesLibraryName : "Filme (Emby)",
                        !string.IsNullOrWhiteSpace(config.TargetSeriesLibraryName) ? config.TargetSeriesLibraryName : "Serien (Emby)",
                        "Filme",
                        "Serien",
                        "Dexter",
                        "AnimeKai"
                    };
                    foreach (var p in config.GetEffectiveServerProfiles().Where(p => p.EnableLibraryFederation && p.LibraryMode == ProfileLibraryMode.Dedicated))
                    {
                        desiredNames.Add(p.GetEffectiveMoviesLibraryName());
                        desiredNames.Add(p.GetEffectiveSeriesLibraryName());
                    }

                    if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        foreach (var lib in doc.RootElement.EnumerateArray())
                        {
                            var id = lib.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                            var name = lib.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                            var isEnabled = lib.TryGetProperty("enabled", out var enEl) && enEl.ValueKind == System.Text.Json.JsonValueKind.True;
                            if (!string.IsNullOrWhiteSpace(id) && !isEnabled && !string.IsNullOrWhiteSpace(name) && desiredNames.Contains(name))
                            {
                                using var enableReq = new HttpRequestMessage(HttpMethod.Put, $"{seerrBase}/api/v1/settings/jellyfin/library/{Uri.EscapeDataString(id)}")
                                {
                                    Content = new StringContent("{\"enabled\":true}", Encoding.UTF8, "application/json")
                                };
                                enableReq.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
                                using var enableResp = await http.SendAsync(enableReq, cancellationToken).ConfigureAwait(false);
                                if (enableResp.IsSuccessStatusCode)
                                {
                                    enabledNewLibs = true;
                                    logger.LogInformation("Enabled Jellyfin library '{Name}' in Seerr", name);
                                }
                            }
                        }
                    }
                }
            }

            var jobName = enabledNewLibs ? "jellyfin-full-scan" : "jellyfin-recently-added-scan";
            var url = $"{seerrBase}/api/v1/settings/jobs/{jobName}/run";
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Triggered Seerr {Job} (HTTP {Status})", jobName, (int)resp.StatusCode);

            if ((DateTimeOffset.UtcNow - _lastSeerrAvailabilitySyncUtc) >= TimeSpan.FromMinutes(15))
            {
                _lastSeerrAvailabilitySyncUtc = DateTimeOffset.UtcNow;
                using var availReq = new HttpRequestMessage(HttpMethod.Post, $"{seerrBase}/api/v1/settings/jobs/availability-sync/run");
                availReq.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
                using var availResp = await http.SendAsync(availReq, cancellationToken).ConfigureAwait(false);
                logger.LogInformation("Triggered Seerr availability-sync (HTTP {Status})", (int)availResp.StatusCode);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not trigger Seerr scan after Emby sync");
        }
    }

    private static HashSet<string> LoadIgnoredIdentifiers(string rootDir, PluginConfiguration config)
    {
        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(config.ExcludedTmdbIds))
        {
            foreach (var p in config.ExcludedTmdbIds.Split(new[] { ',', ';', ' ', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                ignored.Add(p.Trim());
            }
        }

        var ignoreFilePath = Path.Combine(rootDir, ".embyignore");
        if (File.Exists(ignoreFilePath))
        {
            try
            {
                foreach (var line in File.ReadAllLines(ignoreFilePath))
                {
                    var trimmed = line.Trim();
                    if (!string.IsNullOrWhiteSpace(trimmed) && !trimmed.StartsWith('#'))
                    {
                        ignored.Add(trimmed);
                    }
                }
            }
            catch
            {
                // Ignore read errors
            }
        }

        return ignored;
    }

    private static bool IsExcludedSeriesTitle(string? title, string? excludedCsv)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(excludedCsv))
        {
            return false;
        }

        var normTitle = LocalLibraryMatcher.NormalizeTitle(title);
        if (string.IsNullOrWhiteSpace(normTitle))
        {
            return false;
        }

        foreach (var raw in excludedCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var normEntry = LocalLibraryMatcher.NormalizeTitle(raw);
            if (!string.IsNullOrWhiteSpace(normEntry) &&
                (normTitle.Equals(normEntry, StringComparison.OrdinalIgnoreCase) ||
                 normTitle.Contains(normEntry, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsIgnored(EmbyItemDto item, HashSet<string> ignored)
    {
        if (ignored.Count == 0)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(item.Id) && ignored.Contains(item.Id))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(item.Name) && ignored.Contains(item.Name))
        {
            return true;
        }

        if (item.GetProviderId("Tmdb") is { } tmdb && ignored.Contains(tmdb))
        {
            return true;
        }

        if (item.GetProviderId("Imdb") is { } imdb && ignored.Contains(imdb))
        {
            return true;
        }

        if (item.GetProviderId("Tvdb") is { } tvdb && ignored.Contains(tvdb))
        {
            return true;
        }

        return false;
    }

    private static int PruneItemsBelowMinReleaseYear(string moviesDir, string tvDir, EmbyServerProfile profile, ILogger logger)
    {
        if (profile.MinReleaseYear <= 0 && profile.MaxEpisodeCount <= 0 && string.IsNullOrWhiteSpace(profile.ExcludedSeriesTitles))
        {
            return 0;
        }

        var removed = 0;
        var yearRegex = new Regex(@"\((\d{4})\)", RegexOptions.Compiled);

        if (profile.MinReleaseYear > 0 && Directory.Exists(moviesDir))
        {
            foreach (var dir in Directory.GetDirectories(moviesDir))
            {
                var year = ExtractDirectoryYear(dir, yearRegex, isSeries: false, out _);
                if (!profile.MatchesYearFilter(year))
                {
                    try
                    {
                        Directory.Delete(dir, recursive: true);
                        removed++;
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(ex, "Could not prune old movie dir {Dir}", dir);
                    }
                }
            }
        }

        if (Directory.Exists(tvDir))
        {
            foreach (var dir in Directory.GetDirectories(tvDir))
            {
                var dirName = Path.GetFileName(dir);
                var policyExcluded = dirName.StartsWith("Unknown Series", StringComparison.OrdinalIgnoreCase)
                                     || profile.IsSeriesTitleExcluded(dirName);
                if (!policyExcluded && profile.MaxEpisodeCount > 0)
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
                    try
                    {
                        Directory.Delete(dir, recursive: true);
                        removed++;
                        logger.LogInformation("Media Federation: Pruned series '{Dir}' in '{Profile}' (excluded or > MaxEpisodeCount {Max}).", dirName, profile.Name, profile.MaxEpisodeCount);
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(ex, "Could not prune policy-excluded series dir {Dir}", dir);
                    }
                    continue;
                }

                if (profile.MinReleaseYear > 0)
                {
                    var year = ExtractDirectoryYear(dir, yearRegex, isSeries: true, out var isOngoing);
                    if (!isOngoing && !profile.MatchesYearFilter(year))
                    {
                        try
                        {
                            Directory.Delete(dir, recursive: true);
                            removed++;
                        }
                        catch (Exception ex)
                        {
                            logger.LogDebug(ex, "Could not prune old series dir {Dir}", dir);
                        }
                    }
                }
            }
        }

        if (removed > 0)
        {
            logger.LogInformation("Media Federation: Pruned {Count} items older than MinReleaseYear {MinYear} in '{Profile}'.", removed, profile.MinReleaseYear, profile.Name);
        }

        return removed;
    }

    private static int? ExtractDirectoryYear(string dir, Regex yearRegex, bool isSeries, out bool isOngoing)
    {
        isOngoing = false;
        var dirName = Path.GetFileName(dir);
        int? year = null;
        var m = yearRegex.Match(dirName);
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
                var xml = File.ReadAllText(nfoPath);
                if (isSeries && Regex.IsMatch(xml, @"<status>\s*(?:Continuing|Ongoing)\s*</status>", RegexOptions.IgnoreCase))
                {
                    isOngoing = true;
                }

                if (!year.HasValue)
                {
                    var ym = Regex.Match(xml, @"<year>\s*(\d{4})\s*</year>", RegexOptions.IgnoreCase);
                    if (ym.Success && int.TryParse(ym.Groups[1].Value, out var parsedNfoYear))
                    {
                        year = parsedNfoYear;
                    }
                }
            }
        }
        catch (Exception)
        {
            // Ignore transient NFO read errors
        }

        return year;
    }

    internal static async Task QueueTargetedRefreshAsync(
        ILibraryManager? libraryManager,
        IDirectoryService? directoryService,
        ILogger logger,
        IEnumerable<string> targetPaths,
        CancellationToken cancellationToken = default)
    {
        if (libraryManager == null) return;
        if (libraryManager.IsScanRunning) { logger.LogInformation("Media Federation: Library scan already running; queueing follow-up ValidateMediaLibrary refresh."); try { await libraryManager.ValidateMediaLibrary(new Progress<double>(), cancellationToken).ConfigureAwait(false); } catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogDebug(ex, "Follow-up ValidateMediaLibrary refresh failed."); } return; }

        using var coordinator = new DebouncedRefreshCoordinator(libraryManager, libraryMonitor: null, directoryService, logger);
        coordinator.ReportChangedPaths(targetPaths);
        await coordinator.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static int StripExpiredArtworkFromNfos(string rootDir, ILogger? logger = null)
    {
        var scanRoot = Path.Combine(rootDir, "profiles");
        if (!Directory.Exists(scanRoot)) scanRoot = rootDir;
        if (!Directory.Exists(scanRoot)) return 0;

        var cleaned = 0;
        var thumbRx = new Regex(@"^\s*<thumb[^>]*>[^<]*(?:\?exp=|&amp;exp=|&exp=|&amp;sig=|&sig=)[^<]*</thumb>\s*\r?\n?", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);
        var emptyFanartRx = new Regex(@"\s*<fanart>\s*</fanart>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        IEnumerable<string> nfos;
        try { nfos = Directory.EnumerateFiles(scanRoot, "*.nfo", SearchOption.AllDirectories).ToList(); }
        catch (IOException) { return 0; }

        foreach (var nfo in nfos)
        {
            try
            {
                var content = File.ReadAllText(nfo);
                if (!content.Contains("exp=", StringComparison.OrdinalIgnoreCase) && !content.Contains("sig=", StringComparison.OrdinalIgnoreCase)) continue;
                var updated = emptyFanartRx.Replace(thumbRx.Replace(content, string.Empty), string.Empty);
                if (!string.Equals(content, updated, StringComparison.Ordinal))
                {
                    File.WriteAllText(nfo, updated, new UTF8Encoding(false));
                    cleaned++;
                }
            }
            catch (IOException ex) { logger?.LogDebug(ex, "Could not strip expired artwork from {Nfo}", nfo); }
        }

        if (cleaned > 0) logger?.LogInformation("Media Federation: Stripped expired signed artwork URLs from {Count} NFO file(s).", cleaned);
        return cleaned;
    }


    private static bool TryMarkExternalId(HashSet<string> seen, string prefix, EmbyItemDto item, object? seenLock = null)
    {
        var key = item.GetProviderId("Tmdb") ?? item.GetProviderId("Tvdb") ?? item.GetProviderId("Imdb");
        if (string.IsNullOrWhiteSpace(key))
        {
            return true;
        }

        var token = $"{prefix}:{key.Trim()}";
        if (seenLock == null)
        {
            return seen.Add(token);
        }

        lock (seenLock)
        {
            return seen.Add(token);
        }
    }
}

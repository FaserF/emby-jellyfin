using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Common;
using FaserF.Jellyfin.Common.Concurrency;
using FaserF.Jellyfin.Common.Library;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Providers;
using Jellyfin.Plugin.Emby.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.ScheduledTasks;

public partial class SyncEmbyLibraryTask : IScheduledTask
{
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
            TimeOfDayTicks = TimeSpan.FromMinutes(80).Ticks,
            MaxRuntimeTicks = TimeSpan.FromMinutes(30).Ticks
        }
    ];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!await SyncLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogInformation("Emby Federation sync already running; skipping overlapping execution.");
            return;
        }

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

                    var profileChanges = await PerformSyncAsync(
                        client,
                        config,
                        _logger,
                        progress,
                        ct,
                        isManual: false,
                        libraryManager: _libraryManager,
                        profile: profile,
                        transferService: _transferService,
                        seenExternalIds: seenExternalIds,
                        seenLock: seenLock).ConfigureAwait(false);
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

                // Also prune dead/disabled profiles past their offline grace period (including merged /data/tv & /data/movies).
                var allProfiles = _coordinator?.GetOrderedProfiles(includeDisabled: true) ?? Array.Empty<EmbyServerProfile>();
                foreach (var disabled in allProfiles.Where(p => !p.Enabled && p.OfflineCleanupGraceDays > 0))
                {
                    var refUtc = disabled.LastOnlineUtc ?? disabled.LastSyncUtc;
                    if (refUtc.HasValue && (DateTime.UtcNow - refUtc.Value).TotalDays >= disabled.OfflineCleanupGraceDays)
                    {
                        changes += CleanupOfflineProfileStorage(config, disabled, _logger);
                    }
                }

                var mergedRoots = new[] { "/data/tv", "/data/movies" }.Where(Directory.Exists).ToArray();
                changes += EmbyStreamHealthService.PruneDisabledProfileStrms(config, _logger, mergedRoots);
            }
            else
            {
                changes = await PerformSyncAsync(
                    client,
                    config,
                    _logger,
                    progress,
                    cancellationToken,
                    isManual: false,
                    libraryManager: _libraryManager,
                    transferService: _transferService).ConfigureAwait(false);
            }

            var allMovieRoots = LocalLibraryMatcher.GetLocalLocations(_libraryManager, "movies", "/data/movies").ToList();
            var allTvRoots = LocalLibraryMatcher.GetLocalLocations(_libraryManager, "tvshows", "/data/tv").ToList();
            var embyRootDir = !string.IsNullOrWhiteSpace(config.StrmLibraryPath) ? config.StrmLibraryPath.Trim() : "/data/emby";
            if (profiles.Count > 0)
            {
                foreach (var p in profiles.Where(p => p.Enabled && p.EnableLibraryFederation))
                {
                    var (pm, pt) = p.GetStorageDirectories(embyRootDir);
                    allMovieRoots.Add(pm);
                    allTvRoots.Add(pt);
                }
            }
            else
            {
                allMovieRoots.Add(Path.Combine(embyRootDir, "movies"));
                allTvRoots.Add(Path.Combine(embyRootDir, "tv"));
            }

            if (config.EnableSmartCrossSourceDedup)
            {
                var localMovies = LocalLibraryMatcher.GetLocalLocations(_libraryManager, "movies", "/data/movies");
                var localSeries = LocalLibraryMatcher.GetLocalLocations(_libraryManager, "tvshows", "/data/tv");
                var dedup = CrossSourceDeduplicator.Run(config, profiles, localMovies, localSeries, _logger);
                changes += dedup.RemovedMovies + dedup.RemovedEpisodes + dedup.MergedEpisodes;
            }

            var repair = EmbyLibraryRepairHelper.RepairAllLibraries(allTvRoots, allMovieRoots, _logger);
            changes += repair.RepairedNfos + repair.RemovedDuplicateStrms;

            var streamUpdates = changes > 0
                ? await EmbyMediaStreamPersistence.BackfillMissingStreamsAsync(
                    _libraryManager,
                    _mediaSourceManager,
                    _mediaStreamRepository,
                    _mediaSourceProvider,
                    _logger,
                    cancellationToken).ConfigureAwait(false)
                : 0;
            changes += StripExpiredArtworkFromNfos(embyRootDir, _logger);
            foreach (var extraRoot in allTvRoots.Concat(allMovieRoots).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!string.Equals(extraRoot, embyRootDir, StringComparison.OrdinalIgnoreCase))
                {
                    changes += StripExpiredArtworkFromNfos(extraRoot, _logger);
                }
            }

            if (changes > 0 || streamUpdates > 0)
            {
                var changedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (profiles.Count > 0)
                {
                    foreach (var p in changedProfiles)
                    {
                        var (pm, pt) = p.GetStorageDirectories(embyRootDir);
                        changedRoots.Add(pm);
                        changedRoots.Add(pt);
                    }
                }
                else
                {
                    changedRoots.Add(Path.Combine(embyRootDir, "movies"));
                    changedRoots.Add(Path.Combine(embyRootDir, "tv"));
                }

                if (repair.RepairedNfos > 0 || repair.RemovedDuplicateStrms > 0)
                {
                    foreach (var r in allMovieRoots.Concat(allTvRoots))
                    {
                        if (Directory.Exists(r))
                        {
                            changedRoots.Add(r);
                        }
                    }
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
    }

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
                var prunedDuringSkip = EmbyLocalExclusionPruner.PruneLocalDirectories(preMoviesDir, preTvDir, config, profile, logger);
                logger.LogInformation("Emby library sync skipped: last sync was at {LastSync} UTC (protection interval is {Hours}h; pruned {Pruned} excluded/policy items).", lastSync.Value, config.SyncIntervalHours, prunedDuringSkip);
                return prunedDuringSkip;
            }
        }

        if (profile != null && !await client.CheckServerHealthAsync(profile, cancellationToken).ConfigureAwait(false))
        {
            var prunedOffline = EmbyLocalExclusionPruner.PruneLocalDirectories(preMoviesDir, preTvDir, config, profile, logger);
            logger.LogWarning("Federation sync skipped for '{Server}': server is offline/unreachable ({Error}). Existing library entries preserved (pruned {Pruned} excluded/policy items).", profile.Name, profile.LastError, prunedOffline);
            Plugin.Instance?.SaveConfiguration();
            return prunedOffline;
        }

        var (baseUrl, token, _, serverId) = profile != null
            ? await client.EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false)
            : await client.EnsureAuthenticatedAsync(null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
        {
            var prunedUnauth = EmbyLocalExclusionPruner.PruneLocalDirectories(preMoviesDir, preTvDir, config, profile, logger);
            if (profile == null && config.GetEffectiveServerProfiles().Count > 0)
            {
                logger.LogDebug("Legacy single-server Emby sync skipped because multi-server profiles are configured.");
            }
            else
            {
                logger.LogWarning("Emby library sync skipped: server URL or credentials are not configured.");
            }

            return prunedUnauth;
        }

        var (moviesDir, tvDir) = (preMoviesDir, preTvDir);
        Directory.CreateDirectory(moviesDir);
        Directory.CreateDirectory(tvDir);
        var remoteBadge = profile?.GetEffectiveBadgeName();
        var isQualityFirstDedicated = config.EnableSmartCrossSourceDedup
            && profile != null
            && profile.LibraryMode == ProfileLibraryMode.Dedicated
            && !string.Equals(config.DedupPriorityMode, "ServerPriorityFirst", StringComparison.OrdinalIgnoreCase);
        var shouldCrossProfileDedupe = !isQualityFirstDedicated && seenExternalIds != null && (config.EnableSmartCrossSourceDedup || profile == null || profile.LibraryMode == ProfileLibraryMode.Shared);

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
            var (movieChanges, moviePartial) = await SyncMoviesAsync(
                client, config, logger, progress, cancellationToken,
                profile, transferService, seenExternalIds, seenLock,
                baseUrl, token, serverId, remoteBadge, moviesDir,
                ignored, minDate, isFullDownload, shouldCrossProfileDedupe, localMoviesList).ConfigureAwait(false);
            changes += movieChanges;
            hadPartialFetch |= moviePartial;
        }

        progress?.Report(55);

        if (config.EnableSeriesFederation)
        {
            var (seriesChanges, seriesPartial) = await SyncSeriesAsync(
                client, config, logger, progress, cancellationToken,
                profile, transferService, seenExternalIds, seenLock,
                baseUrl, token, serverId, remoteBadge, tvDir,
                ignored, minDate, isFullDownload, localSeriesList).ConfigureAwait(false);
            changes += seriesChanges;
            hadPartialFetch |= seriesPartial;
        }

        changes += EmbyLocalExclusionPruner.PruneLocalDirectories(moviesDir, tvDir, config, profile, logger);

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
}

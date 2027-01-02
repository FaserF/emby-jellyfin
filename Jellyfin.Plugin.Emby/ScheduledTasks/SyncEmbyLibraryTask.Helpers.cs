using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Emby.Common;
using FaserF.Jellyfin.Common.IO;
using FaserF.Jellyfin.Common.Library;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.ScheduledTasks;

public partial class SyncEmbyLibraryTask
{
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
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "Could not delete offline profile dir {Dir}", sub);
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

    public static string FormatMovieNfo(EmbyItemDto item, string baseUrl, string serverId, string? remoteBadgeName = null, IReadOnlySet<string>? repeatingBoilerplates = null, RemoteServerType serverType = RemoteServerType.Auto) =>
        EmbyNfoFormatter.FormatMovieNfo(item, baseUrl, serverId, remoteBadgeName, repeatingBoilerplates, serverType);

    public static string FormatSeriesNfo(EmbyItemDto item, string baseUrl, string serverId, string? remoteBadgeName = null, RemoteServerType serverType = RemoteServerType.Auto) =>
        EmbyNfoFormatter.FormatSeriesNfo(item, baseUrl, serverId, remoteBadgeName, serverType: serverType);

    public static string FormatEpisodeNfo(EmbyItemDto item, IReadOnlySet<string>? repeatingBoilerplates = null, string? baseUrl = null) =>
        EmbyNfoFormatter.FormatEpisodeNfo(item, repeatingBoilerplates, baseUrl);

    private static Task TriggerSeerrScanAsync(HttpClient http, PluginConfiguration config, ILogger logger, CancellationToken cancellationToken) =>
        SeerrClientHelper.TriggerLibrarySyncAndScanAsync(http, config, logger, cancellationToken);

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
                foreach (var line in File.ReadAllLines(ignoreFilePath, Encoding.UTF8))
                {
                    var trimmed = line.Trim();
                    if (!string.IsNullOrWhiteSpace(trimmed) && !trimmed.StartsWith('#'))
                    {
                        ignored.Add(trimmed);
                    }
                }
            }
            catch (IOException)
            {
                // Ignore read errors
            }
        }

        return ignored;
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

    internal static bool HasUnindexedLibraryFolders(ILibraryManager? libraryManager, IEnumerable<string> dirs)
    {
        if (libraryManager == null)
        {
            return false;
        }

        foreach (var raw in dirs)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var dir = raw.TrimEnd('/', '\\');
            if (!Directory.Exists(dir))
            {
                continue;
            }

            try
            {
                if (!Directory.EnumerateDirectories(dir).Any())
                {
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (libraryManager.FindByPath(dir, isFolder: true) == null &&
                libraryManager.FindByPath(raw, isFolder: true) == null)
            {
                return true;
            }
        }

        return false;
    }

    internal static async Task QueueTargetedRefreshAsync(
        ILibraryManager? libraryManager,
        IDirectoryService? directoryService,
        ILogger logger,
        IEnumerable<string> targetPaths,
        CancellationToken cancellationToken = default,
        ITaskManager? taskManager = null)
    {
        if (libraryManager == null) return;
        if (libraryManager.IsScanRunning)
        {
            logger.LogInformation("Media Federation: Library scan already running; deferring refresh to active/nightly scan.");
            return;
        }

        var targets = targetPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (targets.Count == 0)
        {
            return;
        }

        if (HasUnindexedLibraryFolders(libraryManager, targets))
        {
            var refreshWorker = taskManager?.ScheduledTasks.FirstOrDefault(
                t => string.Equals(t.ScheduledTask.Key, "RefreshLibrary", StringComparison.OrdinalIgnoreCase));
            if (refreshWorker != null && refreshWorker.State == TaskState.Idle)
            {
                logger.LogInformation(
                    "Media Federation: Detected unindexed non-empty library folder(s); triggering full Jellyfin library scan (RefreshLibrary).");
                var scanTask = taskManager!.Execute(refreshWorker, new TaskOptions());
                _ = scanTask.ContinueWith(
                    t => logger.LogWarning(t.Exception, "Media Federation: RefreshLibrary triggered for unindexed folders failed."),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
                return;
            }

            if (refreshWorker == null)
            {
                logger.LogInformation(
                    "Media Federation: Detected unindexed non-empty library folder(s); running ValidateMediaLibrary to register virtual folder children.");
                await libraryManager.ValidateMediaLibrary(new Progress<double>(), cancellationToken).ConfigureAwait(false);
                return;
            }

            logger.LogInformation("Media Federation: RefreshLibrary task is already {State}; skipping duplicate scan trigger.", refreshWorker.State);
            return;
        }

        using var coordinator = new DebouncedRefreshCoordinator(libraryManager, libraryMonitor: null, directoryService, logger);
        coordinator.ReportChangedPaths(targets);
        await coordinator.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static int StripExpiredArtworkFromNfos(string rootDir, ILogger? logger = null)
    {
        var scanRoot = Path.Combine(rootDir, "profiles");
        if (!Directory.Exists(scanRoot)) scanRoot = rootDir;
        if (!Directory.Exists(scanRoot)) return 0;

        var cleaned = 0;
        var thumbRx = new Regex(@"^\s*<thumb[^>]*>[^<]*(?:\?exp=|&amp;exp=|&exp=|&amp;sig=|&sig=|/Items/[^<]+/Images/)[^<]*</thumb>\s*\r?\n?", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);
        var emptyFanartRx = new Regex(@"\s*<fanart>\s*</fanart>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        IEnumerable<string> nfos;
        try { nfos = Directory.EnumerateFiles(scanRoot, "*.nfo", SearchOption.AllDirectories).ToList(); }
        catch (IOException) { return 0; }

        foreach (var nfo in nfos)
        {
            try
            {
                var content = File.ReadAllText(nfo, Encoding.UTF8);
                if (!content.Contains("exp=", StringComparison.OrdinalIgnoreCase) &&
                    !content.Contains("sig=", StringComparison.OrdinalIgnoreCase) &&
                    !content.Contains("/Images/", StringComparison.OrdinalIgnoreCase)) continue;
                var updated = emptyFanartRx.Replace(thumbRx.Replace(content, string.Empty), string.Empty);
                if (!string.Equals(content, updated, StringComparison.Ordinal))
                {
                    File.WriteAllText(nfo, updated, new UTF8Encoding(false));
                    cleaned++;
                }
            }
            catch (IOException ex) { logger?.LogDebug(ex, "Could not strip expired artwork from {Nfo}", nfo); }
        }

        if (cleaned > 0) logger?.LogInformation("Media Federation: Stripped expired or fragile remote artwork URLs from {Count} NFO file(s).", cleaned);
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

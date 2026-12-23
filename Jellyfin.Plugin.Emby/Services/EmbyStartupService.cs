using System.Text.Json;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Providers;
using Jellyfin.Plugin.Emby.ScheduledTasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Services;

/// <summary>
/// Universal Startup &amp; background service for Emby Federation:
/// 1. Bootstraps configuration from optional local seed JSON (/config/data/plugins/Emby/emby_seed.json) or environment variables (EMBY_PEER_URL, EMBY_PEER_USERNAME, EMBY_PEER_PASSWORD) without hardcoding any personal data in code.
/// 2. Injects &lt;script src="/api/embyPlugin/Script" defer&gt;&lt;/script&gt; into Jellyfin's index.html.
/// 3. Automatically attaches /data/emby/movies and /data/emby/tv to the configured Jellyfin libraries (or creates dedicated libraries) so Seerr &amp; Suggestarr mark all Emby items as AVAILABLE.
/// 4. Hooks ISessionManager.PlaybackStopped and IUserDataManager.UserDataSaved to sync watched status &amp; favorites back to Emby.
/// </summary>
public class EmbyStartupService : IHostedService
{
    private readonly IServerApplicationPaths _appPaths;
    private readonly ISessionManager _sessionManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<EmbyStartupService> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IDirectoryService? _directoryService;

    public EmbyStartupService(
        IServerApplicationPaths appPaths,
        ISessionManager sessionManager,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        IHttpClientFactory httpClientFactory,
        ILogger<EmbyStartupService> logger,
        ILoggerFactory loggerFactory,
        IDirectoryService? directoryService = null)
    {
        _appPaths = appPaths;
        _sessionManager = sessionManager;
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _directoryService = directoryService;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        TryBootstrapExternalConfiguration();
        TryInjectIndexHtmlScript();
        await EnsureEmbyLibrariesAsync().ConfigureAwait(false);

        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        _userDataManager.UserDataSaved += OnUserDataSaved;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        _userDataManager.UserDataSaved -= OnUserDataSaved;
        return Task.CompletedTask;
    }

    private void TryBootstrapExternalConfiguration()
    {
        try
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null)
            {
                return;
            }

            var modified = false;

            // 1. Optional Environment Variable Bootstrap (Zero hardcoded secrets)
            var envUrl = Environment.GetEnvironmentVariable("EMBY_PEER_URL");
            var envUser = Environment.GetEnvironmentVariable("EMBY_PEER_USERNAME");
            var envPass = Environment.GetEnvironmentVariable("EMBY_PEER_PASSWORD");
            var envApiKey = Environment.GetEnvironmentVariable("EMBY_PEER_API_KEY");
            var envSeerrKey = Environment.GetEnvironmentVariable("JELLYSEERR_API_KEY") ?? Environment.GetEnvironmentVariable("SEER_TOKEN");

            if (!string.IsNullOrWhiteSpace(envUrl) && string.IsNullOrWhiteSpace(config.EmbyServerUrl))
            {
                config.EmbyServerUrl = envUrl.Trim();
                modified = true;
            }

            if (!string.IsNullOrWhiteSpace(envUser) && string.IsNullOrWhiteSpace(config.EmbyUsername))
            {
                config.EmbyUsername = envUser.Trim();
                modified = true;
            }

            if (!string.IsNullOrWhiteSpace(envPass) && string.IsNullOrWhiteSpace(config.EmbyPassword))
            {
                config.EmbyPassword = envPass.Trim();
                modified = true;
            }

            if (!string.IsNullOrWhiteSpace(envApiKey) && string.IsNullOrWhiteSpace(config.EmbyApiKey))
            {
                config.EmbyApiKey = envApiKey.Trim();
                modified = true;
            }

            if (!string.IsNullOrWhiteSpace(envSeerrKey) && string.IsNullOrWhiteSpace(config.SeerrApiKey))
            {
                config.SeerrApiKey = envSeerrKey.Trim();
                modified = true;
            }

            // 2. Optional JSON seed file (/config/data/plugins/Emby/emby_seed.json or /config/plugins/Emby/emby_seed.json)
            var seedPaths = new[]
            {
                "/config/data/plugins/Emby/emby_seed.json",
                "/config/data/data/plugins/Emby/emby_seed.json",
                "/config/plugins/Emby/emby_seed.json"
            };

            foreach (var seedFile in seedPaths)
            {
                if (!File.Exists(seedFile))
                {
                    continue;
                }

                using var doc = JsonDocument.Parse(File.ReadAllText(seedFile));
                var root = doc.RootElement;

                if (root.TryGetProperty("embyServerUrl", out var uProp) && !string.IsNullOrWhiteSpace(uProp.GetString()) && string.IsNullOrWhiteSpace(config.EmbyServerUrl))
                {
                    config.EmbyServerUrl = uProp.GetString()!.Trim();
                    modified = true;
                }

                if (root.TryGetProperty("embyUsername", out var nProp) && !string.IsNullOrWhiteSpace(nProp.GetString()) && string.IsNullOrWhiteSpace(config.EmbyUsername))
                {
                    config.EmbyUsername = nProp.GetString()!.Trim();
                    modified = true;
                }

                if (root.TryGetProperty("embyPassword", out var pProp) && !string.IsNullOrWhiteSpace(pProp.GetString()) && string.IsNullOrWhiteSpace(config.EmbyPassword))
                {
                    config.EmbyPassword = pProp.GetString()!;
                    modified = true;
                }

                if (root.TryGetProperty("embyApiKey", out var kProp) && !string.IsNullOrWhiteSpace(kProp.GetString()) && string.IsNullOrWhiteSpace(config.EmbyApiKey))
                {
                    config.EmbyApiKey = kProp.GetString()!.Trim();
                    modified = true;
                }

                if (root.TryGetProperty("embyUserId", out var uidProp) && !string.IsNullOrWhiteSpace(uidProp.GetString()) && string.IsNullOrWhiteSpace(config.EmbyUserId))
                {
                    config.EmbyUserId = uidProp.GetString()!.Trim();
                    modified = true;
                }

                if (root.TryGetProperty("seerrApiKey", out var skProp) && !string.IsNullOrWhiteSpace(skProp.GetString()) && string.IsNullOrWhiteSpace(config.SeerrApiKey))
                {
                    config.SeerrApiKey = skProp.GetString()!.Trim();
                    modified = true;
                }

                if (root.TryGetProperty("sonarrApiKey", out var snProp) && !string.IsNullOrWhiteSpace(snProp.GetString()) && string.IsNullOrWhiteSpace(config.SonarrApiKey))
                {
                    config.SonarrApiKey = snProp.GetString()!.Trim();
                    modified = true;
                }

                if (root.TryGetProperty("radarrApiKey", out var rdProp) && !string.IsNullOrWhiteSpace(rdProp.GetString()) && string.IsNullOrWhiteSpace(config.RadarrApiKey))
                {
                    config.RadarrApiKey = rdProp.GetString()!.Trim();
                    modified = true;
                }

                break;
            }

            if (modified)
            {
                Plugin.Instance?.SaveConfiguration();
                _logger.LogInformation("Bootstrapped Emby Federation configuration for server {Server}", config.EmbyServerUrl);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not bootstrap Emby seed configuration");
        }
    }

    private void TryInjectIndexHtmlScript()
    {
        try
        {
            var webPath = _appPaths.WebPath;
            if (string.IsNullOrWhiteSpace(webPath))
            {
                return;
            }

            var indexFile = Path.Combine(webPath, "index.html");
            if (!File.Exists(indexFile))
            {
                return;
            }

            const string scriptTag = "<script src=\"/api/embyPlugin/Script\" defer></script>";
            FaserF.Jellyfin.Common.Web.WebIndexInjector.EnsureInjected(indexFile, "/api/embyPlugin/Script", scriptTag, _logger);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not inject Emby script into index.html");
        }
    }

    public async Task EnsureEmbyLibrariesAsync()
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!config.EnableLibraryFederation || string.IsNullOrWhiteSpace(config.StrmLibraryPath))
        {
            return;
        }

        try
        {
            var rootDir = config.StrmLibraryPath.Trim();
            var moviesDir = Path.Combine(rootDir, "movies");
            var tvDir = Path.Combine(rootDir, "tv");
            Directory.CreateDirectory(moviesDir);
            Directory.CreateDirectory(tvDir);

            var vfs = _libraryManager.GetVirtualFolders();

            if (config.AttachToExistingLibraries)
            {
                var moviesLibName = !string.IsNullOrWhiteSpace(config.TargetMoviesLibraryName) ? config.TargetMoviesLibraryName : "Filme";
                var seriesLibName = !string.IsNullOrWhiteSpace(config.TargetSeriesLibraryName) ? config.TargetSeriesLibraryName : "Serien";

                var moviesVf = vfs.FirstOrDefault(v => string.Equals(v.Name, moviesLibName, StringComparison.OrdinalIgnoreCase))
                               ?? vfs.FirstOrDefault(v => v.CollectionType == CollectionTypeOptions.movies || string.Equals(v.CollectionType?.ToString(), "movies", StringComparison.OrdinalIgnoreCase));

                if (moviesVf != null && config.EnableMoviesFederation && (moviesVf.Locations == null || !moviesVf.Locations.Contains(moviesDir)))
                {
                    _libraryManager.AddMediaPath(moviesVf.Name, new MediaPathInfo { Path = moviesDir });
                    _logger.LogInformation("Attached Emby movies path {Path} to Jellyfin library '{Library}'", moviesDir, moviesVf.Name);
                }

                var seriesVf = vfs.FirstOrDefault(v => string.Equals(v.Name, seriesLibName, StringComparison.OrdinalIgnoreCase))
                               ?? vfs.FirstOrDefault(v => v.CollectionType == CollectionTypeOptions.tvshows || string.Equals(v.CollectionType?.ToString(), "tvshows", StringComparison.OrdinalIgnoreCase));

                if (seriesVf != null && config.EnableSeriesFederation && (seriesVf.Locations == null || !seriesVf.Locations.Contains(tvDir)))
                {
                    _libraryManager.AddMediaPath(seriesVf.Name, new MediaPathInfo { Path = tvDir });
                    _logger.LogInformation("Attached Emby series path {Path} to Jellyfin library '{Library}'", tvDir, seriesVf.Name);
                }
            }

            var dedicatedProfiles = config.GetEffectiveServerProfiles()
                .Where(p => p.EnableLibraryFederation && p.LibraryMode == ProfileLibraryMode.Dedicated)
                .ToList();
            var hasLegacyUrl = !string.IsNullOrWhiteSpace(config.GetNormalizedEmbyServerUrl());
            var shouldEnsureLegacyDedicated = config.CreateDedicatedEmbyLibraries && (hasLegacyUrl || dedicatedProfiles.Count == 0);

            if (shouldEnsureLegacyDedicated)
            {
                var moviesLibName = !string.IsNullOrWhiteSpace(config.TargetMoviesLibraryName) ? config.TargetMoviesLibraryName : "Filme (Emby)";
                var seriesLibName = !string.IsNullOrWhiteSpace(config.TargetSeriesLibraryName) ? config.TargetSeriesLibraryName : "Serien (Emby)";

                // Detach from legacy default libraries if present
                var legacyMoviesVf = vfs.FirstOrDefault(v => string.Equals(v.Name, "Filme", StringComparison.OrdinalIgnoreCase));
                if (legacyMoviesVf != null && legacyMoviesVf.Locations != null && ContainsNormalizedPath(legacyMoviesVf.Locations, moviesDir))
                {
                    try
                    {
                        _libraryManager.RemoveMediaPath(legacyMoviesVf.Name, moviesDir);
                        _logger.LogInformation("Detached {Path} from legacy library '{Library}'", moviesDir, legacyMoviesVf.Name);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Could not detach from legacy movies library");
                    }
                }

                var legacySeriesVf = vfs.FirstOrDefault(v => string.Equals(v.Name, "Serien", StringComparison.OrdinalIgnoreCase));
                if (legacySeriesVf != null && legacySeriesVf.Locations != null && ContainsNormalizedPath(legacySeriesVf.Locations, tvDir))
                {
                    try
                    {
                        _libraryManager.RemoveMediaPath(legacySeriesVf.Name, tvDir);
                        _logger.LogInformation("Detached {Path} from legacy library '{Library}'", tvDir, legacySeriesVf.Name);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Could not detach from legacy series library");
                    }
                }

                await EnsureDedicatedLibraryPairAsync(vfs, moviesLibName, moviesDir, seriesLibName, tvDir, config).ConfigureAwait(false);
            }

            foreach (var profile in config.GetEffectiveServerProfiles().Where(p => p.EnableLibraryFederation && p.LibraryMode == ProfileLibraryMode.Dedicated))
            {
                var (profileMoviesDir, profileTvDir) = profile.GetStorageDirectories(rootDir);
                Directory.CreateDirectory(profileMoviesDir);
                Directory.CreateDirectory(profileTvDir);
                await EnsureDedicatedLibraryPairAsync(
                    vfs,
                    profile.GetEffectiveMoviesLibraryName(),
                    profileMoviesDir,
                    profile.GetEffectiveSeriesLibraryName(),
                    profileTvDir,
                    config).ConfigureAwait(false);
            }

            foreach (var profile in config.GetEffectiveServerProfiles().Where(p => p.EnableLibraryFederation && p.LibraryMode == ProfileLibraryMode.MergeIntoMain))
            {
                var (profileMoviesDir, profileTvDir) = profile.GetStorageDirectories(rootDir);
                Directory.CreateDirectory(profileMoviesDir);
                Directory.CreateDirectory(profileTvDir);
                AttachPathsToMainLibraries(vfs, profileMoviesDir, profileTvDir, config);
            }

            if (config.DeployLibraryArtworkOnStartup)
            {
                var ensuredArtwork = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var targetMoviesName = !string.IsNullOrWhiteSpace(config.TargetMoviesLibraryName) ? config.TargetMoviesLibraryName : "Filme (Emby)";
                var targetSeriesName = !string.IsNullOrWhiteSpace(config.TargetSeriesLibraryName) ? config.TargetSeriesLibraryName : "Serien (Emby)";
                if (config.EnableMoviesFederation && ensuredArtwork.Add($"{moviesDir}|{targetMoviesName}"))
                {
                    EnsureLibraryArtwork(moviesDir, targetMoviesName, "movies");
                }

                if (config.EnableSeriesFederation && ensuredArtwork.Add($"{tvDir}|{targetSeriesName}"))
                {
                    EnsureLibraryArtwork(tvDir, targetSeriesName, "tv");
                }

                foreach (var profile in config.GetEffectiveServerProfiles().Where(p => p.EnableLibraryFederation && p.LibraryMode == ProfileLibraryMode.Dedicated))
                {
                    var (profileMoviesDir, profileTvDir) = profile.GetStorageDirectories(rootDir);
                    var mLib = profile.GetEffectiveMoviesLibraryName();
                    var sLib = profile.GetEffectiveSeriesLibraryName();
                    if (config.EnableMoviesFederation && !IsMainSharedLibraryName(mLib) && ensuredArtwork.Add($"{profileMoviesDir}|{mLib}"))
                    {
                        EnsureLibraryArtwork(profileMoviesDir, mLib, "movies");
                    }
                    if (config.EnableSeriesFederation && !IsMainSharedLibraryName(sLib) && ensuredArtwork.Add($"{profileTvDir}|{sLib}"))
                    {
                        EnsureLibraryArtwork(profileTvDir, sLib, "tv");
                    }
                }
            }

            // Trigger initial background sync if credentials are configured
            var profiles = config.GetEffectiveServerProfiles();
            var hasLegacyServer = !string.IsNullOrWhiteSpace(config.GetNormalizedEmbyServerUrl());
            if (hasLegacyServer || profiles.Count > 0)
            {
                var delaySeconds = Math.Clamp(config.InitialSyncDelaySeconds, 0, 600);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(delaySeconds)).ConfigureAwait(false);
                        using var client = new EmbyApiClient(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());
                        var changed = 0;
                        var changedRoots = new List<string>();
                        if (hasLegacyServer)
                        {
                            changed += await SyncEmbyLibraryTask.PerformSyncAsync(client, config, _logger, null, CancellationToken.None, libraryManager: _libraryManager).ConfigureAwait(false);
                            changedRoots.Add(Path.Combine(rootDir, "movies"));
                            changedRoots.Add(Path.Combine(rootDir, "tv"));
                        }

                        foreach (var profile in profiles.Where(p => p.EnableLibraryFederation))
                        {
                            changed += await SyncEmbyLibraryTask.PerformSyncAsync(client, config, _logger, null, CancellationToken.None, libraryManager: _libraryManager, profile: profile).ConfigureAwait(false);
                            var (pMovies, pTv) = profile.GetStorageDirectories(rootDir);
                            changedRoots.Add(pMovies);
                            changedRoots.Add(pTv);
                        }

                        if (changed > 0 && changedRoots.Count > 0)
                        {
                            await SyncEmbyLibraryTask.QueueTargetedRefreshAsync(_libraryManager, _directoryService, _logger, changedRoots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Initial Emby library federation sync failed");
                    }
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed ensuring Emby federated library folders");
        }
    }

    private static bool ContainsNormalizedPath(IEnumerable<string>? locations, string candidate)
    {
        if (locations == null || string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var normCandidate = candidate.Replace('\\', '/').TrimEnd('/');
        return locations.Any(l => !string.IsNullOrWhiteSpace(l) &&
                                  string.Equals(l.Replace('\\', '/').TrimEnd('/'), normCandidate, StringComparison.OrdinalIgnoreCase));
    }

    private async Task EnsureDedicatedLibraryPairAsync(
        IReadOnlyList<VirtualFolderInfo> vfs,
        string moviesLibName,
        string moviesDir,
        string seriesLibName,
        string tvDir,
        PluginConfiguration config)
    {
        var existingMovies = vfs.FirstOrDefault(v => string.Equals(v.Name, moviesLibName, StringComparison.OrdinalIgnoreCase));
        if (config.EnableMoviesFederation)
        {
            if (existingMovies == null)
            {
                var movieOpts = BuildFastEmbyLibraryOptions(moviesDir, "Movie");
                await _libraryManager.AddVirtualFolder(moviesLibName, CollectionTypeOptions.movies, movieOpts, true).ConfigureAwait(false);
                _logger.LogInformation("Created dedicated Jellyfin library '{Library}' pointing to {Path}", moviesLibName, moviesDir);
            }
            else if (!ContainsNormalizedPath(existingMovies.Locations, moviesDir))
            {
                _libraryManager.AddMediaPath(existingMovies.Name, new MediaPathInfo { Path = moviesDir });
                _logger.LogInformation("Repaired dedicated Jellyfin library '{Library}' by attaching {Path}", existingMovies.Name, moviesDir);
            }
        }

        var existingSeries = vfs.FirstOrDefault(v => string.Equals(v.Name, seriesLibName, StringComparison.OrdinalIgnoreCase));
        if (config.EnableSeriesFederation)
        {
            if (existingSeries == null)
            {
                var seriesOpts = BuildFastEmbyLibraryOptions(tvDir, "Series");
                await _libraryManager.AddVirtualFolder(seriesLibName, CollectionTypeOptions.tvshows, seriesOpts, true).ConfigureAwait(false);
                _logger.LogInformation("Created dedicated Jellyfin library '{Library}' pointing to {Path}", seriesLibName, tvDir);
            }
            else if (!ContainsNormalizedPath(existingSeries.Locations, tvDir))
            {
                _libraryManager.AddMediaPath(existingSeries.Name, new MediaPathInfo { Path = tvDir });
                _logger.LogInformation("Repaired dedicated Jellyfin library '{Library}' by attaching {Path}", existingSeries.Name, tvDir);
            }
        }
    }

    private void AttachPathsToMainLibraries(
        IReadOnlyList<VirtualFolderInfo> vfs,
        string moviesDir,
        string tvDir,
        PluginConfiguration config)
    {
        var moviesVf = vfs.FirstOrDefault(v => string.Equals(v.Name, "Filme", StringComparison.OrdinalIgnoreCase))
                       ?? vfs.FirstOrDefault(v => string.Equals(v.Name, "Movies", StringComparison.OrdinalIgnoreCase))
                       ?? vfs.FirstOrDefault(v => v.CollectionType == CollectionTypeOptions.movies || string.Equals(v.CollectionType?.ToString(), "movies", StringComparison.OrdinalIgnoreCase));
        if (moviesVf != null && config.EnableMoviesFederation && !ContainsNormalizedPath(moviesVf.Locations, moviesDir))
        {
            _libraryManager.AddMediaPath(moviesVf.Name, new MediaPathInfo { Path = moviesDir });
            _logger.LogInformation("Merged profile movies path {Path} into main library '{Library}'", moviesDir, moviesVf.Name);
        }

        var seriesVf = vfs.FirstOrDefault(v => string.Equals(v.Name, "Serien", StringComparison.OrdinalIgnoreCase))
                       ?? vfs.FirstOrDefault(v => string.Equals(v.Name, "Shows", StringComparison.OrdinalIgnoreCase))
                       ?? vfs.FirstOrDefault(v => string.Equals(v.Name, "TV", StringComparison.OrdinalIgnoreCase))
                       ?? vfs.FirstOrDefault(v => v.CollectionType == CollectionTypeOptions.tvshows || string.Equals(v.CollectionType?.ToString(), "tvshows", StringComparison.OrdinalIgnoreCase));
        if (seriesVf != null && config.EnableSeriesFederation && !ContainsNormalizedPath(seriesVf.Locations, tvDir))
        {
            _libraryManager.AddMediaPath(seriesVf.Name, new MediaPathInfo { Path = tvDir });
            _logger.LogInformation("Merged profile series path {Path} into main library '{Library}'", tvDir, seriesVf.Name);
        }
    }

    private static EmbyServerProfile? ResolveProfileFromPath(PluginConfiguration config, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var normalized = path.Replace('\\', '/');
        return config.GetEffectiveServerProfiles(includeDisabled: true)
            .FirstOrDefault(p => p.LibraryMode == ProfileLibraryMode.Dedicated &&
                                 normalized.Contains($"/profiles/{p.GetProfileSlug()}/", StringComparison.OrdinalIgnoreCase));
    }

    private async void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            if (!config.EnablePlayheadSync || e.Item == null)
            {
                return;
            }

            var embyId = EmbyIdKeys.GetItemId(e.Item.ProviderIds) ?? EmbyIdKeys.ExtractItemIdFromPath(e.Item.Path);
            if (string.IsNullOrWhiteSpace(embyId))
            {
                return;
            }

            var profile = ResolveProfileFromPath(config, e.Item.Path);
            using var client = new EmbyApiClient(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());

            if (profile != null && profile.GetEffectiveServerType() == RemoteServerType.Silo)
            {
                if (e.PlayedToCompletion)
                {
                    await client.SetPlayedStatusForProfileAsync(profile, embyId, true, CancellationToken.None).ConfigureAwait(false);
                }
                else if (e.PlaybackPositionTicks.HasValue && e.PlaybackPositionTicks.Value > 0)
                {
                    await client.SyncProgressForProfileAsync(profile, embyId, e.PlaybackPositionTicks.Value, e.Item.RunTimeTicks, CancellationToken.None).ConfigureAwait(false);
                }

                return;
            }

            if (!e.PlayedToCompletion)
            {
                return;
            }

            var userKey = e.Users?.FirstOrDefault()?.Id.ToString("N");
            if (profile != null)
            {
                await client.SetPlayedStatusForProfileAsync(profile, embyId, true, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await client.SetPlayedStatusAsync(embyId, true, userKey, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error syncing playback completion to Emby");
        }
    }

    private async void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            if (!config.EnableFavoriteSync || e.Item == null || e.UserData == null)
            {
                return;
            }

            if (e.SaveReason != UserDataSaveReason.UpdateUserRating && e.SaveReason != UserDataSaveReason.TogglePlayed)
            {
                return;
            }

            var embyId = EmbyIdKeys.GetItemId(e.Item.ProviderIds) ?? EmbyIdKeys.ExtractItemIdFromPath(e.Item.Path);
            if (string.IsNullOrWhiteSpace(embyId))
            {
                return;
            }

            var userKey = e.UserId.Equals(Guid.Empty) ? null : e.UserId.ToString("N");
            var profile = ResolveProfileFromPath(config, e.Item.Path);
            using var client = new EmbyApiClient(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());

            if (e.SaveReason == UserDataSaveReason.UpdateUserRating)
            {
                if (profile != null)
                {
                    await client.SetFavoriteStatusForProfileAsync(profile, embyId, e.UserData.IsFavorite, CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    await client.SetFavoriteStatusAsync(embyId, e.UserData.IsFavorite, userKey, CancellationToken.None).ConfigureAwait(false);
                }
            }
            else if (e.SaveReason == UserDataSaveReason.TogglePlayed && config.EnablePlayheadSync)
            {
                if (profile != null)
                {
                    await client.SetPlayedStatusForProfileAsync(profile, embyId, e.UserData.Played, CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    await client.SetPlayedStatusAsync(embyId, e.UserData.Played, userKey, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error syncing user data to Emby");
        }
    }

    private static LibraryOptions BuildFastEmbyLibraryOptions(string path, string type)
    {
        return new LibraryOptions
        {
            Enabled = true,
            EnablePhotos = false,
            EnableRealtimeMonitor = false,
            EnableLUFSScan = false,
            EnableChapterImageExtraction = false,
            ExtractChapterImagesDuringLibraryScan = false,
            EnableTrickplayImageExtraction = false,
            ExtractTrickplayImagesDuringLibraryScan = false,
            SaveLocalMetadata = false,
            AutomaticallyAddToCollection = false,
            PathInfos = new[] { new MediaPathInfo { Path = path } },
            TypeOptions = new[]
            {
                new TypeOptions
                {
                    Type = type,
                    MetadataFetchers = new[] { "Emby", "Nfo", "TheMovieDb", "The Open Movie Database" },
                    MetadataFetcherOrder = new[] { "Emby", "Nfo", "TheMovieDb", "The Open Movie Database" },
                    ImageFetchers = new[] { "Emby", "TheMovieDb", "The Open Movie Database" },
                    ImageFetcherOrder = new[] { "Emby", "TheMovieDb", "The Open Movie Database" },
                    ImageOptions = new[]
                    {
                        new ImageOption { Type = ImageType.Primary, Limit = 1, MinWidth = 0 },
                        new ImageOption { Type = ImageType.Backdrop, Limit = 1, MinWidth = 0 },
                        new ImageOption { Type = ImageType.Logo, Limit = 1, MinWidth = 0 }
                    }
                }
            }
        };
    }

    private static bool IsMainSharedLibraryName(string? libName)
    {
        if (string.IsNullOrWhiteSpace(libName))
        {
            return false;
        }

        var trimmed = libName.Trim();
        return trimmed.Equals("Filme", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("Serien", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("Movies", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("TV Shows", StringComparison.OrdinalIgnoreCase);
    }

    private void EnsureLibraryArtwork(string mediaDir, string libName, string type)
    {
        try
        {
            var asmDir = Path.GetDirectoryName(typeof(EmbyStartupService).Assembly.Location) ?? string.Empty;
            var artworkSubdir = Path.Combine(asmDir, "Artwork");

            // Clean up any unwanted logo/backdrop/banner/thumb/poster images from mediaDir that cause movies/shows to inherit library logos or thumbs
            foreach (var unwanted in new[] { "logo.png", "backdrop.png", "banner.png", "thumb.png", "poster.png", "logo.jpg", "backdrop.jpg", "banner.jpg", "thumb.jpg", "poster.jpg" })
            {
                var p = Path.Combine(mediaDir, unwanted);
                if (File.Exists(p))
                {
                    try
                    {
                        File.Delete(p);
                    }
                    catch
                    {
                        // Ignore cleanup errors
                    }
                }
            }

            var rootDefaultDir = Path.Combine(_appPaths.DataPath, "root", "default", libName);
            try
            {
                Directory.CreateDirectory(rootDefaultDir);
            }
            catch
            {
                // Ignore folder creation errors
            }

            // Remove unwanted logo or corrupted 0-byte artwork from library root tile so it does not suppress plain text titles or crash BlurHashEncoder
            foreach (var imgName in new[] { "logo.png", "logo.jpg", "folder.png", "folder.jpg", "landscape.png", "landscape.jpg", "backdrop.png", "backdrop.jpg", "banner.png", "banner.jpg", "poster.png", "poster.jpg", "thumb.png", "thumb.jpg" })
            {
                var candidate = Path.Combine(rootDefaultDir, imgName);
                if (!File.Exists(candidate))
                {
                    continue;
                }

                var isLogo = imgName.StartsWith("logo.", StringComparison.OrdinalIgnoreCase);
                var isEmpty = new FileInfo(candidate).Length == 0;
                if (isLogo || isEmpty)
                {
                    try
                    {
                        File.Delete(candidate);
                    }
                    catch
                    {
                        // Ignore cleanup errors
                    }
                }
            }

            // Deploy fallback artwork (poster, backdrop, banner, thumb) to rootDefaultDir for library tiles on home screen
            // Excludes logo.png to ensure movie/show titles are always rendered as crisp text when present
            var fallbackFiles = new[]
            {
                (SrcPrefix: $"{type}_poster", DstName: "poster.png"),
                (SrcPrefix: $"{type}_backdrop", DstName: "backdrop.png"),
                (SrcPrefix: $"{type}_banner", DstName: "banner.png"),
                (SrcPrefix: $"{type}_thumb", DstName: "thumb.png")
            };

            foreach (var (srcPrefix, dstName) in fallbackFiles)
            {
                var candidates = new[]
                {
                    Path.Combine(artworkSubdir, $"{srcPrefix}.png"),
                    Path.Combine(asmDir, $"{srcPrefix}.png"),
                    Path.Combine(asmDir, dstName)
                };

                var found = candidates.FirstOrDefault(File.Exists);
                if (found != null && Directory.Exists(rootDefaultDir))
                {
                    var dst = Path.Combine(rootDefaultDir, dstName);
                    if (!File.Exists(dst) || new FileInfo(dst).Length == 0)
                    {
                        File.Copy(found, dst, overwrite: true);
                    }
                }
            }

            _logger.LogInformation("Ensured library artwork deployed for '{Library}' ({Type})", libName, type);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not ensure library artwork for {Library}", libName);
        }
    }
}

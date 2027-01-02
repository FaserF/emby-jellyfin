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
using MediaBrowser.Model.Tasks;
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
public partial class EmbyStartupService : IHostedService
{
    private readonly IServerApplicationPaths _appPaths;
    private readonly ISessionManager _sessionManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<EmbyStartupService> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IDirectoryService? _directoryService;
    private readonly ITaskManager? _taskManager;
    private readonly IUserManager? _userManager;

    public EmbyStartupService(
        IServerApplicationPaths appPaths,
        ISessionManager sessionManager,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        IHttpClientFactory httpClientFactory,
        ILogger<EmbyStartupService> logger,
        ILoggerFactory loggerFactory,
        IDirectoryService? directoryService = null,
        ITaskManager? taskManager = null,
        IUserManager? userManager = null)
    {
        _appPaths = appPaths;
        _sessionManager = sessionManager;
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _directoryService = directoryService;
        _taskManager = taskManager;
        _userManager = userManager;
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

                if (moviesVf != null && config.EnableMoviesFederation && !ContainsNormalizedPath(moviesVf.Locations, moviesDir))
                {
                    _libraryManager.AddMediaPath(moviesVf.Name, new MediaPathInfo { Path = moviesDir });
                    _logger.LogInformation("Attached Emby movies path {Path} to Jellyfin library '{Library}'", moviesDir, moviesVf.Name);
                }

                var seriesVf = vfs.FirstOrDefault(v => string.Equals(v.Name, seriesLibName, StringComparison.OrdinalIgnoreCase))
                               ?? vfs.FirstOrDefault(v => v.CollectionType == CollectionTypeOptions.tvshows || string.Equals(v.CollectionType?.ToString(), "tvshows", StringComparison.OrdinalIgnoreCase));

                if (seriesVf != null && config.EnableSeriesFederation && !ContainsNormalizedPath(seriesVf.Locations, tvDir))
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

            var dedicatedLibNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (config.EnableMoviesFederation) dedicatedLibNames.Add(!string.IsNullOrWhiteSpace(config.TargetMoviesLibraryName) ? config.TargetMoviesLibraryName : "Filme (Emby)");
            if (config.EnableSeriesFederation) dedicatedLibNames.Add(!string.IsNullOrWhiteSpace(config.TargetSeriesLibraryName) ? config.TargetSeriesLibraryName : "Serien (Emby)");
            foreach (var p in config.GetEffectiveServerProfiles().Where(p => p.EnableLibraryFederation && p.LibraryMode == ProfileLibraryMode.Dedicated))
            {
                if (config.EnableMoviesFederation) dedicatedLibNames.Add(p.GetEffectiveMoviesLibraryName());
                if (config.EnableSeriesFederation) dedicatedLibNames.Add(p.GetEffectiveSeriesLibraryName());
            }

            await EnsureAllUsersHaveEmbyLibraryAccessAsync(_libraryManager, _userManager, dedicatedLibNames, _logger).ConfigureAwait(false);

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

                        if ((changed > 0 || SyncEmbyLibraryTask.HasUnindexedLibraryFolders(_libraryManager, changedRoots)) && changedRoots.Count > 0)
                        {
                            await SyncEmbyLibraryTask.QueueTargetedRefreshAsync(_libraryManager, _directoryService, _logger, changedRoots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), taskManager: _taskManager).ConfigureAwait(false);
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

}

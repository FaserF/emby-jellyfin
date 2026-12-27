using System.Reflection;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.ScheduledTasks;
using Jellyfin.Plugin.Emby.Services;
using Jellyfin.Plugin.Emby.Virtual;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Controllers;

[ApiController]
[Authorize]
[Route("api/embyPlugin")]
public partial class EmbyPluginController : ControllerBase
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<EmbyPluginController> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IUserManager? _userManager;
    private readonly EmbyVirtualStore? _virtualStore;
    private readonly EmbyMultiServerCoordinator? _coordinator;

    public EmbyPluginController(
        IHttpClientFactory httpClientFactory,
        ILibraryManager libraryManager,
        ILogger<EmbyPluginController> logger,
        ILoggerFactory loggerFactory,
        IUserManager? userManager = null,
        EmbyVirtualStore? virtualStore = null,
        EmbyMultiServerCoordinator? coordinator = null)
    {
        _httpClientFactory = httpClientFactory;
        _libraryManager = libraryManager;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _userManager = userManager;
        _virtualStore = virtualStore;
        _coordinator = coordinator;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    private EmbyApiClient CreateClient() =>
        new(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());

    private static FaserF.Jellyfin.Common.Updates.GitHubReleaseChecker? _updateChecker;

    [HttpGet("UpdateStatus")]
    public async Task<ActionResult> GetUpdateStatus(
        [FromQuery] string channel = "stable",
        [FromQuery] bool force = false,
        CancellationToken cancellationToken = default)
    {
        var plugin = Plugin.Instance;
        var version = plugin?.Version.ToString() ?? typeof(EmbyPluginController).Assembly.GetName().Version?.ToString() ?? "0.0.0";
        var cachePath = plugin is not null ? Path.Combine(plugin.DataFolderPath, "update-cache.json") : null;
        var checker = _updateChecker ??= new FaserF.Jellyfin.Common.Updates.GitHubReleaseChecker(
            _httpClientFactory.CreateClient(),
            cachePath);
        var result = await checker.CheckAsync("FaserF/emby-jellyfin", version, channel, force, ct: cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    [HttpGet("Script")]
    [AllowAnonymous]
    [Produces("application/javascript")]
    public ActionResult GetClientScript()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("embyPlugin.js", StringComparison.OrdinalIgnoreCase));

        if (resourceName == null)
        {
            return NotFound("// embyPlugin.js resource not found");
        }

        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            return NotFound("// embyPlugin.js stream null");
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return Content(reader.ReadToEnd(), "application/javascript; charset=utf-8");
    }

    [HttpPost("auth/test")]
    public async Task<ActionResult> TestAndSaveConnection(
        [FromBody] EmbyAuthTestRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!ControllerAuthHelper.TryGetCaller(User, _userManager, out var caller) || caller == null)
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.JellyfinUser))
        {
            if (!caller.IsAdmin)
            {
                return Forbid();
            }
        }
        else if (!ControllerAuthHelper.IsOwnerOrAdmin(caller, request.JellyfinUser) ||
                 !ControllerAuthHelper.IsOwnerOrAdmin(caller, request.JellyfinUserId))
        {
            return Forbid();
        }

        if (string.IsNullOrWhiteSpace(request.ServerUrl) || string.IsNullOrWhiteSpace(request.Username))
        {
            return BadRequest(new { ok = false, error = "Server URL and Username are required." });
        }

        using var client = CreateClient();
        var requestedType = request.ServerType ?? RemoteServerType.Auto;
        var (detectedType, sysInfo) = await client.DetectServerTypeAsync(request.ServerUrl, cancellationToken).ConfigureAwait(false);
        var effectiveType = requestedType != RemoteServerType.Auto
            ? requestedType
            : (detectedType != RemoteServerType.Auto ? detectedType : RemoteServerType.Emby);

        var auth = await client.AuthenticateByNameAsync(request.ServerUrl, request.Username, request.Password ?? string.Empty, effectiveType, cancellationToken).ConfigureAwait(false);
        if (auth == null || string.IsNullOrWhiteSpace(auth.AccessToken))
        {
            return StatusCode(StatusCodes.Status401Unauthorized, new { ok = false, error = $"{effectiveType} authentication failed. Please check URL, username, and password." });
        }

        var config = Config;
        if (!string.IsNullOrWhiteSpace(request.ProfileId))
        {
            var profile = config.ServerProfiles?.FirstOrDefault(p => string.Equals(p.Id, request.ProfileId, StringComparison.OrdinalIgnoreCase));
            if (profile != null)
            {
                profile.ServerUrl = request.ServerUrl.Trim().TrimEnd('/');
                profile.Username = request.Username.Trim();
                if (!string.IsNullOrWhiteSpace(request.Password))
                {
                    profile.Password = request.Password;
                }
                profile.ServerType = requestedType;
                profile.DetectedServerType = detectedType != RemoteServerType.Auto ? detectedType : effectiveType;
                profile.ApiKey = auth.AccessToken;
                profile.UserId = auth.User?.Id ?? string.Empty;
                profile.ServerId = !string.IsNullOrWhiteSpace(auth.ServerId) ? auth.ServerId : (sysInfo?.Id ?? string.Empty);
                profile.LastAuthUtc = DateTime.UtcNow;
                profile.IsOnline = true;
                profile.LastError = string.Empty;
            }
        }
        else if (!string.IsNullOrWhiteSpace(request.JellyfinUser))
        {
            config.UserAccounts ??= new List<EmbyUserAccountEntry>();
            var existing = config.UserAccounts.FirstOrDefault(u =>
                string.Equals(u.JellyfinUser, request.JellyfinUser, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                existing = new EmbyUserAccountEntry { JellyfinUser = request.JellyfinUser };
                config.UserAccounts.Add(existing);
            }

            existing.JellyfinUserId = request.JellyfinUserId ?? existing.JellyfinUserId;
            existing.EmbyServerUrl = request.ServerUrl.Trim().TrimEnd('/');
            existing.EmbyUsername = request.Username.Trim();
            existing.EmbyPassword = request.Password ?? string.Empty;
            existing.EmbyUserId = auth.User?.Id ?? string.Empty;
            existing.AccessToken = auth.AccessToken;
            existing.ServerId = auth.ServerId;
        }
        else
        {
            config.EmbyServerUrl = request.ServerUrl.Trim().TrimEnd('/');
            config.EmbyUsername = request.Username.Trim();
            if (!string.IsNullOrWhiteSpace(request.Password))
            {
                config.EmbyPassword = request.Password;
            }

            config.EmbyServerType = requestedType;
            config.EmbyDetectedServerType = detectedType != RemoteServerType.Auto ? detectedType : effectiveType;
            config.EmbyApiKey = auth.AccessToken;
            config.EmbyUserId = auth.User?.Id ?? string.Empty;
            config.EmbyServerId = !string.IsNullOrWhiteSpace(auth.ServerId) ? auth.ServerId : (sysInfo?.Id ?? string.Empty);
            config.EmbyLastAuthUtc = DateTime.UtcNow;
        }

        Plugin.Instance?.SaveConfiguration();

        // High-speed probe: single combined query requesting only Id, avoiding heavy table joins (Chapters, Streams, People)
        var targetProfile = !string.IsNullOrWhiteSpace(request.ProfileId)
            ? config.ServerProfiles?.FirstOrDefault(p => string.Equals(p.Id, request.ProfileId, StringComparison.OrdinalIgnoreCase))
            : null;
        var sample = targetProfile != null
            ? await client.GetItemsForProfileAsync(targetProfile, "Movie,Series", limit: 1, fields: "Id", cancellationToken: cancellationToken).ConfigureAwait(false)
            : await client.GetItemsAsync("Movie,Series", limit: 1, fields: "Id", cancellationToken: cancellationToken).ConfigureAwait(false);

        return Ok(new
        {
            ok = true,
            serverUrl = request.ServerUrl.Trim().TrimEnd('/'),
            serverType = effectiveType.ToString(),
            serverName = sysInfo?.ServerName ?? string.Empty,
            embyUser = auth.User?.Name ?? request.Username,
            embyUserId = auth.User?.Id,
            serverId = !string.IsNullOrWhiteSpace(auth.ServerId) ? auth.ServerId : (sysInfo?.Id ?? string.Empty),
            canDownload = auth.User?.Policy?.EnableContentDownloading ?? true,
            canPlay = auth.User?.Policy?.EnableMediaPlayback ?? true,
            sampleReachable = sample.Count > 0
        });
    }

    [HttpGet("users")]
    public ActionResult GetUserMappings()
    {
        if (!ControllerAuthHelper.TryGetCaller(User, _userManager, out var caller) || caller == null)
        {
            return Unauthorized();
        }

        var config = Config;
        var jfUsers = new List<object>();
        if (_userManager != null)
        {
            foreach (var user in _userManager.GetUsers())
            {
                var uid = user.Id.ToString("N");
                var uname = user.Username;
                if (string.IsNullOrWhiteSpace(uname))
                {
                    continue;
                }

                if (!caller.IsAdmin &&
                    !ControllerAuthHelper.IsOwnerOrAdmin(caller, uid) &&
                    !ControllerAuthHelper.IsOwnerOrAdmin(caller, uname))
                {
                    continue;
                }

                var linked = (config.UserAccounts ?? new List<EmbyUserAccountEntry>()).FirstOrDefault(a =>
                    string.Equals(PluginConfiguration.NormalizeId(a.JellyfinUser), PluginConfiguration.NormalizeId(uname), StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(PluginConfiguration.NormalizeId(a.JellyfinUserId), PluginConfiguration.NormalizeId(uid), StringComparison.OrdinalIgnoreCase));

                jfUsers.Add(new
                {
                    id = uid,
                    username = uname,
                    isLinked = linked != null && !string.IsNullOrWhiteSpace(linked.AccessToken),
                    embyUsername = linked?.EmbyUsername,
                    embyServerUrl = linked?.EmbyServerUrl
                });
            }
        }

        return Ok(new
        {
            primaryUser = caller.IsAdmin ? config.PrimaryJellyfinUser : caller.Username,
            enablePublicFallback = config.EnablePublicFallbackForUnlinkedUsers,
            users = jfUsers
        });
    }

    [HttpDelete("users/{jellyfinUser}")]
    public ActionResult UnlinkUserAccount([FromRoute] string jellyfinUser)
    {
        if (!ControllerAuthHelper.TryGetCaller(User, _userManager, out var caller) || caller == null)
        {
            return Unauthorized();
        }

        if (!ControllerAuthHelper.IsOwnerOrAdmin(caller, jellyfinUser))
        {
            return Forbid();
        }

        var config = Config;
        var norm = PluginConfiguration.NormalizeId(jellyfinUser);
        config.UserAccounts?.RemoveAll(u =>
            string.Equals(PluginConfiguration.NormalizeId(u.JellyfinUser), norm, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(PluginConfiguration.NormalizeId(u.JellyfinUserId), norm, StringComparison.OrdinalIgnoreCase));

        Plugin.Instance?.SaveConfiguration();
        return Ok(new { ok = true, unlinked = true, jellyfinUser });
    }

    [HttpGet("status")]
    [HttpGet("/EmbyJellyfin/Status")]
    public async Task<ActionResult> GetFederationStatus(CancellationToken cancellationToken)
    {
        var config = Config;
        using var client = CreateClient();
        var (baseUrl, token, uid, srvId) = await client.EnsureAuthenticatedAsync(null, cancellationToken).ConfigureAwait(false);

        var basePath = config.StrmLibraryPath ?? "/data/emby";
        var strmPathWritable = false;
        try
        {
            Directory.CreateDirectory(basePath);
            strmPathWritable = Directory.Exists(basePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Status: StrmLibraryPath {Path} is not accessible", basePath);
        }

        var moviesDir = Path.Combine(basePath, "movies");
        var tvDir = Path.Combine(basePath, "tv");
        var syncedMovies = Directory.Exists(moviesDir) ? Directory.GetDirectories(moviesDir).Length : 0;
        var syncedSeries = Directory.Exists(tvDir) ? Directory.GetDirectories(tvDir).Length : 0;

        var isHealthy = !string.IsNullOrWhiteSpace(baseUrl) && !string.IsNullOrWhiteSpace(token);
        var version = Plugin.Instance?.Version.ToString()
            ?? typeof(EmbyPluginController).Assembly.GetName().Version?.ToString()
            ?? "0.0.0";
        var pairedServers = Math.Max(isHealthy ? 1 : 0, config.ServerProfiles?.Count ?? 0);

        return Ok(new
        {
            ok = isHealthy,
            healthy = isHealthy,
            connected = isHealthy,
            version,
            pairedServers,
            syncedItems = syncedMovies + syncedSeries,
            lastSync = config.LastSyncUtc,
            serverUrl = baseUrl,
            embyUser = config.EmbyUsername,
            embyUserId = uid,
            serverId = srvId,
            syncedMovies,
            syncedSeries,
            strmLibraryPath = basePath,
            strmPathWritable,
            seerrGuardEnabled = config.EnableSeerrRequestGuard,
            userMappingsCount = config.UserAccounts?.Count ?? 0,
            lastSyncUtc = config.LastSyncUtc,
            lastSyncItemCount = config.LastSyncItemCount
        });
    }

    [HttpPost("sync")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> TriggerSyncNow(CancellationToken cancellationToken)
    {
        var config = Config;
        using var client = CreateClient();
        var changes = await SyncEmbyLibraryTask.PerformSyncAsync(client, config, _logger, null, cancellationToken, isManual: true, libraryManager: _libraryManager).ConfigureAwait(false);
        if (changes > 0)
        {
            using var coordinator = new FaserF.Jellyfin.Common.Library.DebouncedRefreshCoordinator(_libraryManager, logger: _logger);
            coordinator.ReportChangedPath(config.StrmLibraryPath ?? "/data/emby");
            await coordinator.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        return Ok(new { ok = true, changes });
    }

}

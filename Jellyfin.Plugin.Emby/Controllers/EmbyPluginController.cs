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
public class EmbyPluginController : ControllerBase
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

        return Ok(new
        {
            ok = !string.IsNullOrWhiteSpace(baseUrl) && !string.IsNullOrWhiteSpace(token),
            connected = !string.IsNullOrWhiteSpace(baseUrl) && !string.IsNullOrWhiteSpace(token),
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

    [HttpGet("search")]
    public async Task<ActionResult> SearchEmbyCatalog(
        [FromQuery] string q,
        [FromQuery] string? type = null,
        [FromQuery] int limit = 24,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(q))
        {
            return Ok(new { items = Array.Empty<object>() });
        }

        using var client = CreateClient();
        var (baseUrl, token, _, srvId) = await client.EnsureAuthenticatedAsync(null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
        {
            return Ok(new { items = Array.Empty<object>(), error = "Emby server not configured" });
        }

        var itemTypes = string.Equals(type, "movie", StringComparison.OrdinalIgnoreCase)
            ? "Movie"
            : string.Equals(type, "series", StringComparison.OrdinalIgnoreCase)
                ? "Series"
                : "Movie,Series,Episode";

        var results = await client.GetItemsAsync(itemTypes, searchTerm: q.Trim(), limit: Math.Clamp(limit, 1, 60), cancellationToken: cancellationToken).ConfigureAwait(false);
        var mapped = results.Select(it =>
        {
            var videoStream = it.MediaSources?.FirstOrDefault()?.MediaStreams?
                .FirstOrDefault(s => string.Equals(s.Type, "Video", StringComparison.OrdinalIgnoreCase));
            var width = videoStream?.Width;
            var height = videoStream?.Height;
            var videoRange = videoStream?.VideoRange;
            var is4K = (width is >= 3800) || (height is >= 2100);
            var isHdr = !string.IsNullOrWhiteSpace(videoRange) &&
                        !string.Equals(videoRange, "SDR", StringComparison.OrdinalIgnoreCase);

            return new
            {
                id = it.Id,
                name = it.Name,
                seriesName = it.SeriesName,
                type = it.Type,
                year = it.ProductionYear,
                overview = it.Overview,
                rating = it.CommunityRating,
                criticRating = it.CriticRating,
                officialRating = it.OfficialRating,
                width,
                height,
                videoRange,
                is4K,
                isHdr,
                tmdbId = it.GetProviderId("Tmdb"),
                tvdbId = it.GetProviderId("Tvdb"),
                imdbId = it.GetProviderId("Imdb"),
                imageUrl = client.GetPrimaryImageUrl(baseUrl, it.Id, token, 400),
                embyWebUrl = $"{baseUrl}/web/index.html#!/item?id={it.Id}&serverId={(!string.IsNullOrWhiteSpace(it.ServerId) ? it.ServerId : srvId)}",
                streamUrl = client.GetDirectStreamUrl(baseUrl, it.Id, token)
            };
        });

        return Ok(new { items = mapped });
    }

    [HttpGet("check-availability")]
    public async Task<ActionResult> CheckAvailability(
        [FromQuery] string mediaType = "movie",
        [FromQuery] string? tmdbId = null,
        [FromQuery] string? tvdbId = null,
        [FromQuery] string? imdbId = null,
        CancellationToken cancellationToken = default)
    {
        if (_coordinator != null)
        {
            var multiMatch = await _coordinator.CheckAvailabilityAcrossServersAsync(mediaType, tmdbId, tvdbId, imdbId, cancellationToken).ConfigureAwait(false);
            return Ok(multiMatch);
        }

        using var client = CreateClient();
        var match = await client.CheckAvailabilityByExternalIdAsync(mediaType, tmdbId, tvdbId, imdbId, cancellationToken).ConfigureAwait(false);
        return Ok(match);
    }

    [HttpPost("check-availability/batch")]
    public async Task<ActionResult> CheckAvailabilityBatch(
        [FromBody] Jellyfin.Plugin.Emby.Models.BatchAvailabilityRequest request,
        CancellationToken cancellationToken = default)
    {
        var items = request?.Items ?? new List<Jellyfin.Plugin.Emby.Models.BatchAvailabilityItem>();
        var results = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        using var client = _coordinator == null ? CreateClient() : null;

        foreach (var entry in items.Take(100))
        {
            var key = !string.IsNullOrWhiteSpace(entry.Key)
                ? entry.Key
                : $"{entry.MediaType}:{entry.TmdbId ?? entry.TvdbId ?? entry.ImdbId ?? string.Empty}";
            if (_coordinator != null)
            {
                results[key] = await _coordinator.CheckAvailabilityAcrossServersAsync(
                    entry.MediaType, entry.TmdbId, entry.TvdbId, entry.ImdbId, cancellationToken).ConfigureAwait(false);
            }
            else if (client != null)
            {
                results[key] = await client.CheckAvailabilityByExternalIdAsync(
                    entry.MediaType, entry.TmdbId, entry.TvdbId, entry.ImdbId, cancellationToken).ConfigureAwait(false);
            }
        }

        return Ok(new { results });
    }

    /// <summary>
    /// Universal Seerr / Jellyseerr / Overseerr / Suggestarr Webhook Guard.
    /// Point Jellyseerr's Webhook URL directly to: http://jellyfin:8096/api/embyPlugin/webhook/seerr
    /// If the requested Movie or TV Series is already available on the federated Emby server,
    /// the request is automatically declined/removed in Seerr and Sonarr/Radarr, with reason &amp; link to Emby!
    /// </summary>
    [HttpPost("webhook/seerr")]
    [AllowAnonymous]
    public async Task<ActionResult> HandleSeerrWebhook(CancellationToken cancellationToken)
    {
        try
        {
            using var reader = new StreamReader(Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
            var rawBody = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(rawBody))
            {
                return BadRequest(new { ok = false, error = "Empty payload" });
            }

            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;

            var notifType = root.TryGetProperty("notification_type", out var nt) ? nt.GetString() ?? string.Empty
                : root.TryGetProperty("event", out var ev) ? ev.GetString() ?? string.Empty
                : string.Empty;

            if (string.Equals(notifType, "TEST_NOTIFICATION", StringComparison.OrdinalIgnoreCase))
            {
                return Ok(new { ok = true, message = "Emby Federation Seerr Webhook Guard active" });
            }

            if (!Config.EnableSeerrRequestGuard)
            {
                return Ok(new { ok = true, ignored = "seerr_guard_disabled" });
            }

            if (notifType is not ("MEDIA_PENDING" or "MEDIA_AUTO_APPROVED" or "MEDIA_APPROVED"))
            {
                return Ok(new { ok = true, ignored = notifType });
            }

            string mediaType = "movie";
            string? tmdbId = null;
            string? tvdbId = null;
            string? requestId = null;

            if (root.TryGetProperty("media", out var mediaEl) && mediaEl.ValueKind == JsonValueKind.Object)
            {
                if (mediaEl.TryGetProperty("media_type", out var mt))
                {
                    mediaType = mt.GetString() ?? "movie";
                }

                if (mediaEl.TryGetProperty("tmdbId", out var tmdb))
                {
                    tmdbId = tmdb.ToString();
                }

                if (mediaEl.TryGetProperty("tvdbId", out var tvdb))
                {
                    tvdbId = tvdb.ToString();
                }
            }

            if (root.TryGetProperty("request", out var reqEl) && reqEl.ValueKind == JsonValueKind.Object &&
                reqEl.TryGetProperty("request_id", out var rid))
            {
                requestId = rid.ToString();
            }

            if (string.IsNullOrWhiteSpace(tmdbId) && string.IsNullOrWhiteSpace(tvdbId))
            {
                return Ok(new { ok = true, skipped = "no_external_ids" });
            }

            using var client = CreateClient();
            var match = _coordinator != null
                ? await _coordinator.CheckAvailabilityAcrossServersAsync(mediaType, tmdbId, tvdbId, null, cancellationToken).ConfigureAwait(false)
                : await client.CheckAvailabilityByExternalIdAsync(mediaType, tmdbId, tvdbId, null, cancellationToken).ConfigureAwait(false);
            if (!match.Available)
            {
                return Ok(new { ok = true, availableOnEmby = false });
            }

            _logger.LogWarning(
                "Intercepting Seerr request {RequestId} for '{Title}' ({MediaType} tmdb={TmdbId}) - already available on Emby: {EmbyUrl}",
                requestId,
                match.Title,
                mediaType,
                tmdbId,
                match.EmbyWebUrl);

            var config = Config;
            if (!string.IsNullOrWhiteSpace(requestId) && !string.IsNullOrWhiteSpace(config.SeerrUrl) && !string.IsNullOrWhiteSpace(config.SeerrApiKey))
            {
                try
                {
                    var delUrl = $"{config.SeerrUrl.TrimEnd('/')}/api/v1/request/{Uri.EscapeDataString(requestId)}";
                    using var delReq = new HttpRequestMessage(HttpMethod.Delete, delUrl);
                    delReq.Headers.TryAddWithoutValidation("X-Api-Key", config.SeerrApiKey.Trim());
                    await client.HttpClient.SendAsync(delReq, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not cancel Seerr request {RequestId}", requestId);
                }
            }

            await CleanupArrEntryIfConfiguredAsync(client.HttpClient, config, mediaType, tmdbId, tvdbId, cancellationToken).ConfigureAwait(false);

            return Ok(new
            {
                ok = true,
                blocked = true,
                availableOnEmby = true,
                reason = $"Already available on Emby ({match.Title}): {match.EmbyWebUrl}",
                title = match.Title,
                embyItemId = match.EmbyItemId,
                embyWebUrl = match.EmbyWebUrl,
                directStreamUrl = match.DirectStreamUrl
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing Seerr webhook");
            return Ok(new { ok = false, error = ex.Message });
        }
    }

    private async Task CleanupArrEntryIfConfiguredAsync(
        HttpClient http,
        PluginConfiguration config,
        string mediaType,
        string? tmdbId,
        string? tvdbId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.Equals(mediaType, "tv", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(tvdbId) &&
                !string.IsNullOrWhiteSpace(config.SonarrUrl) &&
                !string.IsNullOrWhiteSpace(config.SonarrApiKey))
            {
                var sUrl = $"{config.SonarrUrl.TrimEnd('/')}/api/v3/series?tvdbId={Uri.EscapeDataString(tvdbId)}";
                using var req = new HttpRequestMessage(HttpMethod.Get, sUrl);
                req.Headers.TryAddWithoutValidation("X-Api-Key", config.SonarrApiKey.Trim());
                using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in doc.RootElement.EnumerateArray())
                        {
                            if (el.TryGetProperty("id", out var idProp))
                            {
                                var delUrl = $"{config.SonarrUrl.TrimEnd('/')}/api/v3/series/{idProp}?deleteFiles=false";
                                using var delReq = new HttpRequestMessage(HttpMethod.Delete, delUrl);
                                delReq.Headers.TryAddWithoutValidation("X-Api-Key", config.SonarrApiKey.Trim());
                                await http.SendAsync(delReq, cancellationToken).ConfigureAwait(false);
                            }
                        }
                    }
                }
            }
            else if (string.Equals(mediaType, "movie", StringComparison.OrdinalIgnoreCase) &&
                     !string.IsNullOrWhiteSpace(tmdbId) &&
                     !string.IsNullOrWhiteSpace(config.RadarrUrl) &&
                     !string.IsNullOrWhiteSpace(config.RadarrApiKey))
            {
                var rUrl = $"{config.RadarrUrl.TrimEnd('/')}/api/v3/movie?tmdbId={Uri.EscapeDataString(tmdbId)}";
                using var req = new HttpRequestMessage(HttpMethod.Get, rUrl);
                req.Headers.TryAddWithoutValidation("X-Api-Key", config.RadarrApiKey.Trim());
                using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in doc.RootElement.EnumerateArray())
                        {
                            if (el.TryGetProperty("id", out var idProp))
                            {
                                var delUrl = $"{config.RadarrUrl.TrimEnd('/')}/api/v3/movie/{idProp}?deleteFiles=false";
                                using var delReq = new HttpRequestMessage(HttpMethod.Delete, delUrl);
                                delReq.Headers.TryAddWithoutValidation("X-Api-Key", config.RadarrApiKey.Trim());
                                await http.SendAsync(delReq, cancellationToken).ConfigureAwait(false);
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not clean up Arr entry after Emby interception");
        }
    }

    [HttpGet("stream/{embyItemId}")]
    [HttpGet("stream/{embyItemId}/{filename}")]
    [HttpHead("stream/{embyItemId}")]
    [HttpHead("stream/{embyItemId}/{filename}")]
    [AllowAnonymous]
    public async Task<ActionResult> StreamEmbyItem(
        [FromRoute] string embyItemId,
        [FromRoute] string? filename = null,
        [FromQuery] bool proxy = false,
        [FromQuery] string? profileId = null,
        [FromQuery] string? mediaSourceId = null,
        CancellationToken cancellationToken = default)
    {
        using var client = CreateClient();
        var profiles = Config.GetEffectiveServerProfiles(includeDisabled: true);
        var profile = !string.IsNullOrWhiteSpace(profileId)
            ? profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase))
            : profiles.FirstOrDefault();

        var isSilo = profile?.GetEffectiveServerType() == RemoteServerType.Silo;
        var streamTarget = profile != null
            ? await client.ResolveStreamTargetAsync(profile, embyItemId, mediaSourceId, cancellationToken).ConfigureAwait(false)
            : null;

        string targetUrl;
        string activeToken;
        string? siloProfileId = null;

        if (streamTarget != null)
        {
            targetUrl = streamTarget.Value.Url;
            activeToken = streamTarget.Value.Token;
            siloProfileId = streamTarget.Value.SiloProfileId;
        }
        else
        {
            var (baseUrl, token, _, _) = profile != null
                ? await client.EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false)
                : await client.EnsureAuthenticatedAsync(null, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
            {
                return NotFound("Remote server not configured");
            }

            targetUrl = client.GetDirectStreamUrl(baseUrl, embyItemId, token, profile?.GetEffectiveServerType(), mediaSourceId);
            activeToken = token;
        }

        if (!proxy && !isSilo && Config.UseDirectEmbyStreamUrls)
        {
            if (profile != null && !await client.CheckServerHealthAsync(profile, cancellationToken).ConfigureAwait(false))
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, $"Remote server '{profile.Name}' is currently offline or unreachable.");
            }

            return Redirect(targetUrl);
        }

        try
        {
            HttpResponseMessage? resp = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, targetUrl);
                if (isSilo)
                {
                    SiloApiAdapter.PrepareHeaders(req, activeToken, siloProfileId);
                }

                if (Request.Headers.TryGetValue("Range", out var rangeHeader))
                {
                    req.Headers.TryAddWithoutValidation("Range", rangeHeader.ToArray());
                }

                resp = await client.HttpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if ((resp.StatusCode == System.Net.HttpStatusCode.Unauthorized || resp.StatusCode == System.Net.HttpStatusCode.Forbidden) &&
                    attempt == 0 && profile != null)
                {
                    resp.Dispose();
                    resp = null;
                    var refreshed = await client.EnsureAuthenticatedAsync(profile, null, cancellationToken, forceReauth: true).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(refreshed.Token))
                    {
                        if (isSilo)
                        {
                            var reTarget = await client.ResolveStreamTargetAsync(profile, embyItemId, mediaSourceId, cancellationToken).ConfigureAwait(false);
                            if (reTarget != null)
                            {
                                targetUrl = reTarget.Value.Url;
                                activeToken = reTarget.Value.Token;
                                siloProfileId = reTarget.Value.SiloProfileId;
                                continue;
                            }
                        }
                        else
                        {
                            targetUrl = client.GetDirectStreamUrl(refreshed.BaseUrl, embyItemId, refreshed.Token, profile.GetEffectiveServerType(), mediaSourceId);
                            activeToken = refreshed.Token;
                            continue;
                        }
                    }
                }
                break;
            }

            if (resp == null)
            {
                return StatusCode(StatusCodes.Status502BadGateway, "Upstream stream unavailable.");
            }

            using (resp)
            {
                Response.StatusCode = (int)resp.StatusCode;

                if (resp.Content.Headers.ContentRange != null)
                {
                    Response.Headers["Content-Range"] = resp.Content.Headers.ContentRange.ToString();
                }

                if (resp.Content.Headers.ContentLength.HasValue)
                {
                    Response.ContentLength = resp.Content.Headers.ContentLength.Value;
                }

                Response.Headers["Accept-Ranges"] = "bytes";
                Response.ContentType = resp.Content.Headers.ContentType?.ToString() ?? "video/x-matroska";

                if (!HttpMethods.IsHead(Request.Method))
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    await stream.CopyToAsync(Response.Body, 262144, cancellationToken).ConfigureAwait(false);
                }

                return new EmptyResult();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            if (profile != null)
            {
                profile.IsOnline = false;
                profile.LastError = ex.Message;
            }
            _logger.LogWarning(ex, "Remote stream failed for item {ItemId} on {Server}", embyItemId, profile?.Name ?? "default");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, $"Remote server '{profile?.Name ?? "Remote"}' is currently unreachable.");
        }
    }

    [HttpPost("seerr/test")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> TestSeerrConnection(
        [FromBody] SeerrTestRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.SeerrUrl))
        {
            return BadRequest(new { ok = false, error = "Seerr URL is required." });
        }

        using var client = CreateClient();
        var seerrOk = false;
        var seerrDetails = string.Empty;

        try
        {
            var sUrl = $"{request.SeerrUrl.Trim().TrimEnd('/')}/api/v1/status";
            using var sReq = new HttpRequestMessage(HttpMethod.Get, sUrl);
            if (!string.IsNullOrWhiteSpace(request.SeerrApiKey))
            {
                sReq.Headers.TryAddWithoutValidation("X-Api-Key", request.SeerrApiKey.Trim());
            }
            using var sResp = await client.HttpClient.SendAsync(sReq, cancellationToken).ConfigureAwait(false);
            if (sResp.IsSuccessStatusCode)
            {
                seerrOk = true;
                var json = await sResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                var version = doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : "online";
                seerrDetails = $"Connected (v{version})";
            }
            else if (sResp.StatusCode == System.Net.HttpStatusCode.Unauthorized || sResp.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                seerrDetails = $"Unauthorized (HTTP {(int)sResp.StatusCode}) - Check API Key";
            }
            else
            {
                seerrDetails = $"HTTP {(int)sResp.StatusCode}";
            }
        }
        catch (Exception ex)
        {
            seerrDetails = $"Unreachable: {ex.Message}";
        }

        string? sonarrDetails = null;
        if (!string.IsNullOrWhiteSpace(request.SonarrUrl))
        {
            try
            {
                var sonUrl = $"{request.SonarrUrl.Trim().TrimEnd('/')}/api/v3/system/status";
                using var req = new HttpRequestMessage(HttpMethod.Get, sonUrl);
                if (!string.IsNullOrWhiteSpace(request.SonarrApiKey))
                {
                    req.Headers.TryAddWithoutValidation("X-Api-Key", request.SonarrApiKey.Trim());
                }
                using var resp = await client.HttpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
                sonarrDetails = resp.IsSuccessStatusCode ? "Connected" : $"HTTP {(int)resp.StatusCode}";
            }
            catch (Exception ex)
            {
                sonarrDetails = $"Unreachable ({ex.Message})";
            }
        }

        string? radarrDetails = null;
        if (!string.IsNullOrWhiteSpace(request.RadarrUrl))
        {
            try
            {
                var radUrl = $"{request.RadarrUrl.Trim().TrimEnd('/')}/api/v3/system/status";
                using var req = new HttpRequestMessage(HttpMethod.Get, radUrl);
                if (!string.IsNullOrWhiteSpace(request.RadarrApiKey))
                {
                    req.Headers.TryAddWithoutValidation("X-Api-Key", request.RadarrApiKey.Trim());
                }
                using var resp = await client.HttpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
                radarrDetails = resp.IsSuccessStatusCode ? "Connected" : $"HTTP {(int)resp.StatusCode}";
            }
            catch (Exception ex)
            {
                radarrDetails = $"Unreachable ({ex.Message})";
            }
        }

        return Ok(new
        {
            ok = seerrOk,
            seerr = seerrDetails,
            sonarr = sonarrDetails,
            radarr = radarrDetails
        });
    }

    [HttpGet("sections/{sectionId}")]
    public async Task<ActionResult> GetHomeSectionItems(
        [FromRoute] string sectionId,
        [FromQuery] string? userId = null,
        CancellationToken cancellationToken = default)
    {
        if (_virtualStore == null)
        {
            return Ok(new QueryResult<BaseItemDto>(Array.Empty<BaseItemDto>()));
        }

        using var client = CreateClient();
        var (baseUrl, token, _, srvId) = await client.EnsureAuthenticatedAsync(userId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
        {
            return Ok(new QueryResult<BaseItemDto>(Array.Empty<BaseItemDto>()));
        }

        var items = sectionId switch
        {
            "latest-movies" => await client.GetItemsAsync("Movie", limit: 20, sortBy: "DateCreated", sortOrder: "Descending", jellyfinUserOrId: userId, cancellationToken: cancellationToken).ConfigureAwait(false),
            "latest-series" => await client.GetItemsAsync("Series", limit: 20, sortBy: "DateCreated", sortOrder: "Descending", jellyfinUserOrId: userId, cancellationToken: cancellationToken).ConfigureAwait(false),
            "continue" => await client.GetItemsAsync("Movie,Episode", limit: 20, sortBy: "DatePlayed", sortOrder: "Descending", filters: "IsResumable", jellyfinUserOrId: userId, cancellationToken: cancellationToken).ConfigureAwait(false),
            _ => new List<Models.EmbyItemDto>()
        };

        var config = Config;
        var dtos = items.Select(i => _virtualStore.ToBaseItemDto(_virtualStore.Register(i), config, srvId)).ToArray();
        return Ok(new QueryResult<BaseItemDto>(dtos));
    }

    [HttpGet("servers/status")]
    public async Task<ActionResult> GetServersStatus(
        [FromQuery] bool check = false,
        CancellationToken cancellationToken = default)
    {
        var profiles = Config.GetEffectiveServerProfiles(includeDisabled: true);
        if (check)
        {
            using var client = CreateClient();
            foreach (var p in profiles.Where(p => p.Enabled))
            {
                await client.CheckServerHealthAsync(p, cancellationToken).ConfigureAwait(false);
            }
            Plugin.Instance?.SaveConfiguration();
        }

        return Ok(new
        {
            enablePosterBadges = Config.EnablePosterBadges,
            servers = profiles.Select(p => new
            {
                id = p.Id,
                name = p.Name,
                badgeName = p.GetEffectiveBadgeName(),
                serverType = p.GetEffectiveServerType().ToString(),
                libraryMode = p.LibraryMode.ToString(),
                enabled = p.Enabled,
                isOnline = p.IsOnline,
                lastHealthCheckUtc = p.LastHealthCheckUtc,
                lastSyncUtc = p.LastSyncUtc,
                lastAuthUtc = p.LastAuthUtc,
                lastError = p.LastError
            }).ToArray()
        });
    }

    [HttpPost("quickconnect/initiate")]
    public async Task<ActionResult> InitiateQuickConnect(
        [FromBody] QuickConnectInitiateRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!ControllerAuthHelper.TryGetCaller(User, _userManager, out var caller) || caller == null || !caller.IsAdmin)
        {
            return Forbid();
        }

        if (string.IsNullOrWhiteSpace(request.ServerUrl))
        {
            return BadRequest(new { ok = false, error = "ServerUrl is required." });
        }

        using var client = CreateClient();
        var res = await client.InitiateQuickConnectAsync(request.ServerUrl, cancellationToken).ConfigureAwait(false);
        if (res == null || string.IsNullOrWhiteSpace(res.Secret))
        {
            return BadRequest(new { ok = false, error = "Quick Connect is not enabled or unreachable on remote server." });
        }

        return Ok(new { ok = true, secret = res.Secret, code = res.Code });
    }

    [HttpPost("quickconnect/finish")]
    public async Task<ActionResult> FinishQuickConnect(
        [FromBody] QuickConnectFinishRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!ControllerAuthHelper.TryGetCaller(User, _userManager, out var caller) || caller == null || !caller.IsAdmin)
        {
            return Forbid();
        }

        if (string.IsNullOrWhiteSpace(request.ServerUrl) || string.IsNullOrWhiteSpace(request.Secret))
        {
            return BadRequest(new { ok = false, error = "ServerUrl and Secret are required." });
        }

        using var client = CreateClient();
        var auth = await client.AuthenticateWithQuickConnectAsync(request.ServerUrl, request.Secret, cancellationToken).ConfigureAwait(false);
        if (auth == null || string.IsNullOrWhiteSpace(auth.AccessToken))
        {
            return StatusCode(StatusCodes.Status401Unauthorized, new { ok = false, error = "Quick Connect code not yet approved on remote server." });
        }

        if (!string.IsNullOrWhiteSpace(request.ProfileId))
        {
            var profile = Config.ServerProfiles?.FirstOrDefault(p => string.Equals(p.Id, request.ProfileId, StringComparison.OrdinalIgnoreCase));
            if (profile != null)
            {
                profile.ServerType = RemoteServerType.Jellyfin;
                profile.DetectedServerType = RemoteServerType.Jellyfin;
                profile.ApiKey = auth.AccessToken;
                profile.UserId = auth.User?.Id ?? string.Empty;
                profile.ServerId = auth.ServerId;
                profile.LastAuthUtc = DateTime.UtcNow;
                profile.IsOnline = true;
                profile.LastError = string.Empty;
                Plugin.Instance?.SaveConfiguration();
            }
        }

        return Ok(new
        {
            ok = true,
            accessToken = auth.AccessToken,
            userId = auth.User?.Id,
            userName = auth.User?.Name,
            serverId = auth.ServerId
        });
    }

    [HttpGet("calendar")]
    public async Task<ActionResult> GetUpcomingCalendar(
        [FromQuery] int limit = 40,
        CancellationToken cancellationToken = default)
    {
        var profiles = Config.GetEffectiveServerProfiles().Where(p => p.IsOnline).ToList();
        using var client = CreateClient();
        var results = new List<object>();

        foreach (var profile in profiles)
        {
            var upcoming = await client.GetUpcomingEpisodesAsync(profile, limit, cancellationToken).ConfigureAwait(false);
            foreach (var ep in upcoming)
            {
                results.Add(new
                {
                    serverId = profile.Id,
                    serverName = profile.Name,
                    badgeName = profile.GetEffectiveBadgeName(),
                    id = ep.Id,
                    name = ep.Name,
                    seriesName = ep.SeriesName,
                    seasonNumber = ep.ParentIndexNumber,
                    episodeNumber = ep.IndexNumber,
                    premiereDate = ep.PremiereDate,
                    overview = ep.Overview
                });
            }
        }

        return Ok(new { items = results });
    }
}

public class SeerrTestRequest
{
    public string? SeerrUrl { get; set; }
    public string? SeerrApiKey { get; set; }
    public string? SonarrUrl { get; set; }
    public string? SonarrApiKey { get; set; }
    public string? RadarrUrl { get; set; }
    public string? RadarrApiKey { get; set; }
}

public class EmbyAuthTestRequest
{
    public string ServerUrl { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string? Password { get; set; }
    public string? JellyfinUser { get; set; }
    public string? JellyfinUserId { get; set; }
    public string? ProfileId { get; set; }
    public RemoteServerType? ServerType { get; set; }
}

public class QuickConnectInitiateRequest
{
    public string ServerUrl { get; set; } = string.Empty;
}

public class QuickConnectFinishRequest
{
    public string ServerUrl { get; set; } = string.Empty;
    public string Secret { get; set; } = string.Empty;
    public string? ProfileId { get; set; }
}

using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Jellyfin.Plugin.Emby.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Controllers;

[ApiController]
[Authorize]
[Route("api/embyPlugin")]
public class EmbyTransferController : ControllerBase
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly EmbyMultiServerCoordinator _coordinator;
    private readonly EmbyTransferService _transferService;
    private readonly IUserManager? _userManager;

    public EmbyTransferController(
        IHttpClientFactory httpClientFactory,
        ILoggerFactory loggerFactory,
        EmbyMultiServerCoordinator coordinator,
        EmbyTransferService transferService,
        IUserManager? userManager = null)
    {
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
        _coordinator = coordinator;
        _transferService = transferService;
        _userManager = userManager;
    }

    private bool IsAdminCaller()
        => ControllerAuthHelper.TryGetCaller(User, _userManager, out var caller) && caller != null && caller.IsAdmin;

    [HttpGet("servers")]
    public ActionResult GetServers()
    {
        if (!IsAdminCaller())
        {
            return Forbid();
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var profiles = config.GetEffectiveServerProfiles(includeDisabled: true).Select(p => new
        {
            p.Id,
            p.Name,
            p.Enabled,
            p.Priority,
            ServerType = p.ServerType.ToString(),
            DetectedServerType = p.DetectedServerType.ToString(),
            EffectiveServerType = p.GetEffectiveServerType().ToString(),
            LibraryMode = p.LibraryMode.ToString(),
            BadgeName = p.GetEffectiveBadgeName(),
            MoviesLibraryName = p.GetEffectiveMoviesLibraryName(),
            SeriesLibraryName = p.GetEffectiveSeriesLibraryName(),
            p.ReauthenticateIntervalDays,
            p.MinReleaseYear,
            p.IncludeUnknownYear,
            p.IsOnline,
            p.LastAuthUtc,
            p.LastError,
            p.ServerUrl,
            p.Username,
            HasPassword = !string.IsNullOrWhiteSpace(p.Password),
            HasApiKey = !string.IsNullOrWhiteSpace(p.ApiKey),
            p.UserId,
            p.ServerId,
            p.SyncMode,
            EffectiveSyncMode = config.GetEffectiveSyncMode(p).ToString(),
            p.EnableLibraryFederation,
            p.ProxyStreams,
            p.EnablePlayheadSync,
            p.EnableFavoriteSync,
            p.ApiRequestDelayMs,
            p.LastSyncUtc,
            p.LastSyncItemCount,
            p.ExcludedLibraries,
            p.IncludedLibraries
        });

        return Ok(new
        {
            DefaultSyncMode = config.DefaultSyncMode.ToString(),
            config.MaxConcurrentDownloads,
            config.DownloadBandwidthLimitKbps,
            config.AutoRemoveStrmOnDownload,
            Servers = profiles
        });
    }

    [HttpPost("servers")]
    public ActionResult SaveServers([FromBody] SaveServersRequest request)
    {
        if (!IsAdminCaller())
        {
            return Forbid();
        }

        if (Plugin.Instance == null)
        {
            return StatusCode(500, new { Error = "Plugin instance unavailable." });
        }

        var config = Plugin.Instance.Configuration;
        if (request.DefaultSyncMode.HasValue)
        {
            config.DefaultSyncMode = request.DefaultSyncMode.Value;
        }

        if (request.MaxConcurrentDownloads.HasValue)
        {
            config.MaxConcurrentDownloads = Math.Clamp(request.MaxConcurrentDownloads.Value, 1, 8);
        }

        if (request.DownloadBandwidthLimitKbps.HasValue)
        {
            config.DownloadBandwidthLimitKbps = Math.Max(0, request.DownloadBandwidthLimitKbps.Value);
        }

        if (request.AutoRemoveStrmOnDownload.HasValue)
        {
            config.AutoRemoveStrmOnDownload = request.AutoRemoveStrmOnDownload.Value;
        }

        if (request.Servers != null)
        {
            var existingById = (config.ServerProfiles ?? new List<EmbyServerProfile>())
                .ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);

            var updated = new List<EmbyServerProfile>();
            foreach (var dto in request.Servers)
            {
                if (string.IsNullOrWhiteSpace(dto.ServerUrl))
                {
                    continue;
                }

                existingById.TryGetValue(dto.Id ?? string.Empty, out var prev);
                updated.Add(new EmbyServerProfile
                {
                    Id = string.IsNullOrWhiteSpace(dto.Id) ? Guid.NewGuid().ToString("N") : dto.Id,
                    Name = string.IsNullOrWhiteSpace(dto.Name) ? dto.ServerUrl.Trim() : dto.Name.Trim(),
                    Enabled = dto.Enabled,
                    Priority = dto.Priority,
                    ServerType = dto.ServerType ?? prev?.ServerType ?? RemoteServerType.Auto,
                    DetectedServerType = prev?.DetectedServerType ?? RemoteServerType.Auto,
                    LibraryMode = dto.LibraryMode ?? prev?.LibraryMode ?? ProfileLibraryMode.Dedicated,
                    BadgeName = dto.BadgeName ?? prev?.BadgeName ?? string.Empty,
                    MoviesLibraryName = dto.MoviesLibraryName ?? prev?.MoviesLibraryName ?? string.Empty,
                    SeriesLibraryName = dto.SeriesLibraryName ?? prev?.SeriesLibraryName ?? string.Empty,
                    ReauthenticateIntervalDays = dto.ReauthenticateIntervalDays ?? prev?.ReauthenticateIntervalDays ?? 3,
                    MinReleaseYear = dto.MinReleaseYear ?? prev?.MinReleaseYear ?? 0,
                    IncludeUnknownYear = dto.IncludeUnknownYear ?? prev?.IncludeUnknownYear ?? true,
                    ServerUrl = dto.ServerUrl.Trim().TrimEnd('/'),
                    Username = dto.Username ?? prev?.Username ?? string.Empty,
                    Password = !string.IsNullOrWhiteSpace(dto.Password) ? dto.Password : (prev?.Password ?? string.Empty),
                    ApiKey = !string.IsNullOrWhiteSpace(dto.ApiKey) ? dto.ApiKey : (prev?.ApiKey ?? string.Empty),
                    UserId = !string.IsNullOrWhiteSpace(dto.UserId) ? dto.UserId : (prev?.UserId ?? string.Empty),
                    ServerId = !string.IsNullOrWhiteSpace(dto.ServerId) ? dto.ServerId : (prev?.ServerId ?? string.Empty),
                    SyncMode = dto.SyncMode,
                    EnableLibraryFederation = dto.EnableLibraryFederation,
                    ProxyStreams = dto.ProxyStreams ?? prev?.ProxyStreams ?? false,
                    EnablePlayheadSync = dto.EnablePlayheadSync,
                    EnableFavoriteSync = dto.EnableFavoriteSync,
                    ApiRequestDelayMs = dto.ApiRequestDelayMs > 0 ? dto.ApiRequestDelayMs : 50,
                    LastSyncUtc = prev?.LastSyncUtc,
                    LastSyncItemCount = prev?.LastSyncItemCount ?? 0,
                    LastAuthUtc = prev?.LastAuthUtc,
                    IsOnline = prev?.IsOnline ?? true,
                    LastHealthCheckUtc = prev?.LastHealthCheckUtc,
                    LastError = prev?.LastError ?? string.Empty,
                    SiloProfileId = prev?.SiloProfileId ?? string.Empty,
                    RefreshToken = prev?.RefreshToken ?? string.Empty,
                    ExcludedLibraries = dto.ExcludedLibraries ?? prev?.ExcludedLibraries ?? new List<string>(),
                    IncludedLibraries = dto.IncludedLibraries ?? prev?.IncludedLibraries ?? new List<string>(),
                    UserAccounts = prev?.UserAccounts ?? new List<EmbyUserAccountEntry>()
                });
            }

            config.ServerProfiles = updated;
        }

        Plugin.Instance.SaveConfiguration();
        return Ok(new { Saved = true, Count = config.ServerProfiles.Count });
    }

    [HttpPost("servers/test")]
    public async Task<ActionResult> TestServerProfile(
        [FromBody] TestServerProfileRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!IsAdminCaller())
        {
            return Forbid();
        }

        if (string.IsNullOrWhiteSpace(request.ServerUrl) || string.IsNullOrWhiteSpace(request.Username))
        {
            return BadRequest(new { Connected = false, Error = "ServerUrl and Username are required." });
        }

        using var client = new EmbyApiClient(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());
        var auth = await client.AuthenticateByNameAsync(request.ServerUrl, request.Username, request.Password ?? string.Empty, RemoteServerType.Auto, cancellationToken).ConfigureAwait(false);
        if (auth == null || string.IsNullOrWhiteSpace(auth.AccessToken))
        {
            return Ok(new { Connected = false, Error = "Authentication failed." });
        }

        return Ok(new
        {
            Connected = true,
            AccessToken = auth.AccessToken,
            UserId = auth.User?.Id ?? string.Empty,
            ServerId = auth.ServerId
        });
    }

    [HttpGet("transfers")]
    public ActionResult GetTransfers()
    {
        if (!IsAdminCaller())
        {
            return Forbid();
        }

        return Ok(new { Jobs = _transferService.GetJobs(), Stats = _transferService.GetStats() });
    }

    [HttpGet("transfers/stats")]
    public ActionResult GetTransferStats()
    {
        if (!IsAdminCaller())
        {
            return Forbid();
        }

        return Ok(_transferService.GetStats());
    }

    [HttpGet("collections")]
    public async Task<ActionResult> GetCollections(
        [FromQuery] string? serverId = null,
        [FromQuery] string? type = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsAdminCaller())
        {
            return Forbid();
        }

        var profile = _coordinator.ResolveProfile(serverId);
        if (profile == null)
        {
            return NotFound(new { Error = "Emby server profile not found." });
        }

        using var client = new EmbyApiClient(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());
        var items = await client.GetCollectionsAsync(profile, type, cancellationToken).ConfigureAwait(false);
        return Ok(new
        {
            ServerProfileId = profile.Id,
            ServerName = profile.Name,
            Collections = items.Select(i => new { i.Id, i.Name, i.Type, i.Overview, i.ProductionYear })
        });
    }

    [HttpPost("transfers/enqueue-collection")]
    public async Task<ActionResult> EnqueueCollection(
        [FromBody] EnqueueCollectionRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!IsAdminCaller())
        {
            return Forbid();
        }

        var (enqueuedCount, skippedOwnedCount, jobs) = await _transferService.EnqueueCollectionAsync(request, cancellationToken).ConfigureAwait(false);
        return Ok(new
        {
            EnqueuedCount = enqueuedCount,
            SkippedOwnedCount = skippedOwnedCount,
            Jobs = jobs
        });
    }

    [HttpPost("transfers/enqueue")]
    public async Task<ActionResult> EnqueueTransfer(
        [FromBody] EnqueueTransferRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!IsAdminCaller())
        {
            return Forbid();
        }

        var job = await _transferService.EnqueueByEmbyItemAsync(request, cancellationToken).ConfigureAwait(false);
        if (job == null)
        {
            return NotFound(new { Error = "Emby item or server profile not found." });
        }

        return Ok(new { Enqueued = true, Job = job });
    }

    [HttpPost("transfers/{jobId}/cancel")]
    public ActionResult CancelTransfer(string jobId)
    {
        if (!IsAdminCaller())
        {
            return Forbid();
        }

        return _transferService.CancelJob(jobId) ? Ok(new { Cancelled = true }) : NotFound();
    }

    [HttpPost("transfers/{jobId}/retry")]
    public ActionResult RetryTransfer(string jobId)
    {
        if (!IsAdminCaller())
        {
            return Forbid();
        }

        return _transferService.RetryJob(jobId) ? Ok(new { Retried = true }) : NotFound();
    }

    [HttpPost("transfers/clear")]
    public ActionResult ClearCompletedTransfers()
    {
        if (!IsAdminCaller())
        {
            return Forbid();
        }

        var removed = _transferService.ClearCompleted();
        return Ok(new { Removed = removed });
    }
}

public class SaveServersRequest
{
    public EmbySyncMode? DefaultSyncMode { get; set; }
    public int? MaxConcurrentDownloads { get; set; }
    public int? DownloadBandwidthLimitKbps { get; set; }
    public bool? AutoRemoveStrmOnDownload { get; set; }
    public List<ServerProfileDto>? Servers { get; set; }
}

public class ServerProfileDto
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public bool Enabled { get; set; } = true;
    public int Priority { get; set; } = 10;
    public string ServerUrl { get; set; } = string.Empty;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? ApiKey { get; set; }
    public string? UserId { get; set; }
    public string? ServerId { get; set; }
    public EmbySyncMode? SyncMode { get; set; }
    public bool EnableLibraryFederation { get; set; } = true;
    public bool? ProxyStreams { get; set; }
    public bool EnablePlayheadSync { get; set; }
    public bool EnableFavoriteSync { get; set; }
    public int ApiRequestDelayMs { get; set; } = 50;
    public RemoteServerType? ServerType { get; set; }
    public ProfileLibraryMode? LibraryMode { get; set; }
    public string? BadgeName { get; set; }
    public string? MoviesLibraryName { get; set; }
    public string? SeriesLibraryName { get; set; }
    public int? ReauthenticateIntervalDays { get; set; }
    public int? MinReleaseYear { get; set; }
    public bool? IncludeUnknownYear { get; set; }
    public List<string>? ExcludedLibraries { get; set; }
    public List<string>? IncludedLibraries { get; set; }
}

public class TestServerProfileRequest
{
    public string ServerUrl { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string? Password { get; set; }
}

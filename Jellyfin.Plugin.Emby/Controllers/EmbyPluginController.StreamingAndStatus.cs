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


public partial class EmbyPluginController
{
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

        var shouldProxy = proxy || isSilo || (profile?.ProxyStreams == true) || !Config.UseDirectEmbyStreamUrls;
        if (!shouldProxy)
        {
            if (profile != null && !await client.CheckServerHealthAsync(profile, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogWarning("Health check failed for {Server} ({ItemId}); falling back to stream proxy.", LogSanitizer.Sanitize(profile.Name), LogSanitizer.Sanitize(embyItemId));
            }
            else if (!IsAllowedStreamRedirectUrl(targetUrl, profile, profiles, Config.GetNormalizedEmbyServerUrl(), out var safeRedirectUri))
            {
                _logger.LogWarning("Disallowed redirect target for {ItemId} on {Server}.", LogSanitizer.Sanitize(embyItemId), LogSanitizer.Sanitize(profile?.Name ?? "default"));
                return BadRequest("Disallowed remote stream redirect target.");
            }
            else
            {
                return Redirect(safeRedirectUri.AbsoluteUri);
            }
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
                if (!resp.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Upstream stream HTTP {StatusCode} for {ItemId} on {Server}.", (int)resp.StatusCode, LogSanitizer.Sanitize(embyItemId), LogSanitizer.Sanitize(profile?.Name ?? "default"));
                }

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
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException)
        {
            if (profile != null)
            {
                profile.IsOnline = false;
                profile.LastError = ex.Message;
            }
            _logger.LogWarning(ex, "Remote stream failed for item {ItemId} on {Server}", LogSanitizer.Sanitize(embyItemId), LogSanitizer.Sanitize(profile?.Name ?? "default"));
            return StatusCode(StatusCodes.Status503ServiceUnavailable, $"Remote server '{profile?.Name ?? "Remote"}' is currently unreachable.");
        }
    }

    private static bool IsAllowedStreamRedirectUrl(
        string? targetUrl,
        EmbyServerProfile? selectedProfile,
        IReadOnlyList<EmbyServerProfile> profiles,
        string legacyServerUrl,
        out Uri safeUri)
    {
        safeUri = null!;
        if (string.IsNullOrWhiteSpace(targetUrl) ||
            !Uri.TryCreate(targetUrl, UriKind.Absolute, out var candidate) ||
            (candidate.Scheme != Uri.UriSchemeHttp && candidate.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(candidate.UserInfo))
        {
            return false;
        }

        static bool MatchesOrigin(Uri uri, string? allowedBase)
        {
            if (string.IsNullOrWhiteSpace(allowedBase) || !Uri.TryCreate(allowedBase, UriKind.Absolute, out var allowed))
            {
                return false;
            }

            return string.Equals(uri.Scheme, allowed.Scheme, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(uri.Host, allowed.Host, StringComparison.OrdinalIgnoreCase) &&
                   uri.Port == allowed.Port;
        }

        var allowedHit = selectedProfile != null
            ? MatchesOrigin(candidate, selectedProfile.GetNormalizedUrl())
            : MatchesOrigin(candidate, legacyServerUrl) || profiles.Any(p => MatchesOrigin(candidate, p.GetNormalizedUrl()));

        if (!allowedHit)
        {
            return false;
        }

        safeUri = candidate;
        return true;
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
        var seerrCheck = await SeerrClientHelper.TestConnectionAsync(client.HttpClient, request.SeerrUrl, request.SeerrApiKey, cancellationToken).ConfigureAwait(false);
        var seerrOk = seerrCheck.Ok;
        var seerrDetails = seerrCheck.Details;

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
            authenticated = seerrCheck.Authenticated,
            jellyfinTarget = seerrCheck.JellyfinTarget,
            warning = seerrCheck.Warning,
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


public class SeerrTestRequest {
    public string? SeerrUrl { get; set; }
    public string? SeerrApiKey { get; set; }
    public string? SonarrUrl { get; set; }
    public string? SonarrApiKey { get; set; }
    public string? RadarrUrl { get; set; }
    public string? RadarrApiKey { get; set; }
}

public class EmbyAuthTestRequest {
    public string ServerUrl { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string? Password { get; set; }
    public string? JellyfinUser { get; set; }
    public string? JellyfinUserId { get; set; }
    public string? ProfileId { get; set; }
    public RemoteServerType? ServerType { get; set; }
}
public class QuickConnectInitiateRequest { public string ServerUrl { get; set; } = string.Empty; }
public class QuickConnectFinishRequest { public string ServerUrl { get; set; } = string.Empty; public string Secret { get; set; } = string.Empty; public string? ProfileId { get; set; } }

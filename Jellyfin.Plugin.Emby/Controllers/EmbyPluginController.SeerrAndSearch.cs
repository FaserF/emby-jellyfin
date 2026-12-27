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
            if (!string.IsNullOrWhiteSpace(requestId))
            {
                await SeerrClientHelper.CancelRequestAsync(client.HttpClient, config.SeerrUrl, config.SeerrApiKey, requestId, _logger, cancellationToken).ConfigureAwait(false);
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

}

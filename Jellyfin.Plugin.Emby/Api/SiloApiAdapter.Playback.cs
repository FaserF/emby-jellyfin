using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Api;

internal sealed partial class SiloApiAdapter
{
    public async Task<EmbyItemDto?> GetItemAsync(
        EmbyServerProfile profile,
        string baseUrl,
        string token,
        string itemId,
        CancellationToken cancellationToken)
    {
        SiloCatalogItemDto? detail = null;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v2/catalog/items/{Uri.EscapeDataString(itemId)}");
            PrepareHeaders(req, token, profile.SiloProfileId);
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                detail = JsonSerializer.Deserialize<SiloCatalogItemDto>(json, _jsonOpts);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Silo catalog/items/{Id} failed", LogSanitizer.Sanitize(itemId));
        }

        SiloWatchResponseDto? watch = null;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v2/watch/{Uri.EscapeDataString(itemId)}");
            PrepareHeaders(req, token, profile.SiloProfileId);
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                watch = JsonSerializer.Deserialize<SiloWatchResponseDto>(json, _jsonOpts);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Silo watch/{Id} failed", LogSanitizer.Sanitize(itemId));
        }

        if (detail == null && watch == null)
        {
            return null;
        }

        var dto = detail != null
            ? MapCatalogItem(detail, profile.ServerId, baseUrl)
            : new EmbyItemDto { Id = itemId, ServerId = profile.ServerId, Type = itemId.StartsWith("episode-", StringComparison.OrdinalIgnoreCase) ? "Episode" : "Movie" };

        if (watch?.Versions != null && watch.Versions.Count > 0)
        {
            dto.MediaSources = watch.Versions.Select(v => MapVersionToMediaSource(v, dto.Name)).ToList();
            var firstVersion = watch.Versions[0];
            dto.Chapters = MapChaptersAndMarkers(firstVersion, watch.Credits);
        }

        return dto;
    }

    public async Task<string?> ResolveStreamUrlAsync(
        EmbyServerProfile profile,
        string baseUrl,
        string token,
        string itemId,
        string? mediaSourceId,
        CancellationToken cancellationToken)
    {
        var fileId = mediaSourceId;
        if (string.IsNullOrWhiteSpace(fileId))
        {
            var detail = await GetItemAsync(profile, baseUrl, token, itemId, cancellationToken).ConfigureAwait(false);
            fileId = detail?.MediaSources?.FirstOrDefault()?.Id;
        }

        if (string.IsNullOrWhiteSpace(fileId))
        {
            return null;
        }

        using var capReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v2/playback/capabilities");
        PrepareHeaders(capReq, token, profile.SiloProfileId);
        using var capResp = await _httpClient.SendAsync(capReq, cancellationToken).ConfigureAwait(false);
        if (!capResp.IsSuccessStatusCode)
        {
            return null;
        }

        var capJson = await capResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var cap = JsonSerializer.Deserialize<SiloPlaybackCapabilitiesDto>(capJson, _jsonOpts);
        if (cap == null || string.IsNullOrWhiteSpace(cap.InstallationId))
        {
            return null;
        }

        var payload = new
        {
            file_id = fileId,
            installation_id = cap.InstallationId,
            profile_id = profile.SiloProfileId,
            protocol_version = 3,
            playback_attempt_id = Guid.NewGuid().ToString(),
            quality_preference = "original",
            subtitle_fidelity_preference = "preserve",
            client_features = new[] { "header_authenticated_media_v1" },
            client_capabilities = new
            {
                containers = new[] { "mkv", "mp4" },
                codecs_video = new[] { "h264", "hevc", "av1" },
                codecs_video_hardware = new[] { "h264", "hevc", "av1" },
                codecs_audio = new[] { "aac", "ac3", "eac3", "dts", "flac", "opus" },
                hdr = true,
                audio_evidence = "declared",
                video_evidence = "declared"
            },
            client_playback_context = new
            {
                app_version = "1.0.0",
                deliveries = new
                {
                    original_http = new
                    {
                        enabled = true,
                        supported_on_device = true,
                        auth_header_refresh = false,
                        containers = new[] { "mkv", "mp4" },
                        video_codecs = new[] { "h264", "hevc", "av1" },
                        audio_decode_codecs = new[] { "aac", "ac3", "eac3", "dts", "flac", "opus" },
                        audio_passthrough_codecs = new[] { "aac", "ac3", "eac3", "dts" },
                        subtitles = new
                        {
                            ass_styling = true,
                            embedded_bitmap = true,
                            embedded_text = true,
                            font_attachments = true,
                            sidecar_bitmap = true,
                            sidecar_text = true
                        },
                        features = Array.Empty<string>(),
                        transformations = Array.Empty<string>(),
                        validated_claims = Array.Empty<string>()
                    }
                },
                device = new { },
                form_factor = "desktop",
                output = new { },
                protocol_version = 3
            }
        };

        using var startReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v2/playback/start");
        PrepareHeaders(startReq, token, profile.SiloProfileId);
        startReq.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var startResp = await _httpClient.SendAsync(startReq, cancellationToken).ConfigureAwait(false);
        if (!startResp.IsSuccessStatusCode)
        {
            _logger.LogWarning("Silo playback/start failed with HTTP {Status} for file {FileId}", (int)startResp.StatusCode, LogSanitizer.Sanitize(fileId));
            return null;
        }

        var startJson = await startResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var start = JsonSerializer.Deserialize<SiloPlaybackStartResponseDto>(startJson, _jsonOpts);
        var relUrl = start?.PlaybackPlan?.Stream?.Url;
        if (string.IsNullOrWhiteSpace(relUrl))
        {
            return null;
        }

        return relUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? relUrl
            : $"{baseUrl.TrimEnd('/')}/{relUrl.TrimStart('/')}";
    }

    public async Task<bool> SetPlayedStatusAsync(
        string baseUrl,
        string token,
        string siloProfileId,
        string itemId,
        bool played,
        CancellationToken cancellationToken)
    {
        var method = played ? HttpMethod.Post : HttpMethod.Delete;
        using var req = new HttpRequestMessage(method, $"{baseUrl}/api/v2/watched/{Uri.EscapeDataString(itemId)}");
        PrepareHeaders(req, token, siloProfileId);
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    public async Task<bool> SetFavoriteStatusAsync(
        string baseUrl,
        string token,
        string siloProfileId,
        string itemId,
        bool isFavorite,
        CancellationToken cancellationToken)
    {
        var method = isFavorite ? HttpMethod.Put : HttpMethod.Delete;
        using var req = new HttpRequestMessage(method, $"{baseUrl}/api/v2/favorites/{Uri.EscapeDataString(itemId)}");
        PrepareHeaders(req, token, siloProfileId);
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    public async Task<bool> SyncProgressAsync(
        string baseUrl,
        string token,
        string siloProfileId,
        string itemId,
        long positionTicks,
        long? durationTicks,
        CancellationToken cancellationToken)
    {
        var posMs = Math.Max(0, positionTicks / TimeSpan.TicksPerMillisecond);
        var durMs = durationTicks.HasValue && durationTicks.Value > 0
            ? durationTicks.Value / TimeSpan.TicksPerMillisecond
            : posMs;
        var body = new
        {
            items = new[]
            {
                new
                {
                    media_item_id = itemId,
                    position_ms = posMs,
                    duration_ms = durMs,
                    force_overwrite = true
                }
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v2/sync/progress");
        PrepareHeaders(req, token, siloProfileId);
        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    public async Task<List<SiloProgressItemDto>> GetInProgressAsync(
        string baseUrl,
        string token,
        string siloProfileId,
        CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v2/progress?status=in_progress&limit=200");
        PrepareHeaders(req, token, siloProfileId);
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return new List<SiloProgressItemDto>();
        }

        var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<SiloProgressResponseDto>(json, _jsonOpts)?.Items ?? new List<SiloProgressItemDto>();
    }

    public async Task<List<SiloCatalogItemDto>> GetFavoritesAsync(
        string baseUrl,
        string token,
        string siloProfileId,
        CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v2/favorites?limit=200");
        PrepareHeaders(req, token, siloProfileId);
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return new List<SiloCatalogItemDto>();
        }

        var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<SiloFavoritesResponseDto>(json, _jsonOpts)?.Items ?? new List<SiloCatalogItemDto>();
    }

    private async Task<List<SiloSeasonDto>> GetSeasonsAsync(
        string baseUrl,
        string token,
        string siloProfileId,
        string seriesId,
        CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v2/catalog/series/{Uri.EscapeDataString(seriesId)}/seasons");
        PrepareHeaders(req, token, siloProfileId);
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return new List<SiloSeasonDto>();
        }

        var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<SiloSeasonsResponseDto>(json, _jsonOpts)?.Items ?? new List<SiloSeasonDto>();
    }

    private async Task<List<SiloEpisodeDto>> GetEpisodesAsync(
        string baseUrl,
        string token,
        string siloProfileId,
        string seriesId,
        int seasonNumber,
        CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v2/catalog/series/{Uri.EscapeDataString(seriesId)}/seasons/{seasonNumber}/episodes");
        PrepareHeaders(req, token, siloProfileId);
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return new List<SiloEpisodeDto>();
        }

        var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<SiloEpisodesResponseDto>(json, _jsonOpts)?.Items ?? new List<SiloEpisodeDto>();
    }

    private async Task EnrichMovieStreamsAsync(
        string baseUrl,
        string token,
        string? siloProfileId,
        List<EmbyItemDto> items,
        CancellationToken cancellationToken)
    {
        var movies = items
            .Where(i => string.Equals(i.Type, "Movie", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(i.Id) &&
                        (i.MediaSources == null || i.MediaSources.Count == 0))
            .ToList();
        if (movies.Count == 0)
        {
            return;
        }

        using var gate = new SemaphoreSlim(8, 8);
        var tasks = movies.Select(async movie =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v2/watch/{Uri.EscapeDataString(movie.Id)}");
                PrepareHeaders(req, token, siloProfileId);
                using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    return;
                }

                var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var watch = JsonSerializer.Deserialize<SiloWatchResponseDto>(json, _jsonOpts);
                if (watch?.Versions != null && watch.Versions.Count > 0)
                {
                    movie.MediaSources = watch.Versions
                        .Select(v => MapVersionToMediaSource(v, movie.Name))
                        .ToList();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Silo movie stream enrich failed for {Id}", movie.Id);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

}

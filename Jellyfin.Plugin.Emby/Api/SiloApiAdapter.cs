using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Api;

internal sealed class SiloApiAdapter
{
    private readonly HttpClient _httpClient;
    private readonly ILogger _logger;
    private readonly JsonSerializerOptions _jsonOpts;

    public SiloApiAdapter(HttpClient httpClient, ILogger logger, JsonSerializerOptions jsonOpts)
    {
        _httpClient = httpClient;
        _logger = logger;
        _jsonOpts = jsonOpts;
    }

    public static void PrepareHeaders(HttpRequestMessage req, string? token = null, string? siloProfileId = null)
    {
        if (!string.IsNullOrWhiteSpace(token))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (!string.IsNullOrWhiteSpace(siloProfileId))
        {
            req.Headers.TryAddWithoutValidation("X-Profile-Id", siloProfileId);
        }
    }

    public async Task<(bool Ok, PublicSystemInfoDto? Info, string Error)> CheckHealthAsync(
        string baseUrl,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/health");
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, null, $"HTTP {(int)resp.StatusCode}");
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var health = JsonSerializer.Deserialize<SiloHealthDto>(json, _jsonOpts);
            if (health == null || !string.Equals(health.ServerName, "Silo", StringComparison.OrdinalIgnoreCase))
            {
                return (false, null, "Not a Silo server");
            }

            var info = new PublicSystemInfoDto
            {
                Id = health.ServerId,
                ServerName = health.ServerName,
                ProductName = "Silo",
                Version = "v2"
            };
            return (true, info, string.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Silo health probe failed for {Url}", baseUrl);
            return (false, null, ex.Message);
        }
    }

    public async Task<EmbyAuthResponse?> AuthenticateAsync(
        string baseUrl,
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v2/auth/login");
            var payload = JsonSerializer.Serialize(new { username = username.Trim(), password });
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("Silo auth failed with HTTP {Status} on {Url}", (int)resp.StatusCode, baseUrl);
                return null;
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var auth = JsonSerializer.Deserialize<SiloAuthResponseDto>(json, _jsonOpts);
            if (auth == null || string.IsNullOrWhiteSpace(auth.AccessToken))
            {
                return null;
            }

            return new EmbyAuthResponse
            {
                AccessToken = auth.AccessToken,
                ServerId = auth.RefreshToken, // Carried temporarily if needed by caller; profile stores RefreshToken separately
                User = new EmbyUserDto
                {
                    Id = auth.User?.Id ?? string.Empty,
                    Name = auth.User?.Username ?? username.Trim()
                }
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error authenticating against Silo server {Url}", baseUrl);
            return null;
        }
    }

    public async Task<(string AccessToken, string RefreshToken, string UserId, string ProfileId, string ServerId)?> AuthenticateProfileAsync(
        EmbyServerProfile profile,
        string baseUrl,
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        SiloAuthResponseDto? auth = null;

        if (!string.IsNullOrWhiteSpace(profile.RefreshToken))
        {
            auth = await TryRefreshAsync(baseUrl, profile.RefreshToken, cancellationToken).ConfigureAwait(false);
        }

        if (auth == null && !string.IsNullOrWhiteSpace(username) && !string.IsNullOrWhiteSpace(password))
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v2/auth/login");
            var payload = JsonSerializer.Serialize(new { username = username.Trim(), password });
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                auth = JsonSerializer.Deserialize<SiloAuthResponseDto>(json, _jsonOpts);
            }
        }

        if (auth == null || string.IsNullOrWhiteSpace(auth.AccessToken))
        {
            return null;
        }

        var profileId = profile.SiloProfileId;
        if (string.IsNullOrWhiteSpace(profileId))
        {
            profileId = await ResolvePrimaryProfileIdAsync(baseUrl, auth.AccessToken, cancellationToken).ConfigureAwait(false);
        }

        var serverId = profile.ServerId;
        if (string.IsNullOrWhiteSpace(serverId))
        {
            var (_, info, _) = await CheckHealthAsync(baseUrl, cancellationToken).ConfigureAwait(false);
            serverId = info?.Id ?? string.Empty;
        }

        return (auth.AccessToken, auth.RefreshToken, auth.User?.Id ?? string.Empty, profileId, serverId);
    }

    private async Task<SiloAuthResponseDto?> TryRefreshAsync(
        string baseUrl,
        string refreshToken,
        CancellationToken cancellationToken)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v2/auth/refresh");
            req.Content = new StringContent(JsonSerializer.Serialize(new { refresh_token = refreshToken }), Encoding.UTF8, "application/json");
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<SiloAuthResponseDto>(json, _jsonOpts);
        }
        catch
        {
            return null;
        }
    }

    public async Task<string> ResolvePrimaryProfileIdAsync(
        string baseUrl,
        string token,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v2/profiles");
            PrepareHeaders(req, token);
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return string.Empty;
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var profiles = JsonSerializer.Deserialize<SiloProfilesResponseDto>(json, _jsonOpts);
            var primary = profiles?.Items.FirstOrDefault(p => p.IsPrimary) ?? profiles?.Items.FirstOrDefault();
            return primary?.Id ?? string.Empty;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not resolve Silo profile ID from {Url}", baseUrl);
            return string.Empty;
        }
    }

    public async Task<List<SiloLibraryDto>> GetLibrariesAsync(
        EmbyServerProfile profile,
        string baseUrl,
        string token,
        CancellationToken cancellationToken = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v2/user/libraries");
        PrepareHeaders(req, token, profile.SiloProfileId);
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            throw new HttpRequestException("Silo token expired or unauthorized.", null, System.Net.HttpStatusCode.Unauthorized);
        }

        if (!resp.IsSuccessStatusCode)
        {
            return new List<SiloLibraryDto>();
        }

        var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var libs = JsonSerializer.Deserialize<SiloLibrariesResponseDto>(json, _jsonOpts)?.Items ?? new List<SiloLibraryDto>();
        return libs.Where(l => profile.IsLibraryAllowed(l.Id, l.Name)).ToList();
    }

    public async Task<List<EmbyItemDto>> GetItemsAsync(
        EmbyServerProfile profile,
        string baseUrl,
        string token,
        string includeItemTypes,
        string? parentId,
        string? searchTerm,
        int? limit,
        CancellationToken cancellationToken)
    {
        var results = new List<EmbyItemDto>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var types = includeItemTypes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (types.Any(t => t.Equals("Season", StringComparison.OrdinalIgnoreCase)) && !string.IsNullOrWhiteSpace(parentId))
        {
            var seasons = await GetSeasonsAsync(baseUrl, token, profile.SiloProfileId, parentId, cancellationToken).ConfigureAwait(false);
            return seasons.Select(s => MapSeason(s, parentId, profile.ServerId)).ToList();
        }

        if (types.Any(t => t.Equals("Episode", StringComparison.OrdinalIgnoreCase)))
        {
            if (!string.IsNullOrWhiteSpace(parentId))
            {
                var seasons = await GetSeasonsAsync(baseUrl, token, profile.SiloProfileId, parentId, cancellationToken).ConfigureAwait(false);
                foreach (var season in seasons)
                {
                    var eps = await GetEpisodesAsync(baseUrl, token, profile.SiloProfileId, parentId, season.SeasonNumber, cancellationToken).ConfigureAwait(false);
                    foreach (var ep in eps)
                    {
                        if (seenIds.Add(ep.ContentId))
                        {
                            results.Add(MapEpisode(ep, parentId, season.ContentId, profile.ServerId, baseUrl));
                        }
                    }
                }

                return limit.HasValue && results.Count > limit.Value ? results.Take(limit.Value).ToList() : results;
            }

            // Bulk episode sync across all Silo series (used by SyncEmbyLibraryTask)
            var allSeries = await GetItemsAsync(profile, baseUrl, token, "Series", null, searchTerm, null, cancellationToken).ConfigureAwait(false);
            var eligibleSeries = allSeries
                .Where(s => !string.IsNullOrWhiteSpace(s.Id) &&
                            !profile.IsSeriesTitleExcluded(s.Name) &&
                            profile.MatchesSeriesYearFilter(s))
                .ToList();

            using var gate = new SemaphoreSlim(3, 3);
            var lockObj = new object();
            var tasks = eligibleSeries.Select(async series =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (profile.ApiRequestDelayMs > 0)
                    {
                        await EmbyApiClient.DelayWithJitterAsync(Math.Min(profile.ApiRequestDelayMs, 250), cancellationToken).ConfigureAwait(false);
                    }

                    var seasons = await GetSeasonsAsync(baseUrl, token, profile.SiloProfileId, series.Id, cancellationToken).ConfigureAwait(false);
                    var seriesEpisodes = new List<EmbyItemDto>();
                    foreach (var season in seasons)
                    {
                        var eps = await GetEpisodesAsync(baseUrl, token, profile.SiloProfileId, series.Id, season.SeasonNumber, cancellationToken).ConfigureAwait(false);
                        foreach (var ep in eps)
                        {
                            var mapped = MapEpisode(ep, series.Id, season.ContentId, profile.ServerId, baseUrl);
                            mapped.SeriesName = series.Name;
                            seriesEpisodes.Add(mapped);
                        }

                        if (profile.MaxEpisodeCount > 0 && seriesEpisodes.Count > profile.MaxEpisodeCount)
                        {
                            seriesEpisodes.Clear();
                            break;
                        }
                    }

                    if (seriesEpisodes.Count > 0)
                    {
                        lock (lockObj)
                        {
                            foreach (var mapped in seriesEpisodes)
                            {
                                if (seenIds.Add(mapped.Id))
                                {
                                    results.Add(mapped);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Silo episode fetch failed for series {SeriesId} ({Title})", series.Id, series.Name);
                }
                finally
                {
                    gate.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
            return limit.HasValue && results.Count > limit.Value ? results.Take(limit.Value).ToList() : results;
        }

        var libraries = await GetLibrariesAsync(profile, baseUrl, token, cancellationToken).ConfigureAwait(false);
        var wantMovies = types.Any(t => t.Equals("Movie", StringComparison.OrdinalIgnoreCase));
        var wantSeries = types.Any(t => t.Equals("Series", StringComparison.OrdinalIgnoreCase));
        var allowedLangs = profile.GetAllowedAudioLanguagesSet();
        var excludedOrigLangs = profile.GetExcludedOriginalLanguagesSet();
        var excludedGenres = profile.GetExcludedGenresSet();
        var filterLocalEpisodeSeries = Plugin.Instance?.Configuration?.FilterSiloLocalEpisodeSeries ?? true;
        var rawCatalogItems = new List<SiloCatalogItemDto>();

        foreach (var lib in libraries)
        {
            var isMovieLib = string.Equals(lib.Type, "movies", StringComparison.OrdinalIgnoreCase);
            var isSeriesLib = string.Equals(lib.Type, "series", StringComparison.OrdinalIgnoreCase);
            if ((isMovieLib && !wantMovies) || (isSeriesLib && !wantSeries) || (!isMovieLib && !isSeriesLib))
            {
                continue;
            }

            string? cursor = null;
            do
            {
                var body = new Dictionary<string, object?>
                {
                    ["library_id"] = lib.Id,
                    ["limit"] = limit.HasValue ? Math.Min(limit.Value, 100) : 100
                };
                if (!string.IsNullOrWhiteSpace(cursor))
                {
                    body["cursor"] = cursor;
                }

                using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v2/catalog/query");
                PrepareHeaders(req, token, profile.SiloProfileId);
                req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
                using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    break;
                }

                var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var page = JsonSerializer.Deserialize<SiloCatalogQueryResponseDto>(json, _jsonOpts);
                if (page?.Items == null || page.Items.Count == 0)
                {
                    break;
                }

                foreach (var item in page.Items)
                {
                    if (!string.IsNullOrWhiteSpace(searchTerm) &&
                        !item.Title.Contains(searchTerm, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (IsJunkReleaseTitle(item.Title))
                    {
                        continue;
                    }

                    if (filterLocalEpisodeSeries && IsSiloLocalEpisodeSeries(item))
                    {
                        continue;
                    }

                    if (seenIds.Add(item.ContentId))
                    {
                        rawCatalogItems.Add(item);
                    }

                    if (allowedLangs.Count == 0 && limit.HasValue && rawCatalogItems.Count >= limit.Value)
                    {
                        break;
                    }
                }

                if (allowedLangs.Count == 0 && limit.HasValue && rawCatalogItems.Count >= limit.Value)
                {
                    break;
                }

                cursor = page.Page?.HasMore == true ? page.Page.NextCursor : null;
            }
            while (!string.IsNullOrWhiteSpace(cursor));
        }

        if (allowedLangs.Count == 0 && excludedOrigLangs.Count == 0 && excludedGenres.Count == 0)
        {
            foreach (var item in rawCatalogItems)
            {
                results.Add(MapCatalogItem(item, profile.ServerId, baseUrl));
                if (limit.HasValue && results.Count >= limit.Value)
                {
                    break;
                }
            }
            return results;
        }

        var filteredCount = 0;
        var probeGate = new SemaphoreSlim(8, 8);
        var keepFlags = new bool[rawCatalogItems.Count];
        var probeTasks = rawCatalogItems.Select(async (item, idx) =>
        {
            if (IsExcludedByLanguageOrGenre(item, excludedOrigLangs, excludedGenres))
            {
                return;
            }

            if (allowedLangs.Count == 0)
            {
                keepFlags[idx] = true;
                return;
            }

            var origNorm = EmbyServerProfile.NormalizeLanguageCode(item.OriginalLanguage);
            if (!string.IsNullOrWhiteSpace(origNorm) && allowedLangs.Contains(origNorm))
            {
                keepFlags[idx] = true;
                return;
            }

            var watchId = item.ContentId;
            if (string.Equals(item.Type, "series", StringComparison.OrdinalIgnoreCase))
            {
                watchId = item.PlayContentId;
            }

            await probeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (string.IsNullOrWhiteSpace(watchId) && string.Equals(item.Type, "series", StringComparison.OrdinalIgnoreCase))
                {
                    var seasons = await GetSeasonsAsync(baseUrl, token, profile.SiloProfileId, item.ContentId, cancellationToken).ConfigureAwait(false);
                    var firstSeason = seasons.OrderBy(s => s.SeasonNumber).FirstOrDefault(s => s.SeasonNumber > 0) ?? seasons.FirstOrDefault();
                    if (firstSeason != null)
                    {
                        var eps = await GetEpisodesAsync(baseUrl, token, profile.SiloProfileId, item.ContentId, firstSeason.SeasonNumber, cancellationToken).ConfigureAwait(false);
                        watchId = eps.FirstOrDefault()?.ContentId;
                    }
                }

                if (string.IsNullOrWhiteSpace(watchId))
                {
                    return;
                }

                keepFlags[idx] = await HasAllowedAudioTrackAsync(baseUrl, token, profile.SiloProfileId, watchId, allowedLangs, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                probeGate.Release();
            }
        });

        await Task.WhenAll(probeTasks).ConfigureAwait(false);
        for (var i = 0; i < rawCatalogItems.Count; i++)
        {
            if (keepFlags[i])
            {
                results.Add(MapCatalogItem(rawCatalogItems[i], profile.ServerId, baseUrl));
                if (limit.HasValue && results.Count >= limit.Value)
                {
                    break;
                }
            }
            else
            {
                filteredCount++;
            }
        }

        if (filteredCount > 0)
        {
            _logger.LogInformation("Silo language filter ({Allowed}): kept {Kept}, excluded {Excluded} items.",
                profile.AllowedAudioLanguages, results.Count, filteredCount);
        }

        return results;
    }

    private static readonly System.Text.RegularExpressions.Regex JunkReleaseTitleRegex = new(
        @"^(?:www[\s.]+[a-z0-9-]+[\s.]+(?:org|com|net|to|tv|cc|me|io|xyz)\s*[-–—]|https?://|\[(?:www\.|torrent|uindex|1337x|rarbg|yts))",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    internal static bool IsJunkReleaseTitle(string? title) =>
        !string.IsNullOrWhiteSpace(title) && JunkReleaseTitleRegex.IsMatch(title.TrimStart());

    internal static bool IsSiloLocalEpisodeSeries(SiloCatalogItemDto item)
    {
        if (!string.Equals(item.Type, "series", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(item.ContentId) ||
            !item.ContentId.StartsWith("local-", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(item.TvdbId) && string.IsNullOrWhiteSpace(item.ImdbId);
    }

    private static bool IsExcludedByLanguageOrGenre(
        SiloCatalogItemDto item,
        HashSet<string> excludedOrigLangs,
        HashSet<string> excludedGenres)
    {
        if (IsJunkReleaseTitle(item.Title))
        {
            return true;
        }

        if (excludedOrigLangs.Count > 0)
        {
            var origNorm = EmbyServerProfile.NormalizeLanguageCode(item.OriginalLanguage);
            if (!string.IsNullOrWhiteSpace(origNorm) && excludedOrigLangs.Contains(origNorm))
            {
                return true;
            }
        }

        if (excludedGenres.Count > 0 && item.Genres != null)
        {
            foreach (var g in item.Genres)
            {
                if (excludedGenres.Any(ex => g.Contains(ex, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private async Task<bool> HasAllowedAudioTrackAsync(
        string baseUrl,
        string token,
        string? siloProfileId,
        string watchContentId,
        HashSet<string> allowedLangs,
        CancellationToken cancellationToken)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v2/watch/{Uri.EscapeDataString(watchContentId)}");
            PrepareHeaders(req, token, siloProfileId);
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return false;
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var watch = JsonSerializer.Deserialize<SiloWatchResponseDto>(json, _jsonOpts);
            if (watch?.Versions == null || watch.Versions.Count == 0)
            {
                return false;
            }

            foreach (var version in watch.Versions)
            {
                if (version.AudioTracks == null)
                {
                    continue;
                }

                foreach (var track in version.AudioTracks)
                {
                    var norm = EmbyServerProfile.NormalizeLanguageCode(track.Language);
                    if (!string.IsNullOrWhiteSpace(norm) && allowedLangs.Contains(norm))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Silo audio-track probe failed for {WatchId}", watchContentId);
            return false;
        }
    }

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
            _logger.LogDebug(ex, "Silo catalog/items/{Id} failed", itemId);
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
            _logger.LogDebug(ex, "Silo watch/{Id} failed", itemId);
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
            _logger.LogWarning("Silo playback/start failed with HTTP {Status} for file {FileId}", (int)startResp.StatusCode, fileId);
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

    private static string? ResolveAbsoluteUrl(string baseUrl, string? relativeOrAbsolute)
    {
        if (string.IsNullOrWhiteSpace(relativeOrAbsolute))
        {
            return null;
        }

        return relativeOrAbsolute.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? relativeOrAbsolute
            : $"{baseUrl.TrimEnd('/')}/{relativeOrAbsolute.TrimStart('/')}";
    }

    private static DateTime? ParseDate(string? dateStr)
        => DateTime.TryParse(dateStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt) ? dt : null;

    private static Dictionary<string, string> BuildProviderIds(string? tmdb, string? imdb, string? tvdb)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(tmdb)) dict["Tmdb"] = tmdb.Trim();
        if (!string.IsNullOrWhiteSpace(imdb)) dict["Imdb"] = imdb.Trim();
        if (!string.IsNullOrWhiteSpace(tvdb)) dict["Tvdb"] = tvdb.Trim();
        return dict;
    }

    private static EmbyItemDto MapCatalogItem(SiloCatalogItemDto src, string serverId, string baseUrl)
    {
        var itemType = string.Equals(src.Type, "series", StringComparison.OrdinalIgnoreCase) ? "Series" : "Movie";
        var dto = new EmbyItemDto
        {
            Id = src.ContentId,
            ServerId = serverId,
            Name = src.Title,
            OriginalTitle = src.OriginalTitle,
            Type = itemType,
            Overview = src.Overview,
            ProductionYear = src.Year,
            PremiereDate = ParseDate(src.ReleaseDate),
            DateCreated = src.AddedAt,
            CommunityRating = src.RatingTmdb ?? src.RatingImdb,
            OfficialRating = src.ContentRating,
            Status = src.ShowStatus,
            RunTimeTicks = src.Runtime.HasValue ? TimeSpan.FromMinutes(src.Runtime.Value).Ticks : null,
            Genres = src.Genres,
            Studios = src.Studios?.Select(s => new EmbyStudioDto { Name = s }).ToList(),
            Taglines = !string.IsNullOrWhiteSpace(src.Tagline) ? new List<string> { src.Tagline! } : null,
            ProviderIds = BuildProviderIds(src.TmdbId, src.ImdbId, src.TvdbId),
            RemotePrimaryImageUrl = ResolveAbsoluteUrl(baseUrl, src.PosterUrl),
            RemoteBackdropImageUrl = ResolveAbsoluteUrl(baseUrl, src.BackdropUrl),
            People = src.Cast?.Select(c => new EmbyPersonDto
            {
                Name = c.Name,
                Role = c.Character,
                Type = "Actor",
                Id = c.PersonId
            }).ToList()
        };

        if (src.UserState != null)
        {
            dto.UserData = new EmbyUserDataDto
            {
                Played = src.UserState.Played,
                IsFavorite = src.UserState.IsFavorite,
                PlaybackPositionTicks = (src.UserState.PositionMs ?? 0) * TimeSpan.TicksPerMillisecond
            };
        }

        return dto;
    }

    private static EmbyItemDto MapSeason(SiloSeasonDto src, string seriesId, string serverId) => new()
    {
        Id = src.ContentId,
        ServerId = serverId,
        SeriesId = seriesId,
        Name = src.Title,
        Type = "Season",
        IndexNumber = src.SeasonNumber,
        Overview = src.Overview,
        PremiereDate = ParseDate(src.AirDate)
    };

    private static EmbyItemDto MapEpisode(SiloEpisodeDto src, string seriesId, string seasonId, string serverId, string baseUrl)
    {
        var dto = new EmbyItemDto
        {
            Id = src.ContentId,
            ServerId = serverId,
            SeriesId = seriesId,
            SeasonId = seasonId,
            Name = src.Title,
            Type = "Episode",
            ParentIndexNumber = src.SeasonNumber,
            IndexNumber = src.EpisodeNumber,
            Overview = src.Overview,
            PremiereDate = ParseDate(src.AirDate),
            RunTimeTicks = src.Runtime.HasValue ? TimeSpan.FromMinutes(src.Runtime.Value).Ticks : null,
            ProviderIds = BuildProviderIds(src.TmdbId, src.ImdbId, src.TvdbId),
            RemotePrimaryImageUrl = ResolveAbsoluteUrl(baseUrl, src.StillUrl)
        };

        if (src.Files != null && src.Files.Count > 0)
        {
            dto.MediaSources = src.Files.Select(f => new EmbyMediaSourceDto
            {
                Id = f.FileId,
                Name = string.IsNullOrWhiteSpace(f.Resolution) ? f.Container : $"{f.Resolution} {f.CodecVideo}".Trim(),
                Container = f.Container ?? "mkv",
                Size = f.FileSize
            }).ToList();
        }

        return dto;
    }

    private static EmbyMediaSourceDto MapVersionToMediaSource(SiloVersionDto v, string title)
    {
        var streams = new List<EmbyMediaStreamDto>();
        if (v.VideoTracks != null)
        {
            foreach (var vt in v.VideoTracks)
            {
                streams.Add(new EmbyMediaStreamDto
                {
                    Type = "Video",
                    Index = vt.Index,
                    Codec = vt.Codec ?? v.CodecVideo,
                    Width = vt.Width,
                    Height = vt.Height,
                    BitRate = vt.Bitrate,
                    BitDepth = vt.BitDepth,
                    VideoRange = vt.Hdr || v.Hdr ? "HDR" : "SDR"
                });
            }
        }

        if (v.AudioTracks != null)
        {
            foreach (var at in v.AudioTracks)
            {
                streams.Add(new EmbyMediaStreamDto
                {
                    Type = "Audio",
                    Index = at.Index,
                    Codec = at.Codec ?? v.CodecAudio,
                    Language = at.Language,
                    Title = at.Title,
                    DisplayTitle = at.Title,
                    Channels = at.Channels,
                    ChannelLayout = at.ChannelLayout,
                    IsDefault = at.Default
                });
            }
        }

        if (v.SubtitleTracks != null)
        {
            foreach (var st in v.SubtitleTracks)
            {
                streams.Add(new EmbyMediaStreamDto
                {
                    Type = "Subtitle",
                    Index = st.Index,
                    Codec = st.Codec,
                    Language = st.Language,
                    Title = st.Title,
                    DisplayTitle = st.Title,
                    IsForced = st.Forced,
                    IsDefault = st.Default,
                    IsHearingImpaired = st.HearingImpaired
                });
            }
        }

        return new EmbyMediaSourceDto
        {
            Id = v.FileId,
            Name = !string.IsNullOrWhiteSpace(v.Resolution) ? $"{title} ({v.Resolution})" : title,
            Container = !string.IsNullOrWhiteSpace(v.Container) ? v.Container : "mkv",
            Size = v.FileSize,
            Bitrate = v.Bitrate.HasValue ? v.Bitrate.Value * 1000 : null,
            RunTimeTicks = v.DurationSeconds.HasValue ? TimeSpan.FromSeconds(v.DurationSeconds.Value).Ticks : null,
            MediaStreams = streams
        };
    }

    private static List<EmbyChapterDto> MapChaptersAndMarkers(SiloVersionDto version, SiloMarkerSegmentDto? credits)
    {
        var result = new List<EmbyChapterDto>();
        if (version.Chapters != null)
        {
            foreach (var ch in version.Chapters)
            {
                result.Add(new EmbyChapterDto
                {
                    Name = ch.Title,
                    StartPositionTicks = TimeSpan.FromSeconds(ch.StartSeconds).Ticks
                });
            }
        }

        var markers = version.MarkerSegments ?? new List<SiloMarkerSegmentDto>();
        if (credits != null && !markers.Any(m => string.Equals(m.Kind, credits.Kind, StringComparison.OrdinalIgnoreCase)))
        {
            markers.Add(credits);
        }

        foreach (var marker in markers)
        {
            var markerType = marker.Kind.ToLowerInvariant() switch
            {
                "intro" => "IntroStart",
                "credits" or "outro" => "OutroStart",
                "recap" => "RecapStart",
                _ => null
            };
            if (markerType == null)
            {
                continue;
            }

            result.Add(new EmbyChapterDto
            {
                Name = marker.Kind,
                MarkerType = markerType,
                StartPositionTicks = TimeSpan.FromSeconds(marker.StartSeconds).Ticks,
                EndPositionTicks = TimeSpan.FromSeconds(marker.EndSeconds).Ticks
            });
        }

        return result;
    }
}

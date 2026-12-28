using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Api;

public sealed partial class EmbyApiClient
{
    public async Task<(string BaseUrl, string Token, string UserId, string ServerId)> EnsureAuthenticatedAsync(
        EmbyServerProfile profile,
        string? jellyfinUserOrId = null,
        CancellationToken cancellationToken = default,
        bool forceReauth = false)
    {
        var config = Config;
        var account = profile.GetAccountForUser(jellyfinUserOrId, config.EnablePublicFallbackForUnlinkedUsers);
        var baseUrl = !string.IsNullOrWhiteSpace(account?.EmbyServerUrl)
            ? account.EmbyServerUrl.Trim().TrimEnd('/')
            : profile.GetNormalizedUrl();
        var token = !string.IsNullOrWhiteSpace(account?.AccessToken) ? account.AccessToken : profile.ApiKey;
        var uid = !string.IsNullOrWhiteSpace(account?.EmbyUserId) ? account.EmbyUserId : profile.UserId;
        var srvId = !string.IsNullOrWhiteSpace(account?.ServerId) ? account.ServerId : profile.ServerId;
        var user = !string.IsNullOrWhiteSpace(account?.EmbyUsername) ? account.EmbyUsername : profile.Username;
        var pass = !string.IsNullOrWhiteSpace(account?.EmbyPassword) ? account.EmbyPassword : profile.Password;

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return (string.Empty, string.Empty, string.Empty, string.Empty);
        }

        if (profile.ServerType == RemoteServerType.Auto && profile.DetectedServerType == RemoteServerType.Auto)
        {
            var (detected, info) = await DetectServerTypeAsync(baseUrl, cancellationToken).ConfigureAwait(false);
            if (detected != RemoteServerType.Auto)
            {
                profile.DetectedServerType = detected;
                if (info != null && !string.IsNullOrWhiteSpace(info.Id))
                {
                    profile.ServerId = info.Id;
                    srvId = info.Id;
                }
            }
        }

        var isSilo = profile.GetEffectiveServerType() == RemoteServerType.Silo;
        var tokenExpiredForSilo = isSilo && (!profile.LastAuthUtc.HasValue || (DateTime.UtcNow - profile.LastAuthUtc.Value).TotalHours >= 7 || string.IsNullOrWhiteSpace(profile.SiloProfileId));
        var shouldReauth = forceReauth || profile.NeedsReauthentication() || tokenExpiredForSilo || string.IsNullOrWhiteSpace(token) || (!isSilo && string.IsNullOrWhiteSpace(uid));
        if (!shouldReauth)
        {
            return (baseUrl, token, uid, srvId);
        }

        if (isSilo)
        {
            var siloAuth = await _silo.AuthenticateProfileAsync(profile, baseUrl, user, pass, cancellationToken).ConfigureAwait(false);
            if (siloAuth.HasValue)
            {
                var res = siloAuth.Value;
                profile.ApiKey = res.AccessToken;
                if (!string.IsNullOrWhiteSpace(res.RefreshToken))
                {
                    profile.RefreshToken = res.RefreshToken;
                }
                profile.UserId = res.UserId;
                if (!string.IsNullOrWhiteSpace(res.ProfileId))
                {
                    profile.SiloProfileId = res.ProfileId;
                }
                if (!string.IsNullOrWhiteSpace(res.ServerId))
                {
                    profile.ServerId = res.ServerId;
                }
                profile.LastAuthUtc = DateTime.UtcNow;
                profile.IsOnline = true;
                profile.LastError = string.Empty;

                if (account != null && !string.IsNullOrWhiteSpace(account.JellyfinUser))
                {
                    account.AccessToken = res.AccessToken;
                    account.EmbyUserId = res.UserId;
                    account.ServerId = profile.ServerId;
                }

                Plugin.Instance?.SaveConfiguration();
                return (baseUrl, res.AccessToken, res.UserId, profile.ServerId);
            }

            return (baseUrl, token ?? string.Empty, uid ?? string.Empty, srvId ?? string.Empty);
        }

        if (!string.IsNullOrWhiteSpace(user) && !string.IsNullOrWhiteSpace(pass))
        {
            var auth = await AuthenticateByNameAsync(baseUrl, user, pass, profile.GetEffectiveServerType(), cancellationToken).ConfigureAwait(false);
            if (auth != null && !string.IsNullOrWhiteSpace(auth.AccessToken))
            {
                token = auth.AccessToken;
                uid = auth.User?.Id ?? string.Empty;
                srvId = auth.ServerId;
                profile.ApiKey = token;
                profile.UserId = uid;
                profile.ServerId = srvId;
                profile.LastAuthUtc = DateTime.UtcNow;
                profile.IsOnline = true;
                profile.LastError = string.Empty;

                if (account != null && !string.IsNullOrWhiteSpace(account.JellyfinUser))
                {
                    account.AccessToken = token;
                    account.EmbyUserId = uid;
                    account.ServerId = srvId;
                }

                Plugin.Instance?.SaveConfiguration();
                return (baseUrl, token, uid, srvId);
            }
        }

        return (baseUrl, token ?? string.Empty, uid ?? string.Empty, srvId ?? string.Empty);
    }

    private RemoteServerType GetLegacyServerType()
        => Config.EmbyServerType != RemoteServerType.Auto
            ? Config.EmbyServerType
            : (Config.EmbyDetectedServerType != RemoteServerType.Auto ? Config.EmbyDetectedServerType : RemoteServerType.Emby);

    public async Task<List<EmbyItemDto>> GetItemsAsync(
        string includeItemTypes,
        string? parentId = null,
        string? searchTerm = null,
        int? limit = null,
        string? sortBy = null,
        string? sortOrder = null,
        string? filters = null,
        string? jellyfinUserOrId = null,
        DateTime? minDateLastSaved = null,
        string? fields = null,
        CancellationToken cancellationToken = default)
    {
        var (baseUrl, token, uid, _) = await EnsureAuthenticatedAsync(jellyfinUserOrId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(uid))
        {
            return new List<EmbyItemDto>();
        }

        var prefix = EmbyServerProfile.GetApiPrefix(GetLegacyServerType());
        return await FetchItemsCoreAsync(
            baseUrl,
            token,
            uid,
            prefix,
            includeItemTypes,
            parentId,
            searchTerm,
            limit,
            sortBy,
            sortOrder,
            filters,
            minDateLastSaved,
            fields,
            async () =>
            {
                Config.EmbyApiKey = string.Empty;
                var retry = await EnsureAuthenticatedAsync(jellyfinUserOrId, cancellationToken).ConfigureAwait(false);
                return retry.Token;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<EmbyItemDto?> GetItemAsync(
        string embyItemId,
        string? jellyfinUserOrId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(embyItemId))
        {
            return null;
        }

        var (baseUrl, token, uid, _) = await EnsureAuthenticatedAsync(jellyfinUserOrId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(uid))
        {
            return null;
        }

        var prefix = EmbyServerProfile.GetApiPrefix(GetLegacyServerType());
        return await FetchItemCoreAsync(
            baseUrl,
            token,
            uid,
            prefix,
            embyItemId,
            async () =>
            {
                Config.EmbyApiKey = string.Empty;
                var retry = await EnsureAuthenticatedAsync(jellyfinUserOrId, cancellationToken).ConfigureAwait(false);
                return retry.Token;
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<EmbyItemDto>> FetchItemsCoreAsync(
        string baseUrl,
        string token,
        string uid,
        string prefix,
        string includeItemTypes,
        string? parentId,
        string? searchTerm,
        int? limit,
        string? sortBy,
        string? sortOrder,
        string? filters,
        DateTime? minDateLastSaved,
        string? fields,
        Func<Task<string?>> refreshTokenOnUnauthorized,
        CancellationToken cancellationToken)
    {
        var effectiveFields = !string.IsNullOrWhiteSpace(fields)
            ? fields
            : "ProviderIds,ProductionYear,PremiereDate,Overview,Genres,CommunityRating,CriticRating,OfficialRating,CustomRating,RunTimeTicks,MediaSources,MediaStreams,SeriesName,SeriesId,ParentIndexNumber,IndexNumber,UserData,People,Studios,Tags,Taglines,Chapters,OriginalTitle,SortName,Status,AirDays,AirTime,DateCreated,Collections,CollectionName";

        var allItems = new List<EmbyItemDto>();
        var pageSize = limit.HasValue && limit.Value > 0 ? Math.Min(limit.Value, 500) : 500;
        var startIndex = 0;
        var activeToken = token;
        LastFetchWasPartial = false;
        var delayMs = Config.ApiRequestDelayMs > 0 ? Config.ApiRequestDelayMs : 350;

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sb = new StringBuilder($"{baseUrl}{prefix}/Users/{Uri.EscapeDataString(uid)}/Items?Recursive=true&Fields={effectiveFields}&StartIndex={startIndex}&Limit={pageSize}");
                if (minDateLastSaved.HasValue) sb.Append($"&MinDateLastSaved={Uri.EscapeDataString(minDateLastSaved.Value.ToString("o"))}");
                if (!string.IsNullOrWhiteSpace(includeItemTypes)) sb.Append($"&IncludeItemTypes={Uri.EscapeDataString(includeItemTypes)}");
                if (!string.IsNullOrWhiteSpace(parentId)) sb.Append($"&ParentId={Uri.EscapeDataString(parentId)}");
                if (!string.IsNullOrWhiteSpace(searchTerm)) sb.Append($"&SearchTerm={Uri.EscapeDataString(searchTerm)}");
                if (!string.IsNullOrWhiteSpace(sortBy)) sb.Append($"&SortBy={Uri.EscapeDataString(sortBy)}");
                if (!string.IsNullOrWhiteSpace(sortOrder)) sb.Append($"&SortOrder={Uri.EscapeDataString(sortOrder)}");
                if (!string.IsNullOrWhiteSpace(filters)) sb.Append($"&Filters={Uri.EscapeDataString(filters)}");

                using var req = new HttpRequestMessage(HttpMethod.Get, sb.ToString());
                PrepareHeaders(req, activeToken);
                using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
                HttpResponseMessage activeResp = resp;
                HttpResponseMessage? retryResp = null;

                if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    var newToken = await refreshTokenOnUnauthorized().ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(newToken))
                    {
                        break;
                    }

                    activeToken = newToken;
                    using var req2 = new HttpRequestMessage(HttpMethod.Get, sb.ToString());
                    PrepareHeaders(req2, activeToken);
                    retryResp = await _httpClient.SendAsync(req2, cancellationToken).ConfigureAwait(false);
                    activeResp = retryResp;
                }

                var transientAttempts = 0;
                while ((int)activeResp.StatusCode is 429 or 500 or 502 or 503 or 504 && transientAttempts < 2)
                {
                    transientAttempts++;
                    var backoffMs = transientAttempts == 1 ? 1000 : 2500;
                    _logger.LogDebug("Transient HTTP {Status} fetching {Types} at {Start}; retry {Attempt}/2", (int)activeResp.StatusCode, includeItemTypes, startIndex, transientAttempts);
                    await Task.Delay(backoffMs, cancellationToken).ConfigureAwait(false);
                    retryResp?.Dispose();
                    using var reqRetry = new HttpRequestMessage(HttpMethod.Get, sb.ToString());
                    PrepareHeaders(reqRetry, activeToken);
                    retryResp = await _httpClient.SendAsync(reqRetry, cancellationToken).ConfigureAwait(false);
                    activeResp = retryResp;
                }

                try
                {
                    if (!activeResp.IsSuccessStatusCode)
                    {
                        LastFetchWasPartial = true;
                        _logger.LogWarning("Aborting remote fetch ({Types}) on {Url} at StartIndex={Start} with HTTP {Status}", includeItemTypes, baseUrl, startIndex, (int)activeResp.StatusCode);
                        break;
                    }


                    var json = await activeResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    var envelope = JsonSerializer.Deserialize<EmbyItemsEnvelope>(json, JsonOpts);
                    var batch = envelope?.Items ?? new List<EmbyItemDto>();
                    if (batch.Count == 0)
                    {
                        break;
                    }

                    allItems.AddRange(batch);
                    if (limit.HasValue && limit.Value > 0 && allItems.Count >= limit.Value)
                    {
                        if (allItems.Count > limit.Value)
                        {
                            allItems.RemoveRange(limit.Value, allItems.Count - limit.Value);
                        }
                        break;
                    }

                    startIndex += batch.Count;
                    var total = envelope?.TotalRecordCount ?? 0;
                    if (batch.Count < pageSize || (total > 0 && startIndex >= total))
                    {
                        break;
                    }

                    await DelayWithJitterAsync(delayMs, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    retryResp?.Dispose();
                }
            }

            return allItems;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed fetching remote items ({Types}) from {Url}", LogSanitizer.Sanitize(includeItemTypes), LogSanitizer.Sanitize(baseUrl));
            LastFetchWasPartial = true;
            return allItems;
        }
    }

    private async Task<EmbyItemDto?> FetchItemCoreAsync(
        string baseUrl,
        string token,
        string uid,
        string prefix,
        string embyItemId,
        Func<Task<string?>> refreshTokenOnUnauthorized,
        CancellationToken cancellationToken)
    {
        try
        {
            var url = $"{baseUrl}{prefix}/Users/{Uri.EscapeDataString(uid)}/Items/{Uri.EscapeDataString(embyItemId)}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            PrepareHeaders(req, token);
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                var newToken = await refreshTokenOnUnauthorized().ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(newToken))
                {
                    using var req2 = new HttpRequestMessage(HttpMethod.Get, url);
                    PrepareHeaders(req2, newToken);
                    using var resp2 = await _httpClient.SendAsync(req2, cancellationToken).ConfigureAwait(false);
                    if (resp2.IsSuccessStatusCode)
                    {
                        var json2 = await resp2.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                        return JsonSerializer.Deserialize<EmbyItemDto>(json2, JsonOpts);
                    }
                }

                return null;
            }

            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<EmbyItemDto>(json, JsonOpts);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not fetch remote item {ItemId} from {Url}", LogSanitizer.Sanitize(embyItemId), LogSanitizer.Sanitize(baseUrl));
            return null;
        }
    }

    public async Task<EmbyAvailabilityMatch> CheckAvailabilityByExternalIdAsync(
        string mediaType,
        string? tmdbId,
        string? tvdbId = null,
        string? imdbId = null,
        CancellationToken cancellationToken = default)
    {
        var result = new EmbyAvailabilityMatch { Available = false, MediaType = mediaType };
        var (baseUrl, token, _, srvId) = await EnsureAuthenticatedAsync(null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
        {
            return result;
        }

        var embyType = string.Equals(mediaType, "tv", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(mediaType, "series", StringComparison.OrdinalIgnoreCase)
            ? "Series"
            : "Movie";

        var items = await GetItemsAsync(embyType, fields: "ProviderIds,ProductionYear", cancellationToken: cancellationToken).ConfigureAwait(false);
        foreach (var item in items)
        {
            var itemTmdb = item.GetProviderId("Tmdb");
            var itemTvdb = item.GetProviderId("Tvdb");
            var itemImdb = item.GetProviderId("Imdb");

            var matchTmdb = !string.IsNullOrWhiteSpace(tmdbId) && string.Equals(itemTmdb, tmdbId.Trim(), StringComparison.OrdinalIgnoreCase);
            var matchTvdb = !string.IsNullOrWhiteSpace(tvdbId) && string.Equals(itemTvdb, tvdbId.Trim(), StringComparison.OrdinalIgnoreCase);
            var matchImdb = !string.IsNullOrWhiteSpace(imdbId) && string.Equals(itemImdb, imdbId.Trim(), StringComparison.OrdinalIgnoreCase);

            if (matchTmdb || matchTvdb || matchImdb)
            {
                var effectiveSrvId = !string.IsNullOrWhiteSpace(item.ServerId) ? item.ServerId : srvId;
                var legacyType = GetLegacyServerType();
                result.Available = true;
                result.EmbyItemId = item.Id;
                result.Title = item.Name;
                result.Year = item.ProductionYear;
                result.EmbyWebUrl = legacyType == RemoteServerType.Jellyfin
                    ? $"{baseUrl}/web/#/details?id={item.Id}&serverId={effectiveSrvId}"
                    : $"{baseUrl}/web/index.html#!/item?id={item.Id}&serverId={effectiveSrvId}";
                result.DirectStreamUrl = GetDirectStreamUrl(baseUrl, item.Id, token, legacyType);
                return result;
            }
        }

        return result;
    }

}

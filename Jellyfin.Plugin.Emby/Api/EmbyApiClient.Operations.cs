using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Api;

public sealed partial class EmbyApiClient
{
    public async Task<bool> SetPlayedStatusAsync(
        string embyItemId,
        bool played,
        string? jellyfinUserOrId = null,
        CancellationToken cancellationToken = default)
    {
        var (baseUrl, token, uid, _) = await EnsureAuthenticatedAsync(jellyfinUserOrId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(uid))
        {
            return false;
        }

        try
        {
            var method = played ? HttpMethod.Post : HttpMethod.Delete;
            var prefix = EmbyServerProfile.GetApiPrefix(GetLegacyServerType());
            var url = $"{baseUrl}{prefix}/Users/{Uri.EscapeDataString(uid)}/PlayedItems/{Uri.EscapeDataString(embyItemId)}";
            using var req = new HttpRequestMessage(method, url);
            PrepareHeaders(req, token);
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> SetFavoriteStatusAsync(
        string embyItemId,
        bool isFavorite,
        string? jellyfinUserOrId = null,
        CancellationToken cancellationToken = default)
    {
        var (baseUrl, token, uid, _) = await EnsureAuthenticatedAsync(jellyfinUserOrId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(uid))
        {
            return false;
        }

        try
        {
            var method = isFavorite ? HttpMethod.Post : HttpMethod.Delete;
            var prefix = EmbyServerProfile.GetApiPrefix(GetLegacyServerType());
            var url = $"{baseUrl}{prefix}/Users/{Uri.EscapeDataString(uid)}/FavoriteItems/{Uri.EscapeDataString(embyItemId)}";
            using var req = new HttpRequestMessage(method, url);
            PrepareHeaders(req, token);
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public string GetPrimaryImageUrl(string baseUrl, string embyItemId, string? token = null, int maxWidth = 600, RemoteServerType? serverType = null)
    {
        var cleanBase = baseUrl.TrimEnd('/');
        var prefix = EmbyServerProfile.GetApiPrefix(serverType ?? GetLegacyServerType());
        var q = !string.IsNullOrWhiteSpace(token) ? $"?maxWidth={maxWidth}&api_key={Uri.EscapeDataString(token)}" : $"?maxWidth={maxWidth}";
        return $"{cleanBase}{prefix}/Items/{Uri.EscapeDataString(embyItemId)}/Images/Primary{q}";
    }

    public string GetBackdropImageUrl(string baseUrl, string embyItemId, string? token = null, int maxWidth = 1920, RemoteServerType? serverType = null)
    {
        var cleanBase = baseUrl.TrimEnd('/');
        var prefix = EmbyServerProfile.GetApiPrefix(serverType ?? GetLegacyServerType());
        var q = !string.IsNullOrWhiteSpace(token) ? $"?maxWidth={maxWidth}&api_key={Uri.EscapeDataString(token)}" : $"?maxWidth={maxWidth}";
        return $"{cleanBase}{prefix}/Items/{Uri.EscapeDataString(embyItemId)}/Images/Backdrop/0{q}";
    }

    public async Task<HttpResponseMessage?> OpenDownloadResponseAsync(
        EmbyServerProfile profile,
        string embyItemId,
        long? rangeStart = null,
        CancellationToken cancellationToken = default,
        string? ifRange = null)
    {
        var target = await ResolveStreamTargetAsync(profile, embyItemId, null, cancellationToken).ConfigureAwait(false);
        if (target == null)
        {
            return null;
        }

        var (url, token, siloProfileId) = target.Value;
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (profile.GetEffectiveServerType() == RemoteServerType.Silo)
        {
            SiloApiAdapter.PrepareHeaders(req, token, siloProfileId);
        }
        else
        {
            PrepareHeaders(req, token);
        }
        if (rangeStart.HasValue && rangeStart.Value > 0)
        {
            req.Headers.Range = new RangeHeaderValue(rangeStart.Value, null);
            if (!string.IsNullOrWhiteSpace(ifRange) && EntityTagHeaderValue.TryParse(ifRange, out var etag))
            {
                req.Headers.IfRange = new RangeConditionHeaderValue(etag);
            }
        }

        var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (resp.IsSuccessStatusCode || resp.StatusCode == System.Net.HttpStatusCode.PartialContent)
        {
            return resp;
        }

        resp.Dispose();
        return null;
    }

    public Task<List<EmbyItemDto>> GetCollectionsAsync(
        EmbyServerProfile profile,
        string? itemTypes = null,
        CancellationToken cancellationToken = default)
    {
        var types = string.IsNullOrWhiteSpace(itemTypes) ? "BoxSet,Playlist" : itemTypes;
        return GetItemsForProfileAsync(profile, types, limit: 200, cancellationToken: cancellationToken);
    }

    public Task<List<EmbyItemDto>> GetCollectionItemsAsync(
        EmbyServerProfile profile,
        string collectionId,
        CancellationToken cancellationToken = default)
        => GetItemsForProfileAsync(profile, "Movie,Episode,Series", parentId: collectionId, limit: 500, cancellationToken: cancellationToken);

    public async Task<List<EmbyItemDto>> GetItemsForProfileAsync(
        EmbyServerProfile profile,
        string includeItemTypes,
        string? parentId = null,
        string? searchTerm = null,
        int? limit = null,
        DateTime? minDateLastSaved = null,
        string? fields = null,
        CancellationToken cancellationToken = default)
    {
        var (baseUrl, token, uid, _) = await EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false);
        var isSilo = profile.GetEffectiveServerType() == RemoteServerType.Silo;
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token) || (!isSilo && string.IsNullOrWhiteSpace(uid)))
        {
            return new List<EmbyItemDto>();
        }

        if (isSilo)
        {
            return await _silo.GetItemsAsync(profile, baseUrl, token, includeItemTypes, parentId, searchTerm, limit, cancellationToken).ConfigureAwait(false);
        }

        return await FetchItemsCoreAsync(
            baseUrl,
            token,
            uid,
            profile.GetApiPrefix(),
            includeItemTypes,
            parentId,
            searchTerm,
            limit,
            sortBy: null,
            sortOrder: null,
            filters: null,
            minDateLastSaved,
            fields,
            async () =>
            {
                profile.ApiKey = string.Empty;
                var retry = await EnsureAuthenticatedAsync(profile, null, cancellationToken, forceReauth: true).ConfigureAwait(false);
                return retry.Token;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<EmbyItemDto?> GetItemForProfileAsync(
        EmbyServerProfile profile,
        string embyItemId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(embyItemId)) return null;
        var (baseUrl, token, uid, _) = await EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false);
        var isSilo = profile.GetEffectiveServerType() == RemoteServerType.Silo;
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token) || (!isSilo && string.IsNullOrWhiteSpace(uid))) return null;

        if (isSilo)
        {
            return await _silo.GetItemAsync(profile, baseUrl, token, embyItemId, cancellationToken).ConfigureAwait(false);
        }

        return await FetchItemCoreAsync(
            baseUrl,
            token,
            uid,
            profile.GetApiPrefix(),
            embyItemId,
            async () =>
            {
                profile.ApiKey = string.Empty;
                var retry = await EnsureAuthenticatedAsync(profile, null, cancellationToken, forceReauth: true).ConfigureAwait(false);
                return retry.Token;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<EmbyItemDto>> GetUpcomingEpisodesAsync(
        EmbyServerProfile profile,
        int limit = 40,
        CancellationToken cancellationToken = default)
    {
        var (baseUrl, token, uid, _) = await EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false);
        var isSilo = profile.GetEffectiveServerType() == RemoteServerType.Silo;
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token) || (!isSilo && string.IsNullOrWhiteSpace(uid)))
        {
            return new List<EmbyItemDto>();
        }

        if (isSilo)
        {
            return new List<EmbyItemDto>();
        }

        try
        {
            var url = $"{baseUrl}{profile.GetApiPrefix()}/Shows/Upcoming?UserId={Uri.EscapeDataString(uid)}&Limit={Math.Clamp(limit, 1, 100)}&Fields=Overview,PremiereDate,SeriesName,SeriesId,ParentIndexNumber,IndexNumber";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            PrepareHeaders(req, token);
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new List<EmbyItemDto>();
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<EmbyItemsEnvelope>(json, JsonOpts)?.Items ?? new List<EmbyItemDto>();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not fetch upcoming episodes from {Server}", profile.Name);
            return new List<EmbyItemDto>();
        }
    }

    public async Task<(string Url, string Token, string? SiloProfileId)?> ResolveStreamTargetAsync(
        EmbyServerProfile profile,
        string embyItemId,
        string? mediaSourceId = null,
        CancellationToken cancellationToken = default)
    {
        var (baseUrl, token, _, _) = await EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(embyItemId))
        {
            return null;
        }

        if (profile.GetEffectiveServerType() == RemoteServerType.Silo)
        {
            var siloUrl = await _silo.ResolveStreamUrlAsync(profile, baseUrl, token, embyItemId, mediaSourceId, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(siloUrl))
            {
                return null;
            }
            return (siloUrl, token, profile.SiloProfileId);
        }

        var url = GetDirectStreamUrl(baseUrl, embyItemId, token, profile.GetEffectiveServerType(), mediaSourceId);
        return (url, token, null);
    }

    public async Task<bool> SetPlayedStatusForProfileAsync(
        EmbyServerProfile profile,
        string embyItemId,
        bool played,
        CancellationToken cancellationToken = default)
    {
        var (baseUrl, token, uid, _) = await EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        if (profile.GetEffectiveServerType() == RemoteServerType.Silo)
        {
            return await _silo.SetPlayedStatusAsync(baseUrl, token, profile.SiloProfileId, embyItemId, played, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(uid)) return false;
        using var req = new HttpRequestMessage(played ? HttpMethod.Post : HttpMethod.Delete, $"{baseUrl}{profile.GetApiPrefix()}/Users/{Uri.EscapeDataString(uid)}/PlayedItems/{Uri.EscapeDataString(embyItemId)}");
        PrepareHeaders(req, token);
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    public async Task<bool> SetFavoriteStatusForProfileAsync(
        EmbyServerProfile profile,
        string embyItemId,
        bool isFavorite,
        CancellationToken cancellationToken = default)
    {
        var (baseUrl, token, uid, _) = await EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        if (profile.GetEffectiveServerType() == RemoteServerType.Silo)
        {
            return await _silo.SetFavoriteStatusAsync(baseUrl, token, profile.SiloProfileId, embyItemId, isFavorite, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(uid)) return false;
        using var req = new HttpRequestMessage(isFavorite ? HttpMethod.Post : HttpMethod.Delete, $"{baseUrl}{profile.GetApiPrefix()}/Users/{Uri.EscapeDataString(uid)}/FavoriteItems/{Uri.EscapeDataString(embyItemId)}");
        PrepareHeaders(req, token);
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    public async Task<bool> SyncProgressForProfileAsync(
        EmbyServerProfile profile,
        string embyItemId,
        long positionTicks,
        long? durationTicks,
        CancellationToken cancellationToken = default)
    {
        var (baseUrl, token, _, _) = await EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        if (profile.GetEffectiveServerType() == RemoteServerType.Silo)
        {
            return await _silo.SyncProgressAsync(baseUrl, token, profile.SiloProfileId, embyItemId, positionTicks, durationTicks, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    public async Task<List<SiloProgressItemDto>> GetSiloInProgressAsync(
        EmbyServerProfile profile,
        CancellationToken cancellationToken = default)
    {
        var (baseUrl, token, _, _) = await EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
        {
            return new List<SiloProgressItemDto>();
        }

        return await _silo.GetInProgressAsync(baseUrl, token, profile.SiloProfileId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SiloCatalogItemDto>> GetSiloFavoritesAsync(
        EmbyServerProfile profile,
        CancellationToken cancellationToken = default)
    {
        var (baseUrl, token, _, _) = await EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
        {
            return new List<SiloCatalogItemDto>();
        }

        return await _silo.GetFavoritesAsync(baseUrl, token, profile.SiloProfileId, cancellationToken).ConfigureAwait(false);
    }

    public string GetDirectStreamUrl(
        string baseUrl,
        string embyItemId,
        string token,
        RemoteServerType? serverType = null,
        string? mediaSourceId = null)
    {
        var prefix = EmbyServerProfile.GetApiPrefix(serverType ?? GetLegacyServerType());
        var msQuery = !string.IsNullOrWhiteSpace(mediaSourceId) ? $"&MediaSourceId={Uri.EscapeDataString(mediaSourceId)}" : string.Empty;
        return $"{baseUrl.TrimEnd('/')}{prefix}/Videos/{Uri.EscapeDataString(embyItemId)}/stream?static=true{msQuery}&api_key={Uri.EscapeDataString(token)}";
    }

    public static string FormatRichOverview(EmbyItemDto item, string baseUrl, string serverId)
    {
        // Never emit a federation placeholder string as the item plot when upstream Emby has no overview.
        if (string.IsNullOrWhiteSpace(item.Overview))
        {
            return string.Empty;
        }

        return item.Overview.Trim();
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }
}

public sealed class FlexibleStringConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                return reader.GetString();
            case JsonTokenType.Number:
                if (reader.TryGetInt64(out var l)) return l.ToString();
                if (reader.TryGetDouble(out var d)) return d.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return reader.GetDecimal().ToString(System.Globalization.CultureInfo.InvariantCulture);
            case JsonTokenType.True:
                return "true";
            case JsonTokenType.False:
                return "false";
            case JsonTokenType.Null:
                return null;
            default:
                {
                    using var doc = JsonDocument.ParseValue(ref reader);
                    return doc.RootElement.GetRawText();
                }
        }
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value);
    }
}

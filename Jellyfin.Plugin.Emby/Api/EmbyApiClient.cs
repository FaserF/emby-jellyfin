using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Api;

public sealed class EmbyApiClient : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<EmbyApiClient> _logger;
    private readonly SiloApiAdapter _silo;
    private static readonly JsonSerializerOptions JsonOpts = CreateJsonOptions();

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var opts = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString
        };
        opts.Converters.Add(new FlexibleStringConverter());
        return opts;
    }

    public EmbyApiClient(HttpClient httpClient, ILogger<EmbyApiClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
        _httpClient.Timeout = TimeSpan.FromSeconds(45);
        _silo = new SiloApiAdapter(_httpClient, _logger, JsonOpts);
    }

    public HttpClient HttpClient => _httpClient;
    public bool LastFetchWasPartial { get; private set; }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    private void PrepareHeaders(HttpRequestMessage req, string? token = null, EmbyServerProfile? profile = null)
    {
        var ua = !string.IsNullOrWhiteSpace(Config.UserAgent)
            ? Config.UserAgent
            : "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36";

        var targetType = profile?.GetEffectiveServerType() ?? GetLegacyServerType();
        var clientName = targetType == RemoteServerType.Emby ? "Emby Web" : "Jellyfin Web";
        var clientVersion = targetType == RemoteServerType.Emby ? "4.8.11.0" : "10.10.7";
        var deviceId = BuildStableDeviceId(profile?.Id ?? "default");

        var authHeader = $"MediaBrowser Client=\"{clientName}\", Device=\"Chrome\", DeviceId=\"{deviceId}\", Version=\"{clientVersion}\"";
        req.Headers.TryAddWithoutValidation("User-Agent", ua);
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        req.Headers.TryAddWithoutValidation("X-Emby-Authorization", authHeader);
        req.Headers.TryAddWithoutValidation("Authorization", string.IsNullOrWhiteSpace(token) ? authHeader : $"{authHeader}, Token=\"{token}\"");

        if (!string.IsNullOrWhiteSpace(token))
        {
            req.Headers.TryAddWithoutValidation("X-Emby-Token", token);
        }
    }

    private static string BuildStableDeviceId(string seed)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"media-client:{seed}"));
        return Convert.ToHexString(bytes.AsSpan(0, 16)).ToLowerInvariant();
    }

    public static Task DelayWithJitterAsync(int baseDelayMs, CancellationToken cancellationToken = default)
    {
        if (baseDelayMs <= 0)
        {
            return Task.CompletedTask;
        }

        var min = Math.Max(25, (int)(baseDelayMs * 0.6));
        var max = Math.Max(min + 1, (int)(baseDelayMs * 1.5));
        return Task.Delay(Random.Shared.Next(min, max), cancellationToken);
    }

    public async Task<(RemoteServerType ServerType, PublicSystemInfoDto? Info)> DetectServerTypeAsync(
        string serverUrl,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = serverUrl.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return (RemoteServerType.Auto, null);
        }

        // Probe Silo (/api/v2/health) first so SPA HTML fallbacks on /System/Info/Public don't delay detection
        var (isSilo, siloInfo, _) = await _silo.CheckHealthAsync(baseUrl, cancellationToken).ConfigureAwait(false);
        if (isSilo && siloInfo != null)
        {
            return (RemoteServerType.Silo, siloInfo);
        }

        // Probe Jellyfin native (/System/Info/Public) then Emby (/emby/System/Info/Public)
        var candidates = new[]
        {
            (Prefix: string.Empty, FallbackType: RemoteServerType.Jellyfin),
            (Prefix: "/emby", FallbackType: RemoteServerType.Emby)
        };

        foreach (var (prefix, fallbackType) in candidates)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}{prefix}/System/Info/Public");
                PrepareHeaders(req);
                using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    continue;
                }

                var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var info = JsonSerializer.Deserialize<PublicSystemInfoDto>(json, JsonOpts);
                if (info == null)
                {
                    continue;
                }

                var detected = fallbackType;
                if (!string.IsNullOrWhiteSpace(info.ProductName))
                {
                    if (info.ProductName.Contains("Jellyfin", StringComparison.OrdinalIgnoreCase))
                    {
                        detected = RemoteServerType.Jellyfin;
                    }
                    else if (info.ProductName.Contains("Emby", StringComparison.OrdinalIgnoreCase))
                    {
                        detected = RemoteServerType.Emby;
                    }
                }

                return (detected, info);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Probe failed for {Url}{Prefix}/System/Info/Public", baseUrl, prefix);
            }
        }

        return (RemoteServerType.Auto, null);
    }

    public async Task<bool> CheckServerHealthAsync(
        EmbyServerProfile profile,
        CancellationToken cancellationToken = default,
        bool force = false)
    {
        if (!force && profile.LastHealthCheckUtc.HasValue && (DateTime.UtcNow - profile.LastHealthCheckUtc.Value).TotalSeconds < 60)
        {
            return profile.IsOnline;
        }

        var baseUrl = profile.GetNormalizedUrl();
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            profile.IsOnline = false;
            profile.LastHealthCheckUtc = DateTime.UtcNow;
            profile.LastError = "Server URL is empty";
            return false;
        }

        try
        {
            if (profile.ServerType == RemoteServerType.Auto && profile.DetectedServerType == RemoteServerType.Auto)
            {
                var (detected, info) = await DetectServerTypeAsync(baseUrl, cancellationToken).ConfigureAwait(false);
                if (info != null)
                {
                    profile.DetectedServerType = detected;
                    if (!string.IsNullOrWhiteSpace(info.Id))
                    {
                        profile.ServerId = info.Id;
                    }
                    profile.IsOnline = true;
                    profile.LastHealthCheckUtc = DateTime.UtcNow;
                    profile.LastError = string.Empty;
                    return true;
                }
            }
            else if (profile.GetEffectiveServerType() == RemoteServerType.Silo)
            {
                var (ok, info, err) = await _silo.CheckHealthAsync(baseUrl, cancellationToken).ConfigureAwait(false);
                if (ok && info != null && !string.IsNullOrWhiteSpace(info.Id))
                {
                    profile.ServerId = info.Id;
                }
                profile.IsOnline = ok;
                profile.LastHealthCheckUtc = DateTime.UtcNow;
                profile.LastError = ok ? string.Empty : err;
                return ok;
            }
            else
            {
                var prefix = profile.GetApiPrefix();
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}{prefix}/System/Info/Public");
                PrepareHeaders(req);
                using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    profile.IsOnline = true;
                    profile.LastHealthCheckUtc = DateTime.UtcNow;
                    profile.LastError = string.Empty;
                    return true;
                }

                profile.IsOnline = false;
                profile.LastHealthCheckUtc = DateTime.UtcNow;
                profile.LastError = $"HTTP {(int)resp.StatusCode}";
                return false;
            }
        }
        catch (Exception ex)
        {
            profile.IsOnline = false;
            profile.LastHealthCheckUtc = DateTime.UtcNow;
            profile.LastError = ex.Message;
            return false;
        }

        profile.IsOnline = false;
        profile.LastHealthCheckUtc = DateTime.UtcNow;
        profile.LastError = "Unreachable";
        return false;
    }

    public async Task<EmbyAuthResponse?> AuthenticateByNameAsync(
        string serverUrl,
        string username,
        string password,
        RemoteServerType serverType = RemoteServerType.Auto,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = serverUrl.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(username))
        {
            return null;
        }

        var effectiveType = serverType;
        if (effectiveType == RemoteServerType.Auto)
        {
            var (detected, _) = await DetectServerTypeAsync(baseUrl, cancellationToken).ConfigureAwait(false);
            effectiveType = detected != RemoteServerType.Auto ? detected : RemoteServerType.Emby;
        }

        if (effectiveType == RemoteServerType.Silo)
        {
            return await _silo.AuthenticateAsync(baseUrl, username, password, cancellationToken).ConfigureAwait(false);
        }

        var prefix = EmbyServerProfile.GetApiPrefix(effectiveType);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}{prefix}/Users/AuthenticateByName");
            PrepareHeaders(req);
            var payload = JsonSerializer.Serialize(new { Username = username.Trim(), Pw = password });
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("{ServerType} AuthenticateByName failed with HTTP {Status} on {Url}", effectiveType, (int)resp.StatusCode, baseUrl);
                return null;
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<EmbyAuthResponse>(json, JsonOpts);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error authenticating against {ServerType} server {Url}", effectiveType, baseUrl);
            return null;
        }
    }

    public async Task<QuickConnectResultDto?> InitiateQuickConnectAsync(
        string serverUrl,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = serverUrl.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return null;
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/QuickConnect/Initiate");
            PrepareHeaders(req);
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<QuickConnectResultDto>(json, JsonOpts);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "QuickConnect Initiate failed on {Url}", baseUrl);
            return null;
        }
    }

    public async Task<EmbyAuthResponse?> AuthenticateWithQuickConnectAsync(
        string serverUrl,
        string secret,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = serverUrl.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(secret))
        {
            return null;
        }

        try
        {
            using var checkReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/QuickConnect/Connect?secret={Uri.EscapeDataString(secret)}");
            PrepareHeaders(checkReq);
            using var checkResp = await _httpClient.SendAsync(checkReq, cancellationToken).ConfigureAwait(false);
            if (!checkResp.IsSuccessStatusCode)
            {
                return null;
            }

            var checkJson = await checkResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var status = JsonSerializer.Deserialize<QuickConnectResultDto>(checkJson, JsonOpts);
            if (status == null || !status.Authenticated)
            {
                return null;
            }

            using var authReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/Users/AuthenticateWithQuickConnect");
            PrepareHeaders(authReq);
            authReq.Content = new StringContent(JsonSerializer.Serialize(new { Secret = secret }), Encoding.UTF8, "application/json");
            using var authResp = await _httpClient.SendAsync(authReq, cancellationToken).ConfigureAwait(false);
            if (!authResp.IsSuccessStatusCode)
            {
                return null;
            }

            var authJson = await authResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<EmbyAuthResponse>(authJson, JsonOpts);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "QuickConnect authentication failed on {Url}", baseUrl);
            return null;
        }
    }

    public async Task<(string BaseUrl, string Token, string UserId, string ServerId)> EnsureAuthenticatedAsync(
        string? jellyfinUserOrId = null,
        CancellationToken cancellationToken = default)
    {
        var config = Config;
        var account = config.GetAccountForUser(jellyfinUserOrId);

        var baseUrl = config.GetNormalizedEmbyServerUrl(account?.EmbyServerUrl);
        var token = !string.IsNullOrWhiteSpace(account?.AccessToken) ? account!.AccessToken : config.EmbyApiKey;
        var uid = !string.IsNullOrWhiteSpace(account?.EmbyUserId) ? account!.EmbyUserId : config.EmbyUserId;
        var srvId = !string.IsNullOrWhiteSpace(account?.ServerId) ? account!.ServerId : config.EmbyServerId;
        var user = !string.IsNullOrWhiteSpace(account?.EmbyUsername) ? account!.EmbyUsername : config.EmbyUsername;
        var pass = !string.IsNullOrWhiteSpace(account?.EmbyPassword) ? account!.EmbyPassword : config.EmbyPassword;

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return (string.Empty, string.Empty, string.Empty, string.Empty);
        }

        var effectiveType = config.EmbyServerType != RemoteServerType.Auto
            ? config.EmbyServerType
            : config.EmbyDetectedServerType;
        var needsReauth = (!config.EmbyLastAuthUtc.HasValue || (DateTime.UtcNow - config.EmbyLastAuthUtc.Value).TotalDays >= 3)
            && !string.IsNullOrWhiteSpace(user) && !string.IsNullOrWhiteSpace(pass);

        if (!needsReauth && !string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(uid))
        {
            return (baseUrl, token, uid, srvId);
        }

        if (!string.IsNullOrWhiteSpace(user) && !string.IsNullOrWhiteSpace(pass))
        {
            if (effectiveType == RemoteServerType.Auto)
            {
                var (detected, _) = await DetectServerTypeAsync(baseUrl, cancellationToken).ConfigureAwait(false);
                if (detected != RemoteServerType.Auto)
                {
                    effectiveType = detected;
                    config.EmbyDetectedServerType = detected;
                }
            }

            var auth = await AuthenticateByNameAsync(baseUrl, user, pass, effectiveType, cancellationToken).ConfigureAwait(false);
            if (auth != null && !string.IsNullOrWhiteSpace(auth.AccessToken))
            {
                token = auth.AccessToken;
                uid = auth.User?.Id ?? string.Empty;
                srvId = auth.ServerId;

                if (account != null && !string.IsNullOrWhiteSpace(account.JellyfinUser))
                {
                    account.AccessToken = token;
                    account.EmbyUserId = uid;
                    account.ServerId = srvId;
                }

                config.EmbyApiKey = token;
                config.EmbyUserId = uid;
                config.EmbyServerId = srvId;
                config.EmbyLastAuthUtc = DateTime.UtcNow;

                Plugin.Instance?.SaveConfiguration();
                return (baseUrl, token, uid, srvId);
            }
        }

        return (baseUrl, token ?? string.Empty, uid ?? string.Empty, srvId ?? string.Empty);
    }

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
            _logger.LogWarning(ex, "Failed fetching remote items ({Types}) from {Url}", includeItemTypes, baseUrl);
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
            _logger.LogDebug(ex, "Could not fetch remote item {ItemId} from {Url}", embyItemId, baseUrl);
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
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(uid)) return null;

        if (profile.GetEffectiveServerType() == RemoteServerType.Silo)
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

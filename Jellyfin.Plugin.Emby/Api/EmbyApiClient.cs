using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Api;

public sealed partial class EmbyApiClient : IDisposable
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
                _logger.LogDebug(ex, "Probe failed for {Url}{Prefix}/System/Info/Public", LogSanitizer.Sanitize(baseUrl), prefix);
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
                _logger.LogWarning("{ServerType} AuthenticateByName failed with HTTP {Status} on {Url}", effectiveType, (int)resp.StatusCode, LogSanitizer.Sanitize(baseUrl));
                return null;
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<EmbyAuthResponse>(json, JsonOpts);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error authenticating against {ServerType} server {Url}", effectiveType, LogSanitizer.Sanitize(baseUrl));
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
            _logger.LogWarning(ex, "QuickConnect Initiate failed on {Url}", LogSanitizer.Sanitize(baseUrl));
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
            _logger.LogWarning(ex, "QuickConnect authentication failed on {Url}", LogSanitizer.Sanitize(baseUrl));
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

}

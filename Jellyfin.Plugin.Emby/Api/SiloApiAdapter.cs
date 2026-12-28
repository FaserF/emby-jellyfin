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
            _logger.LogDebug(ex, "Silo health probe failed for {Url}", LogSanitizer.Sanitize(baseUrl));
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
                _logger.LogWarning("Silo auth failed with HTTP {Status} on {Url}", (int)resp.StatusCode, LogSanitizer.Sanitize(baseUrl));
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
            _logger.LogError(ex, "Error authenticating against Silo server {Url}", LogSanitizer.Sanitize(baseUrl));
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

}

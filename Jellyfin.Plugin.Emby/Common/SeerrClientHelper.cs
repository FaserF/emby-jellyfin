using System.Net;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Emby.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Common;

public sealed record SeerrConnectionCheckResult(
    bool Ok,
    string Details,
    string? Version = null,
    bool Authenticated = false,
    string? JellyfinTarget = null,
    string? Warning = null);

/// <summary>
/// Shared helper for Seerr (Jellyseerr) API calls with local host fallback, authenticated connection checks,
/// proper Jellyfin library sync/enable queries, and request cancellation logging.
/// </summary>
public static class SeerrClientHelper
{
    private static DateTimeOffset _lastSeerrAvailabilitySyncUtc = DateTimeOffset.MinValue;
    private static readonly object SyncTimeLock = new();

    public static IReadOnlyList<string> ResolveCandidateBaseUrls(string? seerrUrl)
    {
        if (string.IsNullOrWhiteSpace(seerrUrl))
        {
            return Array.Empty<string>();
        }

        var trimmed = seerrUrl.Trim().TrimEnd('/');
        var list = new List<string> { trimmed };
        if (trimmed.Contains("//jellyseerr:", StringComparison.OrdinalIgnoreCase) &&
            !list.Any(u => string.Equals(u, "http://127.0.0.1:5055", StringComparison.OrdinalIgnoreCase)))
        {
            list.Add("http://127.0.0.1:5055");
        }

        return list;
    }

    public static async Task<SeerrConnectionCheckResult> TestConnectionAsync(
        HttpClient http,
        string seerrUrl,
        string? apiKey,
        CancellationToken cancellationToken = default)
    {
        var candidates = ResolveCandidateBaseUrls(seerrUrl);
        if (candidates.Count == 0)
        {
            return new SeerrConnectionCheckResult(false, "Seerr URL is required.");
        }

        string? workingBase = null;
        string? version = null;
        string lastError = "Unreachable";

        foreach (var candidate in candidates)
        {
            try
            {
                using var statusReq = new HttpRequestMessage(HttpMethod.Get, $"{candidate}/api/v1/status");
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    statusReq.Headers.TryAddWithoutValidation("X-Api-Key", apiKey.Trim());
                }

                using var statusResp = await http.SendAsync(statusReq, cancellationToken).ConfigureAwait(false);
                if (!statusResp.IsSuccessStatusCode)
                {
                    lastError = $"HTTP {(int)statusResp.StatusCode}";
                    continue;
                }

                var json = await statusResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                version = doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : "online";
                workingBase = candidate;
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = $"Unreachable: {ex.Message}";
            }
        }

        if (workingBase == null)
        {
            return new SeerrConnectionCheckResult(false, lastError);
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new SeerrConnectionCheckResult(true, $"Connected (v{version}, unauthenticated)", version, Authenticated: false);
        }

        // Verify API key against an authenticated endpoint
        using (var authReq = new HttpRequestMessage(HttpMethod.Get, $"{workingBase}/api/v1/settings/main"))
        {
            authReq.Headers.TryAddWithoutValidation("X-Api-Key", apiKey.Trim());
            using var authResp = await http.SendAsync(authReq, cancellationToken).ConfigureAwait(false);
            if (authResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new SeerrConnectionCheckResult(false, $"Unauthorized (HTTP {(int)authResp.StatusCode}) - Check API Key", version, Authenticated: false);
            }

            if (!authResp.IsSuccessStatusCode)
            {
                return new SeerrConnectionCheckResult(false, $"API key check failed (HTTP {(int)authResp.StatusCode})", version, Authenticated: false);
            }
        }

        string? jfTarget = null;
        string? warning = null;
        try
        {
            using var jfReq = new HttpRequestMessage(HttpMethod.Get, $"{workingBase}/api/v1/settings/jellyfin");
            jfReq.Headers.TryAddWithoutValidation("X-Api-Key", apiKey.Trim());
            using var jfResp = await http.SendAsync(jfReq, cancellationToken).ConfigureAwait(false);
            if (jfResp.IsSuccessStatusCode)
            {
                var jfJson = await jfResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var jfDoc = JsonDocument.Parse(jfJson);
                var ip = jfDoc.RootElement.TryGetProperty("ip", out var ipEl) ? ipEl.GetString() : null;
                var port = jfDoc.RootElement.TryGetProperty("port", out var portEl) && portEl.TryGetInt32(out var pVal) ? pVal : 0;
                var useSsl = jfDoc.RootElement.TryGetProperty("useSsl", out var sslEl) && sslEl.ValueKind == JsonValueKind.True;
                if (!string.IsNullOrWhiteSpace(ip))
                {
                    jfTarget = $"{(useSsl ? "https" : "http")}://{ip}:{port}";
                    if (!useSsl && port == 80 && ip.Contains("jellyfin", StringComparison.OrdinalIgnoreCase))
                    {
                        warning = $"Seerr Jellyfin target is {jfTarget}; standard Jellyfin container port is 8096.";
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warning = $"Could not inspect Seerr Jellyfin settings: {ex.Message}";
        }

        var details = warning == null
            ? $"Connected (v{version}, API key verified)"
            : $"Connected (v{version}, API key verified) - Warning: {warning}";
        return new SeerrConnectionCheckResult(true, details, version, Authenticated: true, JellyfinTarget: jfTarget, Warning: warning);
    }

    public static async Task TriggerLibrarySyncAndScanAsync(
        HttpClient http,
        PluginConfiguration config,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(config.SeerrUrl) || string.IsNullOrWhiteSpace(config.SeerrApiKey))
        {
            return;
        }

        var candidates = ResolveCandidateBaseUrls(config.SeerrUrl);
        var apiKey = config.SeerrApiKey.Trim();
        var enabledNewLibs = false;
        string? workingBase = null;

        try
        {
            string? libsJson = null;
            foreach (var candidate in candidates)
            {
                try
                {
                    using var syncReq = new HttpRequestMessage(HttpMethod.Post, $"{candidate}/api/v1/settings/jellyfin/library/sync");
                    syncReq.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
                    using var syncResp = await http.SendAsync(syncReq, cancellationToken).ConfigureAwait(false);
                    if (syncResp.IsSuccessStatusCode)
                    {
                        workingBase = candidate;
                        libsJson = await syncResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    }

                    logger.LogWarning("Seerr Jellyfin library sync on {Url} returned HTTP {Status}; falling back to cached library list.", candidate, (int)syncResp.StatusCode);
                    using var listReq = new HttpRequestMessage(HttpMethod.Get, $"{candidate}/api/v1/settings/jellyfin/library");
                    listReq.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
                    using var listResp = await http.SendAsync(listReq, cancellationToken).ConfigureAwait(false);
                    if (listResp.IsSuccessStatusCode)
                    {
                        workingBase = candidate;
                        libsJson = await listResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    }
                }
                catch (HttpRequestException ex) when (candidate != candidates[^1])
                {
                    logger.LogDebug(ex, "Seerr library sync failed on {BaseUrl}; retrying fallback host", candidate);
                }
            }

            if (workingBase == null)
            {
                logger.LogWarning("Could not reach Seerr at {Url} to sync Jellyfin libraries.", config.SeerrUrl);
                return;
            }

            if (!string.IsNullOrWhiteSpace(libsJson))
            {
                var toEnableIds = CollectLibraryIdsToEnable(libsJson, config);
                foreach (var libId in toEnableIds)
                {
                    using var enableReq = new HttpRequestMessage(HttpMethod.Put, $"{workingBase}/api/v1/settings/jellyfin/library/{Uri.EscapeDataString(libId)}")
                    {
                        Content = new StringContent("{\"enabled\":true}", Encoding.UTF8, "application/json")
                    };
                    enableReq.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
                    using var enableResp = await http.SendAsync(enableReq, cancellationToken).ConfigureAwait(false);
                    if (enableResp.IsSuccessStatusCode)
                    {
                        enabledNewLibs = true;
                        logger.LogInformation("Enabled Jellyfin library '{Id}' in Seerr", libId);
                    }
                    else
                    {
                        logger.LogWarning("Enabling Jellyfin library '{Id}' in Seerr returned HTTP {Status}", libId, (int)enableResp.StatusCode);
                    }
                }
            }

            var jobName = enabledNewLibs ? "jellyfin-full-scan" : "jellyfin-recently-added-scan";
            using var jobReq = new HttpRequestMessage(HttpMethod.Post, $"{workingBase}/api/v1/settings/jobs/{jobName}/run");
            jobReq.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
            using var jobResp = await http.SendAsync(jobReq, cancellationToken).ConfigureAwait(false);
            if (jobResp.IsSuccessStatusCode)
            {
                logger.LogInformation("Triggered Seerr {Job} (HTTP {Status})", jobName, (int)jobResp.StatusCode);
            }
            else
            {
                logger.LogWarning("Failed to trigger Seerr {Job} (HTTP {Status})", jobName, (int)jobResp.StatusCode);
            }

            var runAvail = false;
            lock (SyncTimeLock)
            {
                if ((DateTimeOffset.UtcNow - _lastSeerrAvailabilitySyncUtc) >= TimeSpan.FromMinutes(15))
                {
                    _lastSeerrAvailabilitySyncUtc = DateTimeOffset.UtcNow;
                    runAvail = true;
                }
            }

            if (runAvail)
            {
                using var availReq = new HttpRequestMessage(HttpMethod.Post, $"{workingBase}/api/v1/settings/jobs/availability-sync/run");
                availReq.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
                using var availResp = await http.SendAsync(availReq, cancellationToken).ConfigureAwait(false);
                if (availResp.IsSuccessStatusCode)
                {
                    logger.LogInformation("Triggered Seerr availability-sync (HTTP {Status})", (int)availResp.StatusCode);
                }
                else
                {
                    logger.LogWarning("Failed to trigger Seerr availability-sync (HTTP {Status})", (int)availResp.StatusCode);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not trigger Seerr scan after Emby sync");
        }
    }

    internal static List<string> CollectLibraryIdsToEnable(string libsJson, PluginConfiguration config)
    {
        var ids = new List<string>();
        using var doc = JsonDocument.Parse(libsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return ids;
        }

        var desiredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            !string.IsNullOrWhiteSpace(config.TargetMoviesLibraryName) ? config.TargetMoviesLibraryName : "Filme (Emby)",
            !string.IsNullOrWhiteSpace(config.TargetSeriesLibraryName) ? config.TargetSeriesLibraryName : "Serien (Emby)",
            "Filme",
            "Serien",
            "Dexter",
            "AnimeKai"
        };
        foreach (var p in config.GetEffectiveServerProfiles().Where(p => p.EnableLibraryFederation && p.LibraryMode == ProfileLibraryMode.Dedicated))
        {
            desiredNames.Add(p.GetEffectiveMoviesLibraryName());
            desiredNames.Add(p.GetEffectiveSeriesLibraryName());
        }

        foreach (var lib in doc.RootElement.EnumerateArray())
        {
            var id = lib.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            var name = lib.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
            var isEnabled = lib.TryGetProperty("enabled", out var enEl) && enEl.ValueKind == JsonValueKind.True;
            if (!string.IsNullOrWhiteSpace(id) && !isEnabled && !string.IsNullOrWhiteSpace(name) && desiredNames.Contains(name))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    public static async Task CancelRequestAsync(
        HttpClient http,
        string seerrUrl,
        string apiKey,
        string requestId,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(seerrUrl) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(requestId))
        {
            return;
        }

        var candidates = ResolveCandidateBaseUrls(seerrUrl);
        foreach (var candidate in candidates)
        {
            var delUrl = $"{candidate}/api/v1/request/{Uri.EscapeDataString(requestId)}";
            try
            {
                using var delReq = new HttpRequestMessage(HttpMethod.Delete, delUrl);
                delReq.Headers.TryAddWithoutValidation("X-Api-Key", apiKey.Trim());
                using var delResp = await http.SendAsync(delReq, cancellationToken).ConfigureAwait(false);
                if (delResp.IsSuccessStatusCode)
                {
                    logger.LogInformation("Cancelled Seerr request {RequestId} via {BaseUrl}", requestId, candidate);
                }
                else
                {
                    logger.LogWarning("Cancelling Seerr request {RequestId} via {Url} returned HTTP {Status}", requestId, delUrl, (int)delResp.StatusCode);
                }

                return;
            }
            catch (HttpRequestException ex) when (candidate != candidates[^1])
            {
                logger.LogDebug(ex, "Seerr cancel request failed on {BaseUrl}; retrying fallback host", candidate);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not cancel Seerr request {RequestId}", requestId);
                return;
            }
        }
    }
}

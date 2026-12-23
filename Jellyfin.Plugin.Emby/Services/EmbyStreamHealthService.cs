using System.Net;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Services;

/// <summary>
/// Validates federated Emby/Jellyfin .strm URLs against their upstream servers.
/// Removes permanently dead (HTTP 404/410) .strm/.nfo pairs and empty series directories
/// without ever logging raw API keys or tokens.
/// </summary>
public static class EmbyStreamHealthService
{
    private static readonly Regex ApiKeyQueryRegex = new(@"([?&]api_key=)[^&\s]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TokenQueryRegex = new(@"([?&](?:token|X-Emby-Token)=)[^&\s]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public sealed record HealthSummary(int Checked, int Healthy, int RemovedDead, int RemovedEmptyDirs, int SkippedTransient);

    public static string RedactSecrets(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        var redacted = ApiKeyQueryRegex.Replace(url, "$1[REDACTED]");
        return TokenQueryRegex.Replace(redacted, "$1[REDACTED]");
    }

    public static bool IsSignedUrlExpired(string url, DateTimeOffset nowUtc, int safetyMarginSeconds = 60)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var match = Regex.Match(url, @"[?&]exp=(\d+)", RegexOptions.IgnoreCase);
        if (!match.Success || !long.TryParse(match.Groups[1].Value, out var expUnix))
        {
            return false;
        }

        return expUnix <= nowUtc.ToUnixTimeSeconds() + safetyMarginSeconds;
    }

    public static async Task<HealthSummary> PruneDeadStrmsAsync(
        HttpClient httpClient,
        PluginConfiguration config,
        ILogger logger,
        CancellationToken cancellationToken,
        int maxConcurrency = 6)
    {
        var rootDir = !string.IsNullOrWhiteSpace(config.StrmLibraryPath) ? config.StrmLibraryPath.Trim() : "/data/emby";
        var profilesDir = Path.Combine(rootDir, "profiles");
        var scanRoots = new List<string>();
        if (Directory.Exists(profilesDir))
        {
            scanRoots.Add(profilesDir);
        }
        else if (Directory.Exists(rootDir))
        {
            scanRoots.Add(rootDir);
        }

        if (scanRoots.Count == 0)
        {
            return new HealthSummary(0, 0, 0, 0, 0);
        }

        var strmFiles = scanRoots
            .SelectMany(r => Directory.EnumerateFiles(r, "*.strm", SearchOption.AllDirectories))
            .Where(f => !string.Equals(Path.GetFileName(f), "trailer.strm", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (strmFiles.Count == 0)
        {
            return new HealthSummary(0, 0, 0, 0, 0);
        }

        // Group by host so we skip an entire host if it is offline/unreachable (5xx/timeout) rather than deleting healthy libraries.
        var byHost = new Dictionary<string, List<(string Path, string Url)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in strmFiles)
        {
            string url;
            try
            {
                url = File.ReadAllText(path).Trim();
            }
            catch
            {
                continue;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }

            if (!byHost.TryGetValue(uri.Host, out var list))
            {
                list = new List<(string, string)>();
                byHost[uri.Host] = list;
            }
            list.Add((path, url));
        }

        var checkedCount = 0;
        var healthy = 0;
        var removedDead = 0;
        var skippedTransient = 0;
        var deadParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var semaphore = new SemaphoreSlim(Math.Max(1, maxConcurrency));

        var publicHost = Uri.TryCreate(config.GetPublicServerUrl(), UriKind.Absolute, out var pubUri)
            ? pubUri.Host
            : string.Empty;

        foreach (var (host, items) in byHost)
        {
            // Skip internal/self-proxy Jellyfin URLs during direct remote HEAD checks.
            if (host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(publicHost) && host.Equals(publicHost, StringComparison.OrdinalIgnoreCase)) ||
                items.All(i => i.Url.Contains("/api/embyPlugin/stream/", StringComparison.OrdinalIgnoreCase)))
            {
                skippedTransient += items.Count;
                continue;
            }

            var hostReachable = await ProbeHostReachableAsync(httpClient, items[0].Url, cancellationToken).ConfigureAwait(false);
            if (!hostReachable)
            {
                logger.LogInformation("EmbyStreamHealthService: skipping host {Host} ({Count} STRMs) because probe was unreachable/5xx.", host, items.Count);
                skippedTransient += items.Count;
                continue;
            }

            // Sample first item per series to avoid hammering upstream servers with thousands of duplicate calls.
            var bySeries = items.GroupBy(i => GetSeriesRoot(i.Path), StringComparer.OrdinalIgnoreCase).ToList();
            var tasks = bySeries.Select(async seriesGroup =>
            {
                await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var sample = seriesGroup.First();
                    var status = await CheckUrlStatusAsync(httpClient, sample.Url, cancellationToken).ConfigureAwait(false);
                    Interlocked.Increment(ref checkedCount);

                    if (status is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                    {
                        // Confirm with a second item in the series if available before removing.
                        var second = seriesGroup.Skip(1).FirstOrDefault();
                        var confirmDead = second.Path == null;
                        if (!confirmDead)
                        {
                            var status2 = await CheckUrlStatusAsync(httpClient, second.Url, cancellationToken).ConfigureAwait(false);
                            Interlocked.Increment(ref checkedCount);
                            confirmDead = status2 is HttpStatusCode.NotFound or HttpStatusCode.Gone;
                        }

                        if (confirmDead)
                        {
                            foreach (var dead in seriesGroup)
                            {
                                DeleteStrmAndSidecar(dead.Path, logger);
                                Interlocked.Increment(ref removedDead);
                                lock (deadParents)
                                {
                                    var seriesRoot = GetSeriesRoot(dead.Path);
                                    if (!string.IsNullOrWhiteSpace(seriesRoot))
                                    {
                                        deadParents.Add(seriesRoot);
                                    }
                                }
                            }

                            logger.LogWarning(
                                "EmbyStreamHealthService: pruned {Count} dead (HTTP {Status}) STRM(s) for '{Series}' (sample: {Url})",
                                seriesGroup.Count(),
                                (int)status,
                                Path.GetFileName(GetSeriesRoot(sample.Path)),
                                RedactSecrets(sample.Url));
                        }
                        else
                        {
                            // Only the single episode is 404 — remove just that one.
                            DeleteStrmAndSidecar(sample.Path, logger);
                            Interlocked.Increment(ref removedDead);
                            logger.LogWarning(
                                "EmbyStreamHealthService: pruned dead episode STRM (HTTP {Status}): {File}",
                                (int)status,
                                Path.GetFileName(sample.Path));
                        }
                    }
                    else if (status.HasValue && (int)status.Value >= 200 && (int)status.Value < 400)
                    {
                        Interlocked.Add(ref healthy, seriesGroup.Count());
                    }
                    else
                    {
                        Interlocked.Add(ref skippedTransient, seriesGroup.Count());
                    }
                }
                finally
                {
                    semaphore.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        var removedEmptyDirs = 0;
        foreach (var dir in deadParents)
        {
            if (TryRemoveEmptySeriesDir(dir))
            {
                removedEmptyDirs++;
            }
        }

        if (removedDead > 0 || removedEmptyDirs > 0)
        {
            logger.LogInformation(
                "EmbyStreamHealthService: checked {Checked}, healthy {Healthy}, removed {Dead} dead STRMs, {Dirs} empty dirs, skipped {Skipped}.",
                checkedCount, healthy, removedDead, removedEmptyDirs, skippedTransient);
        }

        return new HealthSummary(checkedCount, healthy, removedDead, removedEmptyDirs, skippedTransient);
    }

    private static async Task<bool> ProbeHostReachableAsync(HttpClient http, string sampleUrl, CancellationToken cancellationToken)
    {
        var status = await CheckUrlStatusAsync(http, sampleUrl, cancellationToken).ConfigureAwait(false);
        // If we get any 2xx/3xx/4xx response (including 404/401/403), the host is online and responding to HTTP.
        return status.HasValue && (int)status.Value >= 200 && (int)status.Value < 500;
    }

    internal static async Task<HttpStatusCode?> CheckUrlStatusAsync(HttpClient http, string url, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.MethodNotAllowed)
            {
                using var getReq = new HttpRequestMessage(HttpMethod.Get, url);
                getReq.Headers.TryAddWithoutValidation("Range", "bytes=0-0");
                using var getResp = await http.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                return getResp.StatusCode;
            }

            return resp.StatusCode;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    private static string GetSeriesRoot(string strmPath)
    {
        var parent = Path.GetDirectoryName(strmPath);
        if (string.IsNullOrWhiteSpace(parent)) return string.Empty;
        var dirName = Path.GetFileName(parent);
        if (dirName.StartsWith("Season ", StringComparison.OrdinalIgnoreCase) ||
            dirName.Equals("Specials", StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetDirectoryName(parent) ?? parent;
        }

        return parent;
    }

    private static void DeleteStrmAndSidecar(string strmPath, ILogger logger)
    {
        try
        {
            if (File.Exists(strmPath)) File.Delete(strmPath);
            var nfo = Path.ChangeExtension(strmPath, ".nfo");
            if (File.Exists(nfo)) File.Delete(nfo);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not delete dead STRM {Path}", strmPath);
        }
    }

    private static bool TryRemoveEmptySeriesDir(string seriesDir)
    {
        if (!Directory.Exists(seriesDir)) return false;
        var hasMedia = Directory.EnumerateFiles(seriesDir, "*.*", SearchOption.AllDirectories)
            .Any(f => string.Equals(Path.GetExtension(f), ".strm", StringComparison.OrdinalIgnoreCase) &&
                      !string.Equals(Path.GetFileName(f), "trailer.strm", StringComparison.OrdinalIgnoreCase));
        if (hasMedia) return false;

        try
        {
            Directory.Delete(seriesDir, recursive: true);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

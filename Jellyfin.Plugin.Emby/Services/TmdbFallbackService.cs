using System.Collections.Concurrent;
using System.Text.Json;
using System.Xml.Linq;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Services;

/// <summary>
/// Lightweight TMDb fallback for federated series/episodes that lack upstream ProviderIds or have missing/boilerplate overviews.
/// </summary>
public static class TmdbFallbackService
{
    private static readonly ConcurrentDictionary<string, string?> SeriesIdCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<(string TmdbId, int Season), Dictionary<int, (string? Name, string? Overview)>> SeasonCache = new();
    private static string? _discoveredKey;

    public static string? ResolveApiKey(string? configuredKey = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredKey))
        {
            return configuredKey.Trim();
        }

        if (!string.IsNullOrWhiteSpace(_discoveredKey))
        {
            return _discoveredKey;
        }

        var envKey = Environment.GetEnvironmentVariable("TMDB_API_KEY");
        if (!string.IsNullOrWhiteSpace(envKey))
        {
            _discoveredKey = envKey.Trim();
            return _discoveredKey;
        }

        var streamHubXml = "/config/data/plugins/configurations/Jellyfin.Plugin.StreamHub.xml";
        try
        {
            if (File.Exists(streamHubXml))
            {
                var doc = XDocument.Load(streamHubXml);
                var val = doc.Descendants("TmdbApiKey").FirstOrDefault()?.Value?.Trim();
                if (!string.IsNullOrWhiteSpace(val))
                {
                    _discoveredKey = val;
                    return _discoveredKey;
                }
            }
        }
        catch
        {
            // Ignore optional discovery error
        }

        return null;
    }

    public static async Task EnrichSeriesAndEpisodesAsync(
        HttpClient httpClient,
        EmbyItemDto series,
        IReadOnlyList<EmbyItemDto> episodes,
        IReadOnlySet<string>? repeatingEpisodePlots,
        string? configuredApiKey,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        var needsEpisodes = episodes.Any(ep =>
            string.IsNullOrWhiteSpace(ep.Overview) ||
            EmbyNfoFormatter.IsPlaceholderOverview(ep.Overview, repeatingEpisodePlots) ||
            EmbyNfoFormatter.IsGenericEpisodeTitle(ep.Name));

        var tmdbId = series.GetProviderId("Tmdb");
        if (!needsEpisodes && !string.IsNullOrWhiteSpace(tmdbId))
        {
            return;
        }

        var apiKey = ResolveApiKey(configuredApiKey);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(tmdbId))
        {
            tmdbId = await SearchTvIdAsync(httpClient, apiKey, series.Name, series.OriginalTitle, series.ProductionYear, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(tmdbId))
            {
                series.ProviderIds ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                series.ProviderIds["Tmdb"] = tmdbId;
            }
        }

        if (string.IsNullOrWhiteSpace(tmdbId) || !needsEpisodes)
        {
            return;
        }

        foreach (var ep in episodes)
        {
            var missingPlot = string.IsNullOrWhiteSpace(ep.Overview) ||
                              EmbyNfoFormatter.IsPlaceholderOverview(ep.Overview, repeatingEpisodePlots);
            var genericTitle = EmbyNfoFormatter.IsGenericEpisodeTitle(ep.Name);
            if (!missingPlot && !genericTitle)
            {
                continue;
            }

            var seasonNum = ep.ParentIndexNumber ?? 1;
            var epNum = ep.IndexNumber ?? 0;
            if (epNum <= 0)
            {
                continue;
            }

            var seasonMap = await GetSeasonEpisodesAsync(httpClient, apiKey, tmdbId, seasonNum, cancellationToken).ConfigureAwait(false);
            if (seasonMap.TryGetValue(epNum, out var tmdbEp))
            {
                if (missingPlot && !string.IsNullOrWhiteSpace(tmdbEp.Overview))
                {
                    ep.Overview = tmdbEp.Overview;
                }

                if (genericTitle && !string.IsNullOrWhiteSpace(tmdbEp.Name))
                {
                    ep.Name = tmdbEp.Name;
                }
            }
        }

        logger?.LogDebug("TMDb fallback enriched series '{Series}' (tmdb={TmdbId})", series.Name, tmdbId);
    }

    private static async Task<string?> SearchTvIdAsync(
        HttpClient httpClient,
        string apiKey,
        string title,
        string? originalTitle,
        int? year,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"{title}|{year}";
        if (SeriesIdCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var cleanTitle = EmbyNfoFormatter.CleanTitle(title, year);
        var queries = new List<(string Query, int? Year)> { (cleanTitle, year), (cleanTitle, null) };
        if (!string.IsNullOrWhiteSpace(originalTitle) && !string.Equals(originalTitle, title, StringComparison.OrdinalIgnoreCase))
        {
            queries.Add((EmbyNfoFormatter.CleanTitle(originalTitle, year), year));
        }

        foreach (var (q, y) in queries)
        {
            if (string.IsNullOrWhiteSpace(q))
            {
                continue;
            }

            try
            {
                var url = $"https://api.themoviedb.org/3/search/tv?api_key={Uri.EscapeDataString(apiKey)}&query={Uri.EscapeDataString(q)}";
                if (y is > 1900)
                {
                    url += $"&first_air_date_year={y.Value}";
                }

                using var resp = await httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    continue;
                }

                var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
                {
                    foreach (var r in results.EnumerateArray())
                    {
                        if (r.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out var idVal) && idVal > 0)
                        {
                            var found = idVal.ToString();
                            SeriesIdCache[cacheKey] = found;
                            return found;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Ignore transient search error
            }
        }

        SeriesIdCache[cacheKey] = null;
        return null;
    }

    private static async Task<Dictionary<int, (string? Name, string? Overview)>> GetSeasonEpisodesAsync(
        HttpClient httpClient,
        string apiKey,
        string tmdbId,
        int seasonNum,
        CancellationToken cancellationToken)
    {
        var key = (tmdbId, seasonNum);
        if (SeasonCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var map = new Dictionary<int, (string? Name, string? Overview)>();
        try
        {
            var url = $"https://api.themoviedb.org/3/tv/{Uri.EscapeDataString(tmdbId)}/season/{seasonNum}?api_key={Uri.EscapeDataString(apiKey)}&language=en-US";
            using var resp = await httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("episodes", out var eps) && eps.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ep in eps.EnumerateArray())
                    {
                        if (ep.TryGetProperty("episode_number", out var numEl) && numEl.TryGetInt32(out var num) && num > 0)
                        {
                            var name = ep.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                            var ov = ep.TryGetProperty("overview", out var oEl) ? oEl.GetString() : null;
                            map[num] = (name, ov);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Ignore transient season fetch error
        }

        SeasonCache[key] = map;
        return map;
    }
}

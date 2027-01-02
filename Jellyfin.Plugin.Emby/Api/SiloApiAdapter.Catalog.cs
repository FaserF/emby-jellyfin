using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Api;

internal sealed partial class SiloApiAdapter
{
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

            if (wantMovies && string.IsNullOrWhiteSpace(searchTerm) && !limit.HasValue)
            {
                await EnrichMovieStreamsAsync(baseUrl, token, profile.SiloProfileId, results, cancellationToken).ConfigureAwait(false);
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

        if (wantMovies && string.IsNullOrWhiteSpace(searchTerm) && !limit.HasValue)
        {
            await EnrichMovieStreamsAsync(baseUrl, token, profile.SiloProfileId, results, cancellationToken).ConfigureAwait(false);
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

}

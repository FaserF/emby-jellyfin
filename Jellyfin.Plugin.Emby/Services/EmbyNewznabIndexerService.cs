using System.Net;
using System.Text;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Services;

public class EmbyNewznabIndexerService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly EmbyMultiServerCoordinator _coordinator;

    public EmbyNewznabIndexerService(
        IHttpClientFactory httpClientFactory,
        ILoggerFactory loggerFactory,
        EmbyMultiServerCoordinator coordinator)
    {
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
        _coordinator = coordinator;
    }

    public string BuildCapsXml()
    {
        return """
            <?xml version="1.0" encoding="UTF-8"?>
            <caps>
              <server version="1.0" title="Emby Federation Indexer" strapline="Federated Emby Newznab Bridge" />
              <limits max="100" default="50" />
              <searching>
                <search available="yes" supportedParams="q" />
                <tv-search available="yes" supportedParams="q,tvdbid,tmdbid,imdbid,season,ep" />
                <movie-search available="yes" supportedParams="q,tmdbid,imdbid" />
              </searching>
              <categories>
                <category id="2000" name="Movies">
                  <subcat id="2040" name="Movies/HD" />
                  <subcat id="2045" name="Movies/UHD" />
                </category>
                <category id="5000" name="TV">
                  <subcat id="5040" name="TV/HD" />
                  <subcat id="5045" name="TV/UHD" />
                  <subcat id="5070" name="TV/Anime" />
                </category>
              </categories>
            </caps>
            """;
    }

    public async Task<string> SearchRssAsync(
        string mode,
        string? q,
        string? tmdbId,
        string? tvdbId,
        string? imdbId,
        int? season,
        int? ep,
        string baseRequestUrl,
        string apiKey,
        CancellationToken cancellationToken = default)
    {
        var includeType = mode switch
        {
            "movie" => "Movie",
            "tvsearch" => ep.HasValue ? "Episode" : "Series",
            _ => "Movie,Series"
        };

        var profiles = _coordinator.GetOrderedProfiles();
        using var client = new EmbyApiClient(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());
        var results = new List<(int Priority, int Score, string ProfileId, string ProfileName, EmbyItemDto Item)>();

        foreach (var profile in profiles)
        {
            var items = await client.GetItemsForProfileAsync(
                profile,
                includeType,
                searchTerm: q,
                limit: 50,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            foreach (var item in items)
            {
                if ((!string.IsNullOrWhiteSpace(tmdbId) || !string.IsNullOrWhiteSpace(tvdbId) || !string.IsNullOrWhiteSpace(imdbId)) &&
                    !EmbyMultiServerCoordinator.MatchesExternalId(item, tmdbId, tvdbId, imdbId))
                {
                    continue;
                }

                if (season.HasValue && item.ParentIndexNumber.HasValue && item.ParentIndexNumber != season.Value)
                {
                    continue;
                }

                if (ep.HasValue && item.IndexNumber.HasValue && item.IndexNumber != ep.Value)
                {
                    continue;
                }

                results.Add((profile.Priority, ScoreRemoteItem(item), profile.Id, profile.Name, item));
            }
        }

        var orderedResults = results
            .OrderBy(r => r.Priority)
            .ThenByDescending(r => r.Score)
            .Take(50)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<rss version=\"2.0\" xmlns:atom=\"http://www.w3.org/2005/Atom\" xmlns:newznab=\"http://www.newznab.com/DTD/2010/feeds/attributes/\">");
        sb.AppendLine("  <channel>");
        sb.AppendLine("    <title>Media Federation Indexer</title>");

        foreach (var (_, _, profileId, profileName, item) in orderedResults)
        {
            var idToken = $"{profileId}:{item.Id}";
            var releaseTitle = BuildReleaseTitle(item, profileName);
            var size = item.MediaSources?.FirstOrDefault()?.Size ?? 2_500_000_000L;
            var category = string.Equals(item.Type, "Movie", StringComparison.OrdinalIgnoreCase) ? "2040" : "5040";
            var dlUrl = $"{baseRequestUrl.TrimEnd('/')}/api/embyPlugin/Newznab?t=get&id={Uri.EscapeDataString(idToken)}&apikey={Uri.EscapeDataString(apiKey)}";

            sb.AppendLine("    <item>");
            sb.AppendLine($"      <title>{WebUtility.HtmlEncode(releaseTitle)}</title>");
            sb.AppendLine($"      <guid isPermaLink=\"false\">{WebUtility.HtmlEncode(idToken)}</guid>");
            sb.AppendLine($"      <link>{WebUtility.HtmlEncode(dlUrl)}</link>");
            sb.AppendLine($"      <pubDate>{(item.PremiereDate ?? DateTime.UtcNow):R}</pubDate>");
            sb.AppendLine($"      <enclosure url=\"{WebUtility.HtmlEncode(dlUrl)}\" length=\"{size}\" type=\"application/x-nzb\" />");
            sb.AppendLine($"      <newznab:attr name=\"category\" value=\"{category}\" />");
            sb.AppendLine($"      <newznab:attr name=\"size\" value=\"{size}\" />");
            sb.AppendLine("    </item>");
        }

        sb.AppendLine("  </channel>");
        sb.AppendLine("</rss>");
        return sb.ToString();
    }

    public string BuildSyntheticNzb(string idToken)
    {
        var encoded = WebUtility.HtmlEncode(idToken);
        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE nzb PUBLIC "-//newzBin//DTD NZB 1.1//EN" "http://www.newzbin.com/DTD/nzb/nzb-1.1.dtd">
            <nzb xmlns="http://www.newzbin.com/DTD/2003/nzb">
              <head>
                <meta type="embyfederation">{encoded}</meta>
              </head>
              <file poster="emby-federation" date="1700000000" subject="{encoded}">
                <groups><group>alt.binaries.emby</group></groups>
                <segments><segment bytes="1024" number="1">{encoded}</segment></segments>
              </file>
            </nzb>
            """;
    }

    public static int ScoreRemoteItem(EmbyItemDto item)
    {
        var streams = item.MediaSources?.FirstOrDefault()?.MediaStreams;
        var hasDe = false;
        var hasEn = false;
        var maxHeight = 0;

        if (streams != null)
        {
            foreach (var s in streams)
            {
                if (string.Equals(s.Type, "Audio", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(s.Language))
                {
                    var lang = s.Language.Trim().ToLowerInvariant();
                    if (lang is "deu" or "ger" or "de") hasDe = true;
                    if (lang is "eng" or "en") hasEn = true;
                }
                else if (string.Equals(s.Type, "Video", StringComparison.OrdinalIgnoreCase) && s.Height.HasValue)
                {
                    maxHeight = Math.Max(maxHeight, s.Height.Value);
                }
            }
        }

        var langScore = (hasDe && hasEn) ? 400 : hasDe ? 300 : hasEn ? 200 : 100;
        var resScore = maxHeight >= 2100 ? 40 : maxHeight >= 1000 ? 30 : maxHeight >= 700 ? 20 : 10;
        return langScore + resScore;
    }

    private static string BuildReleaseTitle(EmbyItemDto item, string serverName)
    {
        var cleanTitle = item.Name.Replace(' ', '.');
        var year = item.ProductionYear.HasValue ? $".{item.ProductionYear.Value}" : string.Empty;
        var se = string.Equals(item.Type, "Episode", StringComparison.OrdinalIgnoreCase)
            ? $".S{item.ParentIndexNumber ?? 1:D2}E{item.IndexNumber ?? 1:D2}"
            : string.Empty;
        var streams = item.MediaSources?.FirstOrDefault()?.MediaStreams;
        var maxHeight = streams?.Where(s => string.Equals(s.Type, "Video", StringComparison.OrdinalIgnoreCase) && s.Height.HasValue)
            .Select(s => s.Height!.Value).DefaultIfEmpty(1080).Max() ?? 1080;
        var resTag = maxHeight >= 2100 ? "2160p" : maxHeight >= 1000 ? "1080p" : "720p";
        var hasDe = streams?.Any(s => string.Equals(s.Type, "Audio", StringComparison.OrdinalIgnoreCase) && (s.Language?.ToLowerInvariant() is "deu" or "ger" or "de")) ?? false;
        var hasEn = streams?.Any(s => string.Equals(s.Type, "Audio", StringComparison.OrdinalIgnoreCase) && (s.Language?.ToLowerInvariant() is "eng" or "en")) ?? false;
        var langTag = (hasDe && hasEn) ? "GERMAN.DL" : hasDe ? "GERMAN" : hasEn ? "ENGLISH" : "SUB";
        var tag = serverName.Replace(' ', '-');
        return $"{cleanTitle}{year}{se}.{resTag}.{langTag}.WEB-DL.MediaFed-{tag}";
    }
}

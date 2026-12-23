using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Emby.Models;

namespace Jellyfin.Plugin.Emby.Common;

public static class EmbyNfoFormatter
{
    private static readonly Regex SceneTagBoundaryRegex = new(
        @"(?:^|[\s._\-\[\(])(?:UNCUT|UNRATED|BOOTLEG|EXTENDED|REMASTERED|DIRECTORS[._\s]?CUT|GERMAN|ENGLISH|DUAL|DL|ML|MULTI|INTERNAL|PROPER|REPACK|REMUX|READ[._\s]?NFO|NFO|2160P|1080P|720P|480P|4K|UHD|BLURAY|BD[._\-]?RIP|BRRIP|WEB[._\-]?DL|WEBRIP|HDTV|DVDRIP|X264|X265|H\.?264|H\.?265|HEVC|AV1|AAC(?:\d\.\d)?|AC3|EAC3|DTS(?:\-HD)?|TRUEHD|FLAC|MP3)(?=$|[\s._\-\]\)])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SceneYearBoundaryRegex = new(
        @"(?:[\._\-\s])((?:19|20)\d{2})(?=[\._\-\s]|$)",
        RegexOptions.Compiled);

    public static bool IsSceneReleaseTitle(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return false;
        }

        var trimmed = rawName.Trim();
        var dotCount = trimmed.Count(c => c == '.');
        return SceneTagBoundaryRegex.IsMatch(trimmed) && (dotCount >= 2 || trimmed.Contains('-', StringComparison.Ordinal));
    }

    public static string CleanTitle(string? rawName, int? productionYear = null)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return string.Empty;
        }

        var trimmed = rawName.Trim();
        if (!IsSceneReleaseTitle(trimmed))
        {
            return trimmed;
        }

        var cutIndex = trimmed.Length;
        var tagMatch = SceneTagBoundaryRegex.Match(trimmed);
        if (tagMatch.Success && tagMatch.Index > 0)
        {
            cutIndex = Math.Min(cutIndex, tagMatch.Index);
        }

        var yearMatch = SceneYearBoundaryRegex.Match(trimmed);
        if (yearMatch.Success && yearMatch.Index > 0)
        {
            var matchedYear = int.TryParse(yearMatch.Groups[1].Value, out var y) ? y : 0;
            if (!productionYear.HasValue || productionYear.Value == matchedYear || matchedYear >= 1900)
            {
                cutIndex = Math.Min(cutIndex, yearMatch.Index);
            }
        }

        var cleaned = trimmed[..cutIndex]
            .Replace('.', ' ')
            .Replace('_', ' ')
            .Trim(' ', '-', '[', ']', '(', ')');
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? trimmed : cleaned;
    }

    private static readonly Regex GenericEpisodeTitleRegex = new(
        @"^(?:Episode|Folge|Ep\.?|E|Part)\s*\d+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GenericEpisodeOverviewRegex = new(
        @"^(?:(?:Episode|Folge|Ep\.?|Part)\s*\d+(?:\s+(?:of|von)\s+\d+)?\.?|No\s+(?:description|overview|synopsis|summary)\s*(?:available)?\.?|Overview\s+not\s+available\.?|TBA\.?|To\s+be\s+announced\.?|Coming\s+soon\.?|Source:\s*\S+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlBreakTagRegex = new(
        @"<(?:br\s*/?|/p\s*|/div\s*)>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlTagRegex = new(
        @"<[^>]+>",
        RegexOptions.Compiled);

    private static readonly Regex MultiNewlineRegex = new(
        @"\n{3,}",
        RegexOptions.Compiled);

    private static readonly Regex UrlOnlyRegex = new(
        @"^https?://\S+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string SanitizeOverviewHtml(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        // Decode up to 2 passes to catch double-encoded HTML tags like &amp;lt;br&amp;gt;
        var decoded = WebUtility.HtmlDecode(raw);
        if (decoded.Contains("&lt;", StringComparison.OrdinalIgnoreCase) || decoded.Contains("&gt;", StringComparison.OrdinalIgnoreCase))
        {
            decoded = WebUtility.HtmlDecode(decoded);
        }

        var withBreaks = HtmlBreakTagRegex.Replace(decoded, "\n");
        var stripped = HtmlTagRegex.Replace(withBreaks, string.Empty);
        var normalizedLines = stripped
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .Select(l => l.Trim());
        var joined = string.Join("\n", normalizedLines).Trim();
        return MultiNewlineRegex.Replace(joined, "\n\n");
    }

    public static HashSet<string> DetectRepeatingBoilerplateOverviews(IEnumerable<EmbyItemDto> items, int minOccurrences = 3)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Overview))
            {
                continue;
            }

            var norm = item.Overview.Trim();
            counts[norm] = counts.TryGetValue(norm, out var c) ? c + 1 : 1;
        }

        return counts
            .Where(kv => kv.Value >= minOccurrences)
            .Select(kv => kv.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsPlaceholderOverview(string? overview, IReadOnlySet<string>? repeatingBoilerplates = null)
    {
        if (string.IsNullOrWhiteSpace(overview))
        {
            return false;
        }

        var sanitized = SanitizeOverviewHtml(overview);
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return false;
        }

        if (repeatingBoilerplates != null && (repeatingBoilerplates.Contains(overview.Trim()) || repeatingBoilerplates.Contains(sanitized)))
        {
            return true;
        }

        return sanitized.Contains("Federated via Emby", StringComparison.OrdinalIgnoreCase) ||
               sanitized.StartsWith("Streamed via ", StringComparison.OrdinalIgnoreCase) ||
               sanitized.Contains("Created by FileFlows", StringComparison.OrdinalIgnoreCase) ||
               sanitized.Contains("fileflows.com", StringComparison.OrdinalIgnoreCase) ||
               sanitized.StartsWith("Encoded by ", StringComparison.OrdinalIgnoreCase) ||
               sanitized.StartsWith("Converted by ", StringComparison.OrdinalIgnoreCase) ||
               sanitized.StartsWith("Muxed by ", StringComparison.OrdinalIgnoreCase) ||
               sanitized.StartsWith("Generated by ", StringComparison.OrdinalIgnoreCase) ||
               sanitized.Equals("TBA", StringComparison.OrdinalIgnoreCase) ||
               sanitized.Equals("N/A", StringComparison.OrdinalIgnoreCase) ||
               sanitized.Equals("No description available.", StringComparison.OrdinalIgnoreCase) ||
               UrlOnlyRegex.IsMatch(sanitized) ||
               GenericEpisodeTitleRegex.IsMatch(sanitized) ||
               GenericEpisodeOverviewRegex.IsMatch(sanitized);
    }

    public static bool IsGenericEpisodeTitle(string? title)
        => string.IsNullOrWhiteSpace(title) || GenericEpisodeTitleRegex.IsMatch(title.Trim());

    public static string FormatMovieNfo(EmbyItemDto item, string baseUrl, string serverId, string? remoteBadgeName = null, IReadOnlySet<string>? repeatingBoilerplates = null)
    {
        var sb = new StringBuilder();
        var cleanTitle = CleanTitle(item.Name, item.ProductionYear);
        var cleanOverview = SanitizeOverviewHtml(item.Overview);
        var hasOverview = !string.IsNullOrWhiteSpace(cleanOverview) && !IsPlaceholderOverview(cleanOverview, repeatingBoilerplates);
        var hasProviderId = item.GetProviderId("Tmdb") != null || item.GetProviderId("Imdb") != null || item.GetProviderId("Tvdb") != null;
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>");
        sb.AppendLine("<movie>");
        sb.AppendLine($"  <title>{WebUtility.HtmlEncode(cleanTitle)}</title>");
        if (item.ProductionYear.HasValue)
        {
            sb.AppendLine($"  <year>{item.ProductionYear.Value}</year>");
        }

        var effSrv = !string.IsNullOrWhiteSpace(item.ServerId) ? item.ServerId : serverId;
        var webLink = $"{baseUrl.TrimEnd('/')}/web/index.html#!/item?id={Uri.EscapeDataString(item.Id)}&serverId={Uri.EscapeDataString(effSrv)}";

        if (hasOverview)
        {
            sb.AppendLine($"  <plot>{WebUtility.HtmlEncode(cleanOverview)}</plot>");
        }

        sb.AppendLine("  <lockdata>false</lockdata>");

        sb.AppendLine($"  <website>{WebUtility.HtmlEncode(webLink)}</website>");
        sb.AppendLine($"  <homepage>{WebUtility.HtmlEncode(webLink)}</homepage>");

        if (item.GetProviderId("Tmdb") is { } tmdb)
        {
            sb.AppendLine($"  <tmdbid>{WebUtility.HtmlEncode(tmdb)}</tmdbid>");
            sb.AppendLine($"  <uniqueid type=\"tmdb\" default=\"true\">{WebUtility.HtmlEncode(tmdb)}</uniqueid>");
        }

        if (item.GetProviderId("Imdb") is { } imdb)
        {
            sb.AppendLine($"  <imdbid>{WebUtility.HtmlEncode(imdb)}</imdbid>");
            sb.AppendLine($"  <uniqueid type=\"imdb\">{WebUtility.HtmlEncode(imdb)}</uniqueid>");
        }

        if (item.GetProviderId("Tvdb") is { } tvdb)
        {
            sb.AppendLine($"  <tvdbid>{WebUtility.HtmlEncode(tvdb)}</tvdbid>");
            sb.AppendLine($"  <uniqueid type=\"tvdb\">{WebUtility.HtmlEncode(tvdb)}</uniqueid>");
        }

        sb.AppendLine($"  <uniqueid type=\"EmbyMovie\">{WebUtility.HtmlEncode(item.Id)}</uniqueid>");
        sb.AppendLine($"  <uniqueid type=\"EmbyItem\">{WebUtility.HtmlEncode(item.Id)}</uniqueid>");

        if (item.Genres != null)
        {
            foreach (var g in item.Genres)
            {
                sb.AppendLine($"  <genre>{WebUtility.HtmlEncode(g)}</genre>");
            }
        }

        sb.AppendLine("  <tag>Emby-Federated</tag>");
        if (!string.IsNullOrWhiteSpace(remoteBadgeName))
        {
            sb.AppendLine($"  <tag>Remote Source: {WebUtility.HtmlEncode(remoteBadgeName.Trim())}</tag>");
        }
        AppendCommonMetadataXml(sb, item, isSeries: false);
        AppendArtworkUrlsXml(sb, item, baseUrl);

        var colName = !string.IsNullOrWhiteSpace(item.CollectionName)
            ? item.CollectionName
            : item.Collections?.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Name))?.Name;

        if (!string.IsNullOrWhiteSpace(colName))
        {
            sb.AppendLine("  <set>");
            sb.AppendLine($"    <name>{WebUtility.HtmlEncode(colName.Trim())}</name>");
            sb.AppendLine("  </set>");
        }

        AppendFileInfoXml(sb, item);
        sb.AppendLine("</movie>");
        return sb.ToString();
    }

    public static string FormatSeriesNfo(EmbyItemDto item, string baseUrl, string serverId, string? remoteBadgeName = null, IReadOnlySet<string>? repeatingBoilerplates = null)
    {
        var sb = new StringBuilder();
        var cleanTitle = CleanTitle(item.Name, item.ProductionYear);
        var cleanOverview = SanitizeOverviewHtml(item.Overview);
        var hasOverview = !string.IsNullOrWhiteSpace(cleanOverview) && !IsPlaceholderOverview(cleanOverview, repeatingBoilerplates);
        var hasProviderId = item.GetProviderId("Tvdb") != null || item.GetProviderId("Tmdb") != null || item.GetProviderId("Imdb") != null;
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>");
        sb.AppendLine("<tvshow>");
        sb.AppendLine($"  <title>{WebUtility.HtmlEncode(cleanTitle)}</title>");
        if (item.ProductionYear.HasValue)
        {
            sb.AppendLine($"  <year>{item.ProductionYear.Value}</year>");
        }

        var effSrv = !string.IsNullOrWhiteSpace(item.ServerId) ? item.ServerId : serverId;
        var webLink = $"{baseUrl.TrimEnd('/')}/web/index.html#!/item?id={Uri.EscapeDataString(item.Id)}&serverId={Uri.EscapeDataString(effSrv)}";

        if (hasOverview)
        {
            sb.AppendLine($"  <plot>{WebUtility.HtmlEncode(cleanOverview)}</plot>");
        }

        sb.AppendLine("  <lockdata>false</lockdata>");

        sb.AppendLine($"  <website>{WebUtility.HtmlEncode(webLink)}</website>");
        sb.AppendLine($"  <homepage>{WebUtility.HtmlEncode(webLink)}</homepage>");

        if (item.GetProviderId("Tvdb") is { } tvdb)
        {
            sb.AppendLine($"  <id>{WebUtility.HtmlEncode(tvdb)}</id>");
            sb.AppendLine($"  <tvdbid>{WebUtility.HtmlEncode(tvdb)}</tvdbid>");
            sb.AppendLine($"  <uniqueid type=\"tvdb\" default=\"true\">{WebUtility.HtmlEncode(tvdb)}</uniqueid>");
        }

        if (item.GetProviderId("Tmdb") is { } tmdb)
        {
            sb.AppendLine($"  <tmdbid>{WebUtility.HtmlEncode(tmdb)}</tmdbid>");
            sb.AppendLine($"  <uniqueid type=\"tmdb\">{WebUtility.HtmlEncode(tmdb)}</uniqueid>");
        }

        if (item.GetProviderId("Imdb") is { } imdb)
        {
            sb.AppendLine($"  <imdb_id>{WebUtility.HtmlEncode(imdb)}</imdb_id>");
            sb.AppendLine($"  <uniqueid type=\"imdb\">{WebUtility.HtmlEncode(imdb)}</uniqueid>");
        }

        sb.AppendLine($"  <uniqueid type=\"EmbySeries\">{WebUtility.HtmlEncode(item.Id)}</uniqueid>");
        sb.AppendLine("  <tag>Emby-Federated</tag>");
        if (!string.IsNullOrWhiteSpace(remoteBadgeName))
        {
            sb.AppendLine($"  <tag>Remote Source: {WebUtility.HtmlEncode(remoteBadgeName.Trim())}</tag>");
        }
        AppendCommonMetadataXml(sb, item, isSeries: true);
        AppendArtworkUrlsXml(sb, item, baseUrl);
        sb.AppendLine("</tvshow>");
        return sb.ToString();
    }

    public static string FormatEpisodeNfo(EmbyItemDto item, IReadOnlySet<string>? repeatingBoilerplates = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>");
        sb.AppendLine("<episodedetails>");
        var hasGenericTitle = IsGenericEpisodeTitle(item.Name);
        if (!hasGenericTitle)
        {
            sb.AppendLine($"  <title>{WebUtility.HtmlEncode(item.Name)}</title>");
        }
        sb.AppendLine($"  <season>{item.ParentIndexNumber ?? 1}</season>");
        sb.AppendLine($"  <episode>{item.IndexNumber ?? 1}</episode>");
        var cleanOverview = SanitizeOverviewHtml(item.Overview);
        var hasOverview = !string.IsNullOrWhiteSpace(cleanOverview) && !IsPlaceholderOverview(cleanOverview, repeatingBoilerplates);
        if (hasOverview)
        {
            sb.AppendLine($"  <plot>{WebUtility.HtmlEncode(cleanOverview)}</plot>");
        }
        sb.AppendLine("  <lockdata>false</lockdata>");

        if (item.GetProviderId("Tvdb") is { } tvdb)
        {
            sb.AppendLine($"  <uniqueid type=\"tvdb\" default=\"true\">{WebUtility.HtmlEncode(tvdb)}</uniqueid>");
        }

        if (item.GetProviderId("Tmdb") is { } tmdb)
        {
            sb.AppendLine($"  <uniqueid type=\"tmdb\">{WebUtility.HtmlEncode(tmdb)}</uniqueid>");
        }

        if (item.GetProviderId("Imdb") is { } imdb)
        {
            sb.AppendLine($"  <uniqueid type=\"imdb\">{WebUtility.HtmlEncode(imdb)}</uniqueid>");
        }

        sb.AppendLine($"  <uniqueid type=\"EmbyEpisode\">{WebUtility.HtmlEncode(item.Id)}</uniqueid>");
        if (item.AirsBeforeSeasonNumber is > 0)
        {
            sb.AppendLine($"  <airsbefore_season>{item.AirsBeforeSeasonNumber.Value}</airsbefore_season>");
        }
        if (item.AirsBeforeEpisodeNumber is > 0)
        {
            sb.AppendLine($"  <airsbefore_episode>{item.AirsBeforeEpisodeNumber.Value}</airsbefore_episode>");
        }
        if (item.AirsAfterSeasonNumber is > 0)
        {
            sb.AppendLine($"  <airsafter_season>{item.AirsAfterSeasonNumber.Value}</airsafter_season>");
        }
        AppendFileInfoXml(sb, item);
        sb.AppendLine("</episodedetails>");
        return sb.ToString();
    }

    private static void AppendCommonMetadataXml(StringBuilder sb, EmbyItemDto item, bool isSeries)
    {
        if (!string.IsNullOrWhiteSpace(item.OriginalTitle))
        {
            sb.AppendLine($"  <originaltitle>{WebUtility.HtmlEncode(item.OriginalTitle.Trim())}</originaltitle>");
        }

        var sortTitle = !string.IsNullOrWhiteSpace(item.ForcedSortName) ? item.ForcedSortName : item.SortName;
        if (!string.IsNullOrWhiteSpace(sortTitle))
        {
            sb.AppendLine($"  <sorttitle>{WebUtility.HtmlEncode(sortTitle.Trim())}</sorttitle>");
        }

        if (item.PremiereDate.HasValue)
        {
            sb.AppendLine($"  <premiered>{item.PremiereDate.Value:yyyy-MM-dd}</premiered>");
        }

        if (item.CommunityRating.HasValue)
        {
            sb.AppendLine($"  <rating>{item.CommunityRating.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}</rating>");
        }

        if (item.CriticRating.HasValue)
        {
            sb.AppendLine($"  <criticrating>{item.CriticRating.Value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)}</criticrating>");
        }

        if (!string.IsNullOrWhiteSpace(item.OfficialRating))
        {
            sb.AppendLine($"  <mpaa>{WebUtility.HtmlEncode(item.OfficialRating.Trim())}</mpaa>");
        }

        if (item.RunTimeTicks.HasValue && item.RunTimeTicks.Value > 0)
        {
            var minutes = Math.Max(1, (long)Math.Round(item.RunTimeTicks.Value / 600_000_000.0));
            sb.AppendLine($"  <runtime>{minutes}</runtime>");
        }

        var tagline = item.Taglines?.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
        if (!string.IsNullOrWhiteSpace(tagline))
        {
            sb.AppendLine($"  <tagline>{WebUtility.HtmlEncode(tagline.Trim())}</tagline>");
        }

        if (item.Tags != null)
        {
            foreach (var t in item.Tags.Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                sb.AppendLine($"  <tag>{WebUtility.HtmlEncode(t.Trim())}</tag>");
            }
        }

        if (item.Studios != null)
        {
            foreach (var st in item.Studios.Where(s => !string.IsNullOrWhiteSpace(s.Name)))
            {
                sb.AppendLine($"  <studio>{WebUtility.HtmlEncode(st.Name.Trim())}</studio>");
            }
        }

        if (item.People != null)
        {
            foreach (var p in item.People.Where(x => !string.IsNullOrWhiteSpace(x.Name)))
            {
                if (string.Equals(p.Type, "Director", StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine($"  <director>{WebUtility.HtmlEncode(p.Name.Trim())}</director>");
                }
                else if (string.Equals(p.Type, "Writer", StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine($"  <credits>{WebUtility.HtmlEncode(p.Name.Trim())}</credits>");
                }
                else
                {
                    sb.AppendLine("  <actor>");
                    sb.AppendLine($"    <name>{WebUtility.HtmlEncode(p.Name.Trim())}</name>");
                    if (!string.IsNullOrWhiteSpace(p.Role))
                    {
                        sb.AppendLine($"    <role>{WebUtility.HtmlEncode(p.Role.Trim())}</role>");
                    }
                    sb.AppendLine("  </actor>");
                }
            }
        }

        if (isSeries && !string.IsNullOrWhiteSpace(item.Status))
        {
            sb.AppendLine($"  <status>{WebUtility.HtmlEncode(item.Status.Trim())}</status>");
        }
    }

    private static void AppendArtworkUrlsXml(StringBuilder sb, EmbyItemDto item, string baseUrl)
    {
        var trimmedBase = (baseUrl ?? string.Empty).TrimEnd('/');
        string? posterUrl = !string.IsNullOrWhiteSpace(item.RemotePrimaryImageUrl)
            ? item.RemotePrimaryImageUrl.Trim()
            : null;
        if (posterUrl == null &&
            !string.IsNullOrWhiteSpace(trimmedBase) &&
            !string.IsNullOrWhiteSpace(item.Id) &&
            item.ImageTags != null &&
            item.ImageTags.TryGetValue("Primary", out var primaryTag) &&
            !string.IsNullOrWhiteSpace(primaryTag))
        {
            posterUrl = $"{trimmedBase}/Items/{Uri.EscapeDataString(item.Id)}/Images/Primary?tag={Uri.EscapeDataString(primaryTag)}";
        }

        if (!string.IsNullOrWhiteSpace(posterUrl))
        {
            sb.AppendLine($"  <thumb aspect=\"poster\">{WebUtility.HtmlEncode(posterUrl)}</thumb>");
        }

        string? backdropUrl = !string.IsNullOrWhiteSpace(item.RemoteBackdropImageUrl)
            ? item.RemoteBackdropImageUrl.Trim()
            : null;
        if (backdropUrl == null &&
            !string.IsNullOrWhiteSpace(trimmedBase) &&
            !string.IsNullOrWhiteSpace(item.Id) &&
            item.BackdropImageTags != null &&
            item.BackdropImageTags.Count > 0 &&
            !string.IsNullOrWhiteSpace(item.BackdropImageTags[0]))
        {
            backdropUrl = $"{trimmedBase}/Items/{Uri.EscapeDataString(item.Id)}/Images/Backdrop/0?tag={Uri.EscapeDataString(item.BackdropImageTags[0])}";
        }

        if (!string.IsNullOrWhiteSpace(backdropUrl))
        {
            sb.AppendLine("  <fanart>");
            sb.AppendLine($"    <thumb>{WebUtility.HtmlEncode(backdropUrl)}</thumb>");
            sb.AppendLine("  </fanart>");
        }
    }

    public static void AppendFileInfoXml(StringBuilder sb, EmbyItemDto item)
    {
        var ms = item.MediaSources?.FirstOrDefault();
        var ticks = ms?.RunTimeTicks ?? item.RunTimeTicks ?? 0;
        var durSec = ticks > 0 ? ticks / 10_000_000 : 0;

        if (ms?.MediaStreams != null && ms.MediaStreams.Count > 0)
        {
            sb.AppendLine("  <fileinfo>");
            sb.AppendLine("    <streamdetails>");
            foreach (var st in ms.MediaStreams)
            {
                if (string.Equals(st.Type, "Video", StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine("      <video>");
                    if (!string.IsNullOrWhiteSpace(st.Codec))
                    {
                        sb.AppendLine($"        <codec>{WebUtility.HtmlEncode(st.Codec)}</codec>");
                    }

                    if (st.Width.HasValue && st.Height.HasValue)
                    {
                        sb.AppendLine($"        <width>{st.Width.Value}</width>");
                        sb.AppendLine($"        <height>{st.Height.Value}</height>");
                    }

                    if (!string.IsNullOrWhiteSpace(st.AspectRatio))
                    {
                        sb.AppendLine($"        <aspect>{WebUtility.HtmlEncode(st.AspectRatio)}</aspect>");
                    }

                    if (st.BitRate.HasValue)
                    {
                        sb.AppendLine($"        <bitrate>{st.BitRate.Value}</bitrate>");
                    }

                    if (st.BitDepth.HasValue)
                    {
                        sb.AppendLine($"        <bitdepth>{st.BitDepth.Value}</bitdepth>");
                    }

                    if (!string.IsNullOrWhiteSpace(st.VideoRange))
                    {
                        sb.AppendLine($"        <hdrtype>{WebUtility.HtmlEncode(st.VideoRange)}</hdrtype>");
                    }

                    sb.AppendLine($"        <scantype>{(st.IsInterlaced ? "interlaced" : "progressive")}</scantype>");

                    if (durSec > 0)
                    {
                        sb.AppendLine($"        <durationinseconds>{durSec}</durationinseconds>");
                    }

                    sb.AppendLine("      </video>");
                }
                else if (string.Equals(st.Type, "Audio", StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine("      <audio>");
                    if (!string.IsNullOrWhiteSpace(st.Codec))
                    {
                        sb.AppendLine($"        <codec>{WebUtility.HtmlEncode(st.Codec)}</codec>");
                    }

                    if (!string.IsNullOrWhiteSpace(st.Language))
                    {
                        sb.AppendLine($"        <language>{WebUtility.HtmlEncode(st.Language)}</language>");
                    }

                    if (!string.IsNullOrWhiteSpace(st.DisplayTitle ?? st.Title))
                    {
                        sb.AppendLine($"        <title>{WebUtility.HtmlEncode(st.DisplayTitle ?? st.Title)}</title>");
                    }

                    sb.AppendLine($"        <channels>{st.Channels ?? 2}</channels>");
                    if (st.BitRate.HasValue)
                    {
                        sb.AppendLine($"        <bitrate>{st.BitRate.Value}</bitrate>");
                    }

                    if (st.SampleRate.HasValue)
                    {
                        sb.AppendLine($"        <samplingrate>{st.SampleRate.Value}</samplingrate>");
                    }

                    sb.AppendLine("      </audio>");
                }
                else if (string.Equals(st.Type, "Subtitle", StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine("      <subtitle>");
                    if (!string.IsNullOrWhiteSpace(st.Language))
                    {
                        sb.AppendLine($"        <language>{WebUtility.HtmlEncode(st.Language)}</language>");
                    }

                    if (!string.IsNullOrWhiteSpace(st.Codec))
                    {
                        sb.AppendLine($"        <format>{WebUtility.HtmlEncode(st.Codec)}</format>");
                    }

                    if (!string.IsNullOrWhiteSpace(st.DisplayTitle ?? st.Title))
                    {
                        sb.AppendLine($"        <title>{WebUtility.HtmlEncode(st.DisplayTitle ?? st.Title)}</title>");
                    }

                    if (st.IsForced)
                    {
                        sb.AppendLine("        <forced>true</forced>");
                    }
                    if (st.IsDefault)
                    {
                        sb.AppendLine("        <default>true</default>");
                    }

                    sb.AppendLine("      </subtitle>");
                }
            }

            sb.AppendLine("    </streamdetails>");
            sb.AppendLine("  </fileinfo>");
        }

        if (item.Chapters != null && item.Chapters.Count > 0)
        {
            sb.AppendLine("  <chapters>");
            foreach (var ch in item.Chapters)
            {
                sb.AppendLine("    <chapter>");
                if (!string.IsNullOrWhiteSpace(ch.Name))
                {
                    sb.AppendLine($"      <name>{WebUtility.HtmlEncode(ch.Name.Trim())}</name>");
                }
                sb.AppendLine($"      <startpositionticks>{ch.StartPositionTicks}</startpositionticks>");
                sb.AppendLine("    </chapter>");
            }
            sb.AppendLine("  </chapters>");
        }
    }
}

using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Emby.Models;

namespace Jellyfin.Plugin.Emby.Common;

public static partial class EmbyNfoFormatter
{
    private static readonly Regex EmbyTagSuffixRegex = new(
        @"\s*\[(?:EmbyEpisode|EmbyItem|EmbyMovie|EmbySeries|embyid)-[^\]]+\]\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EpisodePrefixRegex = new(
        @"^(?:[sS]\d{1,2}[eE]\d{1,4}\s*[-:]\s*)+",
        RegexOptions.Compiled);

    private static readonly Regex BareEpisodeCodeRegex = new(
        @"^[sS]\d{1,2}[eE]\d{1,4}$",
        RegexOptions.Compiled);

    /// <summary>
    /// Strips leading <c>SxxEyy - </c> prefixes (including chained duplicates like <c>S04E01 - S1E51 - </c>)
    /// and trailing <c>[EmbyEpisode-...]</c> / <c>[EmbyItem-...]</c> tags from episode titles.
    /// </summary>
    public static string CleanEpisodeTitle(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return string.Empty;
        }

        var cleaned = rawName.Trim();
        // Loop because chained tags or prefixes can occasionally wrap each other.
        for (var i = 0; i < 3; i++)
        {
            var next = EmbyTagSuffixRegex.Replace(cleaned, string.Empty).Trim();
            next = EpisodePrefixRegex.Replace(next, string.Empty).Trim();
            if (string.Equals(next, cleaned, StringComparison.Ordinal))
            {
                break;
            }

            cleaned = next;
        }

        if (BareEpisodeCodeRegex.IsMatch(cleaned))
        {
            return string.Empty;
        }

        cleaned = Regex.Replace(cleaned, @"\s{2,}", " ").Trim(' ', '-', ':');
        return cleaned;
    }

    /// <summary>
    /// Strips trailing <c>[EmbyMovie-...]</c> / <c>[EmbyItem-...]</c> suffixes from movie/series titles.
    /// </summary>
    internal static string StripEmbyTagSuffix(string value)
        => EmbyTagSuffixRegex.Replace(value ?? string.Empty, string.Empty).Trim();

    public static string FormatEpisodeNfo(
        EmbyItemDto item,
        IReadOnlySet<string>? repeatingBoilerplates = null,
        string? baseUrl = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>");
        sb.AppendLine("<episodedetails>");
        var cleanTitle = CleanEpisodeTitle(item.Name);
        if (!IsGenericEpisodeTitle(cleanTitle))
        {
            sb.AppendLine($"  <title>{WebUtility.HtmlEncode(cleanTitle)}</title>");
        }

        sb.AppendLine($"  <season>{item.ParentIndexNumber ?? 1}</season>");
        sb.AppendLine($"  <episode>{item.IndexNumber ?? 1}</episode>");
        var cleanOverview = SanitizeOverviewHtml(item.Overview);
        var hasOverview = !string.IsNullOrWhiteSpace(cleanOverview) && !IsPlaceholderOverview(cleanOverview, repeatingBoilerplates);
        if (hasOverview)
        {
            sb.AppendLine($"  <plot>{WebUtility.HtmlEncode(cleanOverview)}</plot>");
        }

        var hasEpProviderId = item.GetProviderId("Tvdb") != null || item.GetProviderId("Tmdb") != null || item.GetProviderId("Imdb") != null;
        var shouldLockEpisode = ShouldLockExternalItem(
            IsGenericEpisodeTitle(cleanTitle) ? string.Empty : cleanTitle,
            hasOverview,
            hasEpProviderId,
            isEpisode: true,
            item.ProductionYear,
            item.ParentIndexNumber,
            item.IndexNumber);
        sb.AppendLine($"  <lockdata>{(shouldLockEpisode ? "true" : "false")}</lockdata>");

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

        AppendEpisodeThumbXml(sb, item, baseUrl);
        AppendFileInfoXml(sb, item);
        sb.AppendLine("</episodedetails>");
        return sb.ToString();
    }

    private static void AppendEpisodeThumbXml(StringBuilder sb, EmbyItemDto item, string? baseUrl)
    {
        var thumbUrl = !string.IsNullOrWhiteSpace(item.RemotePrimaryImageUrl)
            ? item.RemotePrimaryImageUrl.Trim()
            : null;
        var trimmedBase = (baseUrl ?? string.Empty).TrimEnd('/');
        if (thumbUrl == null &&
            !string.IsNullOrWhiteSpace(trimmedBase) &&
            !string.IsNullOrWhiteSpace(item.Id) &&
            !item.Id.StartsWith("episode-", StringComparison.OrdinalIgnoreCase) &&
            !item.Id.Contains("-tvdb-", StringComparison.OrdinalIgnoreCase) &&
            item.ImageTags != null &&
            item.ImageTags.TryGetValue("Primary", out var primaryTag) &&
            !string.IsNullOrWhiteSpace(primaryTag))
        {
            thumbUrl = $"{trimmedBase}/Items/{Uri.EscapeDataString(item.Id)}/Images/Primary?tag={Uri.EscapeDataString(primaryTag)}";
        }

        if (!string.IsNullOrWhiteSpace(thumbUrl) && !IsExpiringSignedArtworkUrl(thumbUrl))
        {
            sb.AppendLine($"  <thumb>{WebUtility.HtmlEncode(thumbUrl)}</thumb>");
        }
    }
}

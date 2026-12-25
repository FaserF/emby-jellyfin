using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Emby.Common;

/// <summary>
/// Configurable title exclusion helper supporting opt-in Making-Of/Behind-the-Scenes filtering
/// and normalized exclusion lists (semicolon, newline, or comma delimited) with optional
/// release-year scoping (e.g. "One Piece (2023)") and safe short-token matching.
/// </summary>
public static class MediaExclusionFilter
{
    private static readonly Regex MakingOfBtsRx = new(
        @"\b(making\s+(?:of|season\s+\d+|the)|behind\s+the\s+scenes|featurette|blooper\s+reel|gag\s+reel|unfiltered\s+making)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex MetadataTagRx = new(
        @"\s*\[(?:tvdbid|tmdbid|imdbid|embyseries|embymovie|anidbid|malid)-[^\]]+\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex YearSuffixRx = new(
        @"\s*(?:(?<br>[\(\[])(?<y>(?:19|20)\d{2})[\)\]]|\b(?<y>(?:19|20)\d{2}))\s*$",
        RegexOptions.Compiled);

    private static readonly Regex NonAlphaNumRx = new(
        @"[^\p{L}\p{Nd}]+",
        RegexOptions.Compiled);

    public static bool IsMakingOfOrBtsTitle(string? title)
        => !string.IsNullOrWhiteSpace(title) && MakingOfBtsRx.IsMatch(title);

    public static string NormalizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        var decomposed = title.Trim().Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (ch is '\'' or '\u2019')
            {
                continue;
            }

            if (ch == '&')
            {
                sb.Append(" and ");
                continue;
            }

            sb.Append(char.ToLowerInvariant(ch));
        }

        return NonAlphaNumRx.Replace(sb.ToString(), " ").Trim();
    }

    public static string NormalizeCompact(string? title)
        => NormalizeTitle(title).Replace(" ", string.Empty, StringComparison.Ordinal);

    public static IReadOnlyList<string> ParseExclusionEntries(string? exclusions)
    {
        if (string.IsNullOrWhiteSpace(exclusions))
        {
            return Array.Empty<string>();
        }

        // If ';' or newline is present, preserve commas inside titles like "Love, Victor".
        var delimiters = exclusions.IndexOfAny([';', '\n', '\r']) >= 0
            ? new[] { ';', '\n', '\r' }
            : new[] { ',' };

        var parts = exclusions.Split(delimiters, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            var trimmed = part.Trim().Trim('"').Trim();
            if (trimmed.Length > 0)
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    public static bool IsExcluded(
        string? title,
        string? csvExclusions,
        bool excludeMakingOfAndBts,
        int? productionYear = null)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        if (excludeMakingOfAndBts && IsMakingOfOrBtsTitle(title))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(csvExclusions))
        {
            return false;
        }

        var cleanedTitle = StripTrailingMetadataTags(title);
        var titleBase = ExtractTrailingYear(cleanedTitle, out var titleYear, out _);
        var effectiveYear = productionYear ?? titleYear;

        var normTitle = NormalizeTitle(titleBase);
        var compactTitle = NormalizeCompact(titleBase);
        var compactFullTitle = NormalizeCompact(cleanedTitle);
        if (normTitle.Length == 0)
        {
            return false;
        }

        foreach (var entry in ParseExclusionEntries(csvExclusions))
        {
            var cleanedEntry = StripTrailingMetadataTags(entry);
            var entryBase = ExtractTrailingYear(cleanedEntry, out var entryYear, out var entryYearBracketed);
            var normEntry = NormalizeTitle(entryBase);
            var compactEntry = NormalizeCompact(entryBase);
            if (normEntry.Length == 0)
            {
                continue;
            }

            if (entryYear.HasValue)
            {
                if (effectiveYear == entryYear.Value)
                {
                    if (MatchesNormalizedTitle(normTitle, compactTitle, normEntry, compactEntry))
                    {
                        return true;
                    }
                }
                else if (!entryYearBracketed && compactFullTitle == NormalizeCompact(cleanedEntry))
                {
                    return true;
                }

                continue;
            }

            if (MatchesNormalizedTitle(normTitle, compactTitle, normEntry, compactEntry))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesNormalizedTitle(
        string normTitle,
        string compactTitle,
        string normEntry,
        string compactEntry)
    {
        if (normTitle == normEntry || compactTitle == compactEntry)
        {
            return true;
        }

        // Short tokens (<= 4 alphanumeric chars, e.g. "MM!", "GTO", "50m2") must match
        // exact normalized title (above) or whole-word boundary only.
        return $" {normTitle} ".Contains($" {normEntry} ", StringComparison.Ordinal);
    }

    private static string StripTrailingMetadataTags(string input)
        => MetadataTagRx.Replace(input, string.Empty).Trim();

    private static string ExtractTrailingYear(string input, out int? year, out bool bracketed)
    {
        year = null;
        bracketed = false;
        var ym = YearSuffixRx.Match(input);
        if (!ym.Success || !int.TryParse(ym.Groups["y"].Value, out var parsed))
        {
            return input;
        }

        var basePart = input[..ym.Index].Trim();
        if (basePart.Length == 0)
        {
            return input;
        }

        year = parsed;
        bracketed = ym.Groups["br"].Success;
        return basePart;
    }
}

using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Emby.Common;

/// <summary>
/// Configurable title exclusion helper supporting opt-in Making-Of/Behind-the-Scenes filtering
/// and normalized CSV title exclusions with optional release-year scoping (e.g. "One Piece (2023)").
/// </summary>
public static class MediaExclusionFilter
{
    private static readonly Regex MakingOfBtsRx = new(
        @"\b(making\s+(?:of|season\s+\d+|the)|behind\s+the\s+scenes|featurette|blooper\s+reel|gag\s+reel|unfiltered\s+making)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex YearSuffixRx = new(@"\s*[\(\[]?(?<y>(?:19|20)\d{2})[\)\]]?\s*$", RegexOptions.Compiled);

    public static bool IsMakingOfOrBtsTitle(string? title)
        => !string.IsNullOrWhiteSpace(title) && MakingOfBtsRx.IsMatch(title);

    public static string NormalizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        var s = title.Trim().ToLowerInvariant().Replace("&", " and ");
        s = s.Replace("'", string.Empty).Replace("\u2019", string.Empty);
        return Regex.Replace(s, @"[^a-z0-9]+", " ").Trim();
    }

    public static bool IsExcluded(
        string? title,
        string? csvExclusions,
        bool excludeMakingOfAndBts,
        int? productionYear = null)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        if (excludeMakingOfAndBts && IsMakingOfOrBtsTitle(title)) return true;
        if (string.IsNullOrWhiteSpace(csvExclusions)) return false;

        var normTitle = NormalizeTitle(YearSuffixRx.Replace(title, string.Empty));
        if (normTitle.Length == 0) return false;

        foreach (var raw in csvExclusions.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var entry = raw.Trim();
            if (entry.Length == 0) continue;
            int? entryYear = null;
            var ym = YearSuffixRx.Match(entry);
            if (ym.Success && int.TryParse(ym.Groups["y"].Value, out var py))
            {
                entryYear = py;
                entry = entry[..ym.Index].Trim();
            }

            var normEntry = NormalizeTitle(entry);
            if (normEntry.Length == 0) continue;
            if (entryYear.HasValue)
            {
                if (productionYear == entryYear.Value && normTitle == normEntry) return true;
                continue;
            }

            if (normTitle == normEntry) return true;
        }

        return false;
    }
}

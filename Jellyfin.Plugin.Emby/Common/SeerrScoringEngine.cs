using Jellyfin.Plugin.Emby.Configuration;

namespace Jellyfin.Plugin.Emby.Common;

/// <summary>
/// Evaluates media candidates across Local, Emby, Silo, and StreamHub providers using Seerr-style
/// quality, language, file-type, and series/season completeness weights.
/// </summary>
public static class SeerrScoringEngine
{
    public sealed record CandidateInfo(
        string ProviderName,
        int ProviderPriority,
        bool IsRealFile,
        int QualityHeight,
        IReadOnlyList<string> Languages,
        bool IsFullSeries,
        bool IsFullSeason,
        int EpisodeCount,
        int ExpectedEpisodeCount,
        string Title,
        string? PayloadUrl = null,
        string MediaType = "series");

    public sealed record ScoreBreakdown(
        int TotalScore,
        bool MeetsCutoff,
        bool Allowed,
        string Summary);

    public sealed record EvaluatedCandidate(
        CandidateInfo Candidate,
        ScoreBreakdown Score);

    public static ScoreBreakdown ScoreCandidate(CandidateInfo candidate, SeerrQualityProfile profile)
    {
        var allowedQualities = ParseCsvSet(profile.AllowedQualities);
        var qualityLabel = HeightToLabel(candidate.QualityHeight);
        if (allowedQualities.Count > 0 && !allowedQualities.Contains(qualityLabel))
        {
            return new ScoreBreakdown(-10000, false, false, $"Quality {qualityLabel} not allowed by profile");
        }

        var excludedLangs = ParseNormalizedLangs(profile.ExcludedLanguages);
        var candLangs = candidate.Languages
            .Select(EmbyServerProfile.NormalizeLanguageCode)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (excludedLangs.Count > 0 && candLangs.Count > 0 && candLangs.All(l => excludedLangs.Contains(l)))
        {
            return new ScoreBreakdown(-10000, false, false, $"Excluded language(s): {string.Join(",", candLangs)}");
        }

        var score = 0;
        score += candidate.IsRealFile ? profile.RealFileWeight : profile.StrmFileWeight;

        var qualityTier = HeightToTier(candidate.QualityHeight);
        score += qualityTier * profile.QualityStepWeight;

        var preferredLangs = ParseNormalizedLangList(profile.PreferredLanguages);
        var matchedPreferred = 0;
        for (var i = 0; i < preferredLangs.Count; i++)
        {
            if (candLangs.Contains(preferredLangs[i], StringComparer.OrdinalIgnoreCase))
            {
                matchedPreferred++;
                var rankBonus = Math.Max(1, preferredLangs.Count - i);
                score += (profile.LanguageMatchWeight * rankBonus) / Math.Max(1, preferredLangs.Count);
            }
        }

        if (matchedPreferred >= 2)
        {
            score += profile.DualAudioBonus;
        }

        if (candidate.IsFullSeries)
        {
            score += profile.FullSeriesBonus;
        }
        else if (candidate.IsFullSeason)
        {
            score += profile.FullSeasonBonus;
        }

        if (candidate.ExpectedEpisodeCount > 0 && candidate.EpisodeCount > 0)
        {
            var ratio = Math.Min(1.0, (double)candidate.EpisodeCount / candidate.ExpectedEpisodeCount);
            score += (int)Math.Round(ratio * 100.0);
        }

        var prioScore = Math.Max(0, 100 - Math.Clamp(candidate.ProviderPriority, 0, 100));
        score += (prioScore * profile.ProviderPriorityWeight) / 10;

        var cutoffTier = LabelToTier(profile.CutoffQuality);
        var meetsQuality = qualityTier >= cutoffTier;
        var meetsLang = preferredLangs.Count == 0 || matchedPreferred > 0;
        var meetsCutoff = meetsQuality && meetsLang;

        var summary = $"{qualityLabel} | {(candidate.IsRealFile ? "Real" : ".strm")} | Lang=[{string.Join(",", candLangs)}] | Eps={candidate.EpisodeCount} | Score={score}";
        return new ScoreBreakdown(score, meetsCutoff, true, summary);
    }

    public static IReadOnlyList<EvaluatedCandidate> EvaluateAll(
        IEnumerable<CandidateInfo> candidates,
        SeerrQualityProfile profile)
    {
        return candidates
            .Select(c => new EvaluatedCandidate(c, ScoreCandidate(c, profile)))
            .Where(e => e.Score.Allowed)
            .OrderByDescending(e => e.Score.TotalScore)
            .ThenByDescending(e => e.Candidate.IsRealFile)
            .ThenBy(e => e.Candidate.ProviderPriority)
            .ToList();
    }

    public static SeerrQualityProfile ResolveProfile(PluginConfiguration config, string? category)
    {
        var profiles = config.QualityProfiles ?? new List<SeerrQualityProfile>();
        if (!string.IsNullOrWhiteSpace(category))
        {
            var exact = profiles.FirstOrDefault(p => string.Equals(p.Category, category, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
            {
                return exact;
            }
        }

        return profiles.FirstOrDefault(p => string.Equals(p.Category, "Any", StringComparison.OrdinalIgnoreCase))
            ?? profiles.FirstOrDefault()
            ?? new SeerrQualityProfile();
    }

    public static string HeightToLabel(int height) => height switch
    {
        >= 2100 => "2160p",
        >= 1000 => "1080p",
        >= 700 => "720p",
        _ => "480p"
    };

    private static int HeightToTier(int height) => height switch
    {
        >= 2100 => 4,
        >= 1000 => 3,
        >= 700 => 2,
        _ => 1
    };

    private static int LabelToTier(string? label) => label?.Trim().ToLowerInvariant() switch
    {
        "2160p" or "4k" => 4,
        "1080p" => 3,
        "720p" => 2,
        _ => 1
    };

    private static HashSet<string> ParseCsvSet(string? csv) =>
        (csv ?? string.Empty)
            .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static List<string> ParseNormalizedLangList(string? csv) =>
        (csv ?? string.Empty)
            .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(EmbyServerProfile.NormalizeLanguageCode)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static HashSet<string> ParseNormalizedLangs(string? csv) =>
        ParseNormalizedLangList(csv).ToHashSet(StringComparer.OrdinalIgnoreCase);
}

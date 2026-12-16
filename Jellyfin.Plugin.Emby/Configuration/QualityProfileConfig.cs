namespace Jellyfin.Plugin.Emby.Configuration;

/// <summary>
/// Seerr-compatible quality, language, file-type, and completeness scoring profile.
/// </summary>
public class SeerrQualityProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Default (Seerr Smart)";
    public string Category { get; set; } = "Any"; // Any, Anime, Movie, Series
    public string CutoffQuality { get; set; } = "1080p";
    public string AllowedQualities { get; set; } = "2160p,1080p,720p,480p";
    public string PreferredLanguages { get; set; } = "de,en,ja";
    public string ExcludedLanguages { get; set; } = string.Empty;

    public int RealFileWeight { get; set; } = 500;
    public int StrmFileWeight { get; set; } = 0;
    public int FullSeriesBonus { get; set; } = 350;
    public int FullSeasonBonus { get; set; } = 150;
    public int QualityStepWeight { get; set; } = 40;
    public int LanguageMatchWeight { get; set; } = 120;
    public int DualAudioBonus { get; set; } = 80;
    public int ProviderPriorityWeight { get; set; } = 25;
    public bool AllowAutoUpgrade { get; set; } = true;
}

/// <summary>
/// Universal, request-efficient Auto-Mode configuration for category-based multi-provider evaluation.
/// </summary>
public class AutoModeSettings
{
    public bool Enabled { get; set; } = true;
    public bool StopOnFirstCutoffMatch { get; set; } = true;
    public bool EnableFallbackReplacementOnDelete { get; set; } = true;
    public bool EnableResponseCache { get; set; } = true;
    public int CacheTtlMinutes { get; set; } = 10;
    public int MaxProvidersPerQuery { get; set; } = 4;
    public bool ParallelQueries { get; set; } = true;
    public string AnimeProviders { get; set; } = "Local,StreamHub,Blessed Media,Silo,Emby";
    public string MovieProviders { get; set; } = "Local,Emby,Blessed Media,VoidMedia,Silo";
    public string SeriesProviders { get; set; } = "Local,Emby,Blessed Media,VoidMedia,Silo,StreamHub";

    public IReadOnlyList<string> GetProvidersForCategory(string? category)
    {
        var csv = category?.Trim().ToLowerInvariant() switch
        {
            "anime" => AnimeProviders,
            "movie" or "movies" => MovieProviders,
            "series" or "tv" => SeriesProviders,
            _ => $"{AnimeProviders},{MovieProviders},{SeriesProviders}"
        };

        return (csv ?? string.Empty)
            .Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(1, MaxProvidersPerQuery))
            .ToList();
    }
}

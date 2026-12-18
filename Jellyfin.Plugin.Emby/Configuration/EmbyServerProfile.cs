using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Emby.Configuration;

public enum EmbySyncMode
{
    Strm = 0,
    FullDownload = 1
}

public enum RemoteServerType
{
    Auto = 0,
    Emby = 1,
    Jellyfin = 2,
    Silo = 3
}

public enum ProfileLibraryMode
{
    Shared = 0,
    Dedicated = 1,
    MergeIntoMain = 2
}

public class EmbyServerProfile
{
    private static readonly Regex SlugRegex = new(@"[^a-z0-9\-]+", RegexOptions.Compiled);

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Primary Emby";
    public bool Enabled { get; set; } = true;
    public int Priority { get; set; } = 10;

    public RemoteServerType ServerType { get; set; } = RemoteServerType.Auto;
    public RemoteServerType DetectedServerType { get; set; } = RemoteServerType.Auto;
    public ProfileLibraryMode LibraryMode { get; set; } = ProfileLibraryMode.Dedicated;
    public string BadgeName { get; set; } = string.Empty;
    public string MoviesLibraryName { get; set; } = string.Empty;
    public string SeriesLibraryName { get; set; } = string.Empty;

    public string ServerUrl { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string SiloProfileId { get; set; } = string.Empty;
    public string ServerId { get; set; } = string.Empty;
    public List<string> ExcludedLibraries { get; set; } = new();
    public List<string> IncludedLibraries { get; set; } = new();

    public EmbySyncMode? SyncMode { get; set; }
    public bool EnableLibraryFederation { get; set; } = true;
    public bool EnablePlayheadSync { get; set; }
    public bool EnableFavoriteSync { get; set; }
    public int ApiRequestDelayMs { get; set; } = 50;
    public DateTime? LastSyncUtc { get; set; }
    public int LastSyncItemCount { get; set; }
    public DateTime? LastAuthUtc { get; set; }
    public int ReauthenticateIntervalDays { get; set; } = 3;
    public int MinReleaseYear { get; set; }
    public bool IncludeUnknownYear { get; set; } = true;
    public string AllowedAudioLanguages { get; set; } = string.Empty;
    public string ExcludedOriginalLanguages { get; set; } = string.Empty;
    public string ExcludedGenres { get; set; } = string.Empty;
    public int MaxEpisodeCount { get; set; }
    public string ExcludedSeriesTitles { get; set; } = string.Empty;
    public bool IsOnline { get; set; } = true;
    public DateTime? LastHealthCheckUtc { get; set; }
    public DateTime? LastOnlineUtc { get; set; }
    public DateTime? LastFullReconcileUtc { get; set; }
    public int OfflineCleanupGraceDays { get; set; } = 7;
    public string LastError { get; set; } = string.Empty;

    public List<EmbyUserAccountEntry> UserAccounts { get; set; } = new();

    public string GetNormalizedUrl()
        => string.IsNullOrWhiteSpace(ServerUrl) ? string.Empty : ServerUrl.Trim().TrimEnd('/');

    public RemoteServerType GetEffectiveServerType()
    {
        if (ServerType != RemoteServerType.Auto)
        {
            return ServerType;
        }

        return DetectedServerType != RemoteServerType.Auto
            ? DetectedServerType
            : RemoteServerType.Emby;
    }

    public string GetApiPrefix()
        => GetApiPrefix(GetEffectiveServerType());

    public static string GetApiPrefix(RemoteServerType serverType)
        => serverType switch
        {
            RemoteServerType.Jellyfin => string.Empty,
            RemoteServerType.Silo => "/api/v2",
            _ => "/emby"
        };

    public string GetWebItemUrl(string itemId, string? serverIdOverride = null, string? baseUrlOverride = null)
    {
        var cleanBase = !string.IsNullOrWhiteSpace(baseUrlOverride)
            ? baseUrlOverride.Trim().TrimEnd('/')
            : GetNormalizedUrl();
        if (string.IsNullOrWhiteSpace(cleanBase) || string.IsNullOrWhiteSpace(itemId))
        {
            return string.Empty;
        }

        var srvId = !string.IsNullOrWhiteSpace(serverIdOverride) ? serverIdOverride : ServerId;
        var encodedId = Uri.EscapeDataString(itemId);
        var encodedSrv = Uri.EscapeDataString(srvId ?? string.Empty);

        return GetEffectiveServerType() switch
        {
            RemoteServerType.Silo => $"{cleanBase}/item/{encodedId}",
            RemoteServerType.Jellyfin => $"{cleanBase}/web/#/details?id={encodedId}{(string.IsNullOrEmpty(encodedSrv) ? string.Empty : $"&serverId={encodedSrv}")}",
            _ => $"{cleanBase}/web/index.html#!/item?id={encodedId}{(string.IsNullOrEmpty(encodedSrv) ? string.Empty : $"&serverId={encodedSrv}")}"
        };
    }

    public bool IsLibraryAllowed(string? libraryId, string? libraryName)
    {
        bool Matches(string filter) =>
            (!string.IsNullOrWhiteSpace(libraryId) && string.Equals(filter.Trim(), libraryId.Trim(), StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(libraryName) && string.Equals(filter.Trim(), libraryName.Trim(), StringComparison.OrdinalIgnoreCase));

        if (IncludedLibraries != null && IncludedLibraries.Count > 0)
        {
            if (!IncludedLibraries.Any(f => !string.IsNullOrWhiteSpace(f) && Matches(f)))
            {
                return false;
            }
        }

        if (ExcludedLibraries != null && ExcludedLibraries.Count > 0)
        {
            if (ExcludedLibraries.Any(f => !string.IsNullOrWhiteSpace(f) && Matches(f)))
            {
                return false;
            }
        }

        return true;
    }

    public string GetProfileSlug()
    {
        var raw = !string.IsNullOrWhiteSpace(Name) ? Name : Id;
        var slug = SlugRegex.Replace(raw.Trim().ToLowerInvariant().Replace(' ', '-'), "-").Trim('-');
        return string.IsNullOrWhiteSpace(slug) ? Id.ToLowerInvariant() : slug;
    }

    public string GetEffectiveBadgeName()
        => !string.IsNullOrWhiteSpace(BadgeName) ? BadgeName.Trim() : (string.IsNullOrWhiteSpace(Name) ? "Remote" : Name.Trim());

    public string GetEffectiveMoviesLibraryName()
        => !string.IsNullOrWhiteSpace(MoviesLibraryName) ? MoviesLibraryName.Trim() : $"Filme ({GetEffectiveBadgeName()})";

    public string GetEffectiveSeriesLibraryName()
        => !string.IsNullOrWhiteSpace(SeriesLibraryName) ? SeriesLibraryName.Trim() : $"Serien ({GetEffectiveBadgeName()})";

    public (string MoviesDir, string TvDir) GetStorageDirectories(string rootDir)
    {
        var cleanRoot = string.IsNullOrWhiteSpace(rootDir) ? "/data/emby" : rootDir.Trim();
        if (LibraryMode == ProfileLibraryMode.Shared)
        {
            return (Path.Combine(cleanRoot, "movies"), Path.Combine(cleanRoot, "tv"));
        }

        var profileRoot = Path.Combine(cleanRoot, "profiles", GetProfileSlug());
        return (Path.Combine(profileRoot, "movies"), Path.Combine(profileRoot, "tv"));
    }

    public bool NeedsReauthentication()
    {
        if (ReauthenticateIntervalDays <= 0 || string.IsNullOrWhiteSpace(Username) || string.IsNullOrWhiteSpace(Password))
        {
            return false;
        }

        return !LastAuthUtc.HasValue || (DateTime.UtcNow - LastAuthUtc.Value).TotalDays >= ReauthenticateIntervalDays;
    }

    public HashSet<string> GetAllowedAudioLanguagesSet()
        => ParseNormalizedLanguageCsv(AllowedAudioLanguages);

    public HashSet<string> GetExcludedOriginalLanguagesSet()
        => ParseNormalizedLanguageCsv(ExcludedOriginalLanguages);

    public HashSet<string> GetExcludedGenresSet()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(ExcludedGenres))
        {
            return set;
        }

        foreach (var raw in ExcludedGenres.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            set.Add(raw);
        }

        return set;
    }

    private static HashSet<string> ParseNormalizedLanguageCsv(string? csv)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(csv))
        {
            return set;
        }

        foreach (var raw in csv.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var norm = NormalizeLanguageCode(raw);
            if (!string.IsNullOrWhiteSpace(norm))
            {
                set.Add(norm);
            }
        }

        return set;
    }

    public static string NormalizeLanguageCode(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang))
        {
            return string.Empty;
        }

        var code = lang.Trim().ToLowerInvariant();
        var dashIdx = code.IndexOfAny(new[] { '-', '_' });
        if (dashIdx > 0)
        {
            code = code[..dashIdx];
        }

        return code switch
        {
            "eng" or "english" => "en",
            "ger" or "deu" or "german" or "deutsch" => "de",
            "jpn" or "japanese" => "ja",
            "fra" or "fre" or "french" => "fr",
            "spa" or "spanish" => "es",
            "ita" or "italian" => "it",
            "kor" or "korean" => "ko",
            "zho" or "chi" or "chinese" => "zh",
            "hin" or "hindi" => "hi",
            "tam" or "tamil" => "ta",
            "tel" or "telugu" => "te",
            "mal" or "malayalam" => "ml",
            "kan" or "kannada" => "kn",
            "ben" or "bengali" => "bn",
            "mar" or "marathi" => "mr",
            "pan" or "punjabi" => "pa",
            _ => code
        };
    }

    public bool MatchesYearFilter(int? productionYear)
    {
        if (MinReleaseYear <= 0)
        {
            return true;
        }

        if (!productionYear.HasValue || productionYear.Value <= 0)
        {
            return IncludeUnknownYear;
        }

        return productionYear.Value > MinReleaseYear;
    }

    public bool MatchesSeriesYearFilter(Models.EmbyItemDto series, IEnumerable<Models.EmbyItemDto>? seriesEpisodes = null)
    {
        if (MinReleaseYear <= 0)
        {
            return true;
        }

        var seriesYear = series.ProductionYear ?? series.PremiereDate?.Year;
        if (seriesYear is > 0 && seriesYear.Value > MinReleaseYear)
        {
            return true;
        }

        if (string.Equals(series.Status, "Continuing", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(series.Status, "Ongoing", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (seriesEpisodes != null)
        {
            foreach (var ep in seriesEpisodes)
            {
                var epYear = ep.PremiereDate?.Year ?? ep.ProductionYear;
                if (epYear is > 0 && epYear.Value > MinReleaseYear)
                {
                    return true;
                }
            }
        }

        return (!seriesYear.HasValue || seriesYear.Value <= 0) && IncludeUnknownYear;
    }

    public bool IsSeriesTitleExcluded(string? title)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(ExcludedSeriesTitles))
        {
            return false;
        }

        static string NormalizeTitle(string input)
        {
            var sb = new System.Text.StringBuilder(input.Length);
            var lastSpace = false;
            foreach (var ch in input)
            {
                if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(char.ToLowerInvariant(ch));
                    lastSpace = false;
                }
                else if (!lastSpace)
                {
                    sb.Append(' ');
                    lastSpace = true;
                }
            }
            return sb.ToString().Trim();
        }

        var normalizedTitle = NormalizeTitle(title);
        var paddedTitle = $" {normalizedTitle} ";
        foreach (var raw in ExcludedSeriesTitles.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var normRaw = NormalizeTitle(raw);
            if (string.IsNullOrWhiteSpace(normRaw))
            {
                continue;
            }

            // Require whole-word boundary match for short single tokens (e.g. "Nana" must not exclude "Banana Fish").
            if (normRaw.Length <= 5 && !normRaw.Contains(' ', StringComparison.Ordinal))
            {
                if (paddedTitle.Contains($" {normRaw} ", StringComparison.Ordinal))
                {
                    return true;
                }

                continue;
            }

            if (title.Contains(raw, StringComparison.OrdinalIgnoreCase) ||
                normalizedTitle.Contains(normRaw, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public bool MatchesSeriesPolicy(Models.EmbyItemDto series, IReadOnlyCollection<Models.EmbyItemDto>? seriesEpisodes)
    {
        if (IsSeriesTitleExcluded(series.Name))
        {
            return false;
        }

        if (MaxEpisodeCount > 0 && seriesEpisodes != null && seriesEpisodes.Count > MaxEpisodeCount)
        {
            return false;
        }

        return true;
    }

    public EmbyUserAccountEntry? GetAccountForUser(string? usernameOrId, bool allowPublicFallback)
    {
        var normalized = PluginConfiguration.NormalizeId(usernameOrId);
        if (!string.IsNullOrWhiteSpace(normalized) && UserAccounts != null)
        {
            var match = UserAccounts.FirstOrDefault(u =>
                string.Equals(PluginConfiguration.NormalizeId(u.JellyfinUser), normalized, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(PluginConfiguration.NormalizeId(u.JellyfinUserId), normalized, StringComparison.OrdinalIgnoreCase));
            if (match != null && (!string.IsNullOrWhiteSpace(match.AccessToken) || !string.IsNullOrWhiteSpace(match.EmbyPassword)))
            {
                return match;
            }
        }

        if (allowPublicFallback && (!string.IsNullOrWhiteSpace(ApiKey) || !string.IsNullOrWhiteSpace(Password)))
        {
            return new EmbyUserAccountEntry
            {
                EmbyServerUrl = ServerUrl,
                EmbyUsername = Username,
                EmbyPassword = Password,
                EmbyUserId = UserId,
                AccessToken = ApiKey,
                ServerId = ServerId
            };
        }

        return null;
    }
}

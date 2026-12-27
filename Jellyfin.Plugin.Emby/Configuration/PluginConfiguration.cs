using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Emby.Configuration;

public partial class PluginConfiguration : BasePluginConfiguration
{
    public PluginConfiguration()
    {
        EmbyServerUrl = string.Empty;
        EmbyUsername = string.Empty;
        EmbyPassword = string.Empty;
        EmbyApiKey = string.Empty;
        EmbyUserId = string.Empty;
        EmbyServerId = string.Empty;
        EmbyServerType = RemoteServerType.Auto;
        EmbyDetectedServerType = RemoteServerType.Auto;
        EmbyLastAuthUtc = null;
        EnablePosterBadges = true;
        EnableStreamingChannel = true;
        EnablePublicFallbackForUnlinkedUsers = true;
        PrimaryJellyfinUser = string.Empty;
        PrimaryJellyfinUserId = string.Empty;
        EnableLibraryFederation = true;
        EnableSmartCrossSourceDedup = true;
        StreamHubRootPath = "/data/animekai";
        EnableMoviesFederation = true;
        EnableSeriesFederation = true;
        AttachToExistingLibraries = false;
        TargetMoviesLibraryName = "Filme (Emby)";
        TargetSeriesLibraryName = "Serien (Emby)";
        CreateDedicatedEmbyLibraries = true;
        StrmLibraryPath = "/data/emby";
        PublicServerUrl = string.Empty;
        UseDirectEmbyStreamUrls = true;
        EnablePlayheadSync = false;
        EnableFavoriteSync = false;
        FetchArtworkFromEmby = true;
        UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
        EnableSeerrRequestGuard = true;
        SeerrUrl = "http://jellyseerr:5055";
        SeerrApiKey = string.Empty;
        SonarrUrl = "http://sonarr:8989";
        SonarrApiKey = string.Empty;
        RadarrUrl = "http://radarr:7878";
        RadarrApiKey = string.Empty;
        ExcludedTmdbIds = string.Empty;
        SyncIntervalHours = 24;
        EnableIncrementalSync = true;
        ApiRequestDelayMs = 50;
        LastSyncUtc = null;
        LastSyncItemCount = 0;
        EnableVirtualMode = false;
        EnableVirtualGlobalSearch = true;
        VirtualSearchTimeoutMs = 1200;
        EnableHomeScreenSections = true;
        DefaultSyncMode = EmbySyncMode.Strm;
        MaxConcurrentDownloads = 2;
        DownloadBandwidthLimitKbps = 0;
        AutoRemoveStrmOnDownload = true;
        ServerProfiles = new List<EmbyServerProfile>();
        UserAccounts = new List<EmbyUserAccountEntry>();
    }

    public string EmbyServerUrl { get; set; }
    public string EmbyUsername { get; set; }
    public string EmbyPassword { get; set; }
    public string EmbyApiKey { get; set; }
    public string EmbyUserId { get; set; }
    public string EmbyServerId { get; set; }
    public RemoteServerType EmbyServerType { get; set; }
    public RemoteServerType EmbyDetectedServerType { get; set; }
    public DateTime? EmbyLastAuthUtc { get; set; }
    public bool EnablePosterBadges { get; set; }

    public bool EnableStreamingChannel { get; set; }
    public bool EnablePublicFallbackForUnlinkedUsers { get; set; }
    public string PrimaryJellyfinUser { get; set; }
    public string PrimaryJellyfinUserId { get; set; }

    public bool EnableLibraryFederation { get; set; }
    public bool EnableSmartCrossSourceDedup { get; set; }
    public string DedupPriorityMode { get; set; } = "QualityLanguageFirst";
    public bool FilterSiloLocalEpisodeSeries { get; set; } = true;
    public string StreamHubRootPath { get; set; }
    public bool EnableMoviesFederation { get; set; }
    public bool EnableSeriesFederation { get; set; }
    public bool AttachToExistingLibraries { get; set; }
    public string TargetMoviesLibraryName { get; set; }
    public string TargetSeriesLibraryName { get; set; }
    public bool CreateDedicatedEmbyLibraries { get; set; }
    public string StrmLibraryPath { get; set; }
    public string PublicServerUrl { get; set; }
    public bool UseDirectEmbyStreamUrls { get; set; }

    public bool EnablePlayheadSync { get; set; }
    public bool EnableFavoriteSync { get; set; }
    public bool FetchArtworkFromEmby { get; set; }
    public string UserAgent { get; set; }

    public bool EnableSeerrRequestGuard { get; set; }
    public string SeerrUrl { get; set; }
    public string SeerrApiKey { get; set; }
    public string SonarrUrl { get; set; }
    public string SonarrApiKey { get; set; }
    public string RadarrUrl { get; set; }
    public string RadarrApiKey { get; set; }
    public string ExcludedTmdbIds { get; set; }
    public string ExcludedSeriesTitles { get; set; } = string.Empty;
    public string ExcludedMovieTitles { get; set; } = string.Empty;
    public bool ExcludeMakingOfAndBts { get; set; }
    public bool EnableTmdbPosterFallback { get; set; } = true;
    public List<SeerrQualityProfile> QualityProfiles { get; set; } = new();

    public static List<SeerrQualityProfile> CreateDefaultQualityProfiles() => new()
    {
        new SeerrQualityProfile
        {
            Name = "Anime (EN > DE > JA+Sub)",
            Category = "Anime",
            CutoffQuality = "1080p",
            PreferredLanguages = "en,de,ja",
            RealFileWeight = 0,
            StrmFileWeight = 50,
            QualityStepWeight = 150,
            LanguageMatchWeight = 240,
            DualAudioBonus = 150
        },
        new SeerrQualityProfile { Name = "Movies (EN > DE Real > .strm)", Category = "Movie", CutoffQuality = "1080p", PreferredLanguages = "en,de" },
        new SeerrQualityProfile { Name = "Series (EN > DE Complete > Partial)", Category = "Series", CutoffQuality = "1080p", PreferredLanguages = "en,de" }
    };

    public List<SeerrQualityProfile> GetEffectiveQualityProfiles()
    {
        if (QualityProfiles == null || QualityProfiles.Count == 0)
        {
            return CreateDefaultQualityProfiles();
        }

        return QualityProfiles
            .GroupBy(p => ($"{p.Name?.Trim()}|{p.Category?.Trim()}").ToUpperInvariant())
            .Select(g => g.First())
            .ToList();
    }
    public AutoModeSettings AutoMode { get; set; } = new();

    public int SyncIntervalHours { get; set; }
    public bool EnableIncrementalSync { get; set; }
    public int ApiRequestDelayMs { get; set; }
    public DateTime? LastSyncUtc { get; set; }
    public int LastSyncItemCount { get; set; }

    public bool EnableVirtualMode { get; set; }
    public bool EnableVirtualGlobalSearch { get; set; }
    public int VirtualSearchTimeoutMs { get; set; }
    public bool EnableHomeScreenSections { get; set; }

    public EmbySyncMode DefaultSyncMode { get; set; }
    public int MaxConcurrentDownloads { get; set; }
    public int DownloadBandwidthLimitKbps { get; set; }
    public bool AutoRemoveStrmOnDownload { get; set; }
    public List<EmbyServerProfile> ServerProfiles { get; set; }

    public List<EmbyUserAccountEntry> UserAccounts { get; set; }

    public EmbySyncMode GetEffectiveSyncMode(EmbyServerProfile? profile = null)
        => profile?.SyncMode ?? DefaultSyncMode;

    public List<EmbyServerProfile> GetEffectiveServerProfiles(bool includeDisabled = false)
    {
        if (ServerProfiles != null && ServerProfiles.Count > 0)
        {
            return ServerProfiles
                .Where(p => p != null && (includeDisabled || p.Enabled) && !string.IsNullOrWhiteSpace(p.GetNormalizedUrl()))
                .OrderBy(p => p.Priority)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var legacyUrl = GetNormalizedEmbyServerUrl();
        if (string.IsNullOrWhiteSpace(legacyUrl))
        {
            return new List<EmbyServerProfile>();
        }

        return new List<EmbyServerProfile>
        {
            new()
            {
                Id = "default",
                Name = "Primary Emby",
                Enabled = true,
                Priority = 1,
                ServerType = EmbyServerType,
                DetectedServerType = EmbyDetectedServerType,
                LibraryMode = ProfileLibraryMode.Shared,
                BadgeName = "Emby",
                ServerUrl = legacyUrl,
                Username = EmbyUsername,
                Password = EmbyPassword,
                ApiKey = EmbyApiKey,
                UserId = EmbyUserId,
                ServerId = EmbyServerId,
                LastAuthUtc = EmbyLastAuthUtc,
                SyncMode = DefaultSyncMode,
                EnableLibraryFederation = EnableLibraryFederation,
                EnablePlayheadSync = EnablePlayheadSync,
                EnableFavoriteSync = EnableFavoriteSync,
                ApiRequestDelayMs = ApiRequestDelayMs,
                LastSyncUtc = LastSyncUtc,
                LastSyncItemCount = LastSyncItemCount,
                UserAccounts = UserAccounts ?? new List<EmbyUserAccountEntry>()
            }
        };
    }

    public EmbyUserAccountEntry? GetAccountForUser(string? usernameOrId)
    {
        var normalized = NormalizeId(usernameOrId);
        if (!string.IsNullOrWhiteSpace(normalized) && UserAccounts != null)
        {
            var match = UserAccounts.FirstOrDefault(u =>
                string.Equals(NormalizeId(u.JellyfinUser), normalized, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(NormalizeId(u.JellyfinUserId), normalized, StringComparison.OrdinalIgnoreCase));
            if (match != null && (!string.IsNullOrWhiteSpace(match.AccessToken) || !string.IsNullOrWhiteSpace(match.EmbyPassword)))
            {
                return match;
            }
        }

        if ((EnablePublicFallbackForUnlinkedUsers || IsPrimaryUser(usernameOrId)) &&
            (!string.IsNullOrWhiteSpace(EmbyApiKey) || !string.IsNullOrWhiteSpace(EmbyPassword)))
        {
            return new EmbyUserAccountEntry
            {
                JellyfinUser = PrimaryJellyfinUser,
                JellyfinUserId = PrimaryJellyfinUserId,
                EmbyServerUrl = EmbyServerUrl,
                EmbyUsername = EmbyUsername,
                EmbyPassword = EmbyPassword,
                EmbyUserId = EmbyUserId,
                AccessToken = EmbyApiKey,
                ServerId = EmbyServerId
            };
        }

        return null;
    }

    public bool IsPrimaryUser(string? usernameOrId)
    {
        if (string.IsNullOrWhiteSpace(usernameOrId))
        {
            return false;
        }

        var norm = NormalizeId(usernameOrId);
        return (!string.IsNullOrWhiteSpace(PrimaryJellyfinUser) && string.Equals(norm, NormalizeId(PrimaryJellyfinUser), StringComparison.OrdinalIgnoreCase)) ||
               (!string.IsNullOrWhiteSpace(PrimaryJellyfinUserId) && string.Equals(norm, NormalizeId(PrimaryJellyfinUserId), StringComparison.OrdinalIgnoreCase));
    }

    public static string NormalizeId(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Replace("-", string.Empty, StringComparison.Ordinal).Trim();

    public string GetNormalizedEmbyServerUrl(string? overrideUrl = null)
    {
        var url = !string.IsNullOrWhiteSpace(overrideUrl) ? overrideUrl : EmbyServerUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            var envUrl = Environment.GetEnvironmentVariable("EMBY_PEER_URL");
            if (!string.IsNullOrWhiteSpace(envUrl))
            {
                url = envUrl;
            }
        }

        return string.IsNullOrWhiteSpace(url) ? string.Empty : url.Trim().TrimEnd('/');
    }

    public string GetPublicServerUrl(string? requestScheme = null, string? requestHost = null)
    {
        if (!string.IsNullOrWhiteSpace(requestScheme) && !string.IsNullOrWhiteSpace(requestHost))
        {
            return $"{requestScheme}://{requestHost}".TrimEnd('/');
        }

        if (!string.IsNullOrWhiteSpace(PublicServerUrl))
        {
            return PublicServerUrl.TrimEnd('/');
        }

        var published = Environment.GetEnvironmentVariable("JELLYFIN_PublishedServerUrl");
        if (!string.IsNullOrWhiteSpace(published))
        {
            return published.TrimEnd('/');
        }

        return "http://127.0.0.1:8096";
    }
    public int InitialSyncDelaySeconds { get; set; } = 45;

    public bool DeployLibraryArtworkOnStartup { get; set; } = true;
}

public class EmbyUserAccountEntry
{
    public string JellyfinUser { get; set; } = string.Empty;
    public string JellyfinUserId { get; set; } = string.Empty;
    public string EmbyServerUrl { get; set; } = string.Empty;
    public string EmbyUsername { get; set; } = string.Empty;
    public string EmbyPassword { get; set; } = string.Empty;
    public string EmbyUserId { get; set; } = string.Empty;
    public string AccessToken { get; set; } = string.Empty;
    public string ServerId { get; set; } = string.Empty;
}

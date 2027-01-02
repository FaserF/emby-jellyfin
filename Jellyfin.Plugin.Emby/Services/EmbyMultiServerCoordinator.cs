using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Services;

public sealed class EmbyMultiServerCoordinator
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<EmbyMultiServerCoordinator> _logger;
    private readonly Func<PluginConfiguration> _configProvider;

    public EmbyMultiServerCoordinator(
        IHttpClientFactory httpClientFactory,
        ILoggerFactory loggerFactory,
        ILogger<EmbyMultiServerCoordinator> logger,
        Func<PluginConfiguration>? configProvider = null)
    {
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
        _logger = logger;
        _configProvider = configProvider ?? (() => Plugin.Instance?.Configuration ?? new PluginConfiguration());
    }

    public IReadOnlyList<EmbyServerProfile> GetOrderedProfiles(bool includeDisabled = false)
        => _configProvider().GetEffectiveServerProfiles(includeDisabled);

    public EmbyServerProfile? ResolveProfile(string? profileId)
    {
        var profiles = GetOrderedProfiles(includeDisabled: true);
        if (!string.IsNullOrWhiteSpace(profileId))
        {
            var match = profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                return match;
            }
        }

        return profiles.FirstOrDefault(p => p.Enabled) ?? profiles.FirstOrDefault();
    }

    public EmbyServerProfile? ResolveProfileForItem(string? itemPath, string? serverId = null, string? shortcutPath = null)
    {
        var profiles = GetOrderedProfiles(includeDisabled: true);
        if (!string.IsNullOrWhiteSpace(itemPath))
        {
            var normalizedPath = itemPath.Replace('\\', '/');
            foreach (var profile in profiles)
            {
                if (profile.LibraryMode != ProfileLibraryMode.Shared)
                {
                    var marker = $"/profiles/{profile.GetProfileSlug()}/";
                    if (normalizedPath.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    {
                        return profile;
                    }
                }
            }
        }

        var byShortcut = MatchProfileByShortcutUrl(profiles, shortcutPath);
        if (byShortcut != null)
        {
            return byShortcut;
        }

        if (!string.IsNullOrWhiteSpace(serverId))
        {
            var serverMatches = profiles
                .Where(p => string.Equals(p.ServerId, serverId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (serverMatches.Count == 1)
            {
                return serverMatches[0];
            }

            if (serverMatches.Count > 1)
            {
                _logger.LogWarning(
                    "Ambiguous ServerId '{ServerId}' matches {Count} profiles ({Names}); skipping ServerId fallback to avoid cross-routing.",
                    serverId,
                    serverMatches.Count,
                    string.Join(", ", serverMatches.Select(p => p.Id)));
                return null;
            }
        }

        // Never cross-route an unmatched /profiles/<slug>/ item to an unrelated server.
        if (!string.IsNullOrWhiteSpace(itemPath) &&
            itemPath.Replace('\\', '/').Contains("/profiles/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return profiles.FirstOrDefault(p => p.Enabled) ?? profiles.FirstOrDefault();
    }

    internal static EmbyServerProfile? MatchProfileByShortcutUrl(
        IReadOnlyList<EmbyServerProfile> profiles,
        string? shortcutPath)
    {
        if (string.IsNullOrWhiteSpace(shortcutPath) || !Uri.TryCreate(shortcutPath.Trim(), UriKind.Absolute, out var targetUri))
        {
            return null;
        }

        // Honor explicit profileId query param on local plugin proxy URLs.
        if (targetUri.AbsolutePath.Contains("/api/embyPlugin/stream/", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(targetUri.Query))
        {
            foreach (var pair in targetUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=', 2);
                if (kv.Length == 2 && string.Equals(kv[0], "profileId", StringComparison.OrdinalIgnoreCase))
                {
                    var wantedId = Uri.UnescapeDataString(kv[1]);
                    var byId = profiles.FirstOrDefault(p => string.Equals(p.Id, wantedId, StringComparison.OrdinalIgnoreCase));
                    if (byId != null)
                    {
                        return byId;
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(targetUri.Host))
        {
            return null;
        }

        foreach (var profile in profiles)
        {
            if (string.IsNullOrWhiteSpace(profile.ServerUrl))
            {
                continue;
            }

            if (Uri.TryCreate(profile.ServerUrl.Trim(), UriKind.Absolute, out var srvUri) &&
                string.Equals(srvUri.Host, targetUri.Host, StringComparison.OrdinalIgnoreCase))
            {
                return profile;
            }
        }

        return null;
    }

    public async Task<EmbyAvailabilityMatch> CheckAvailabilityAcrossServersAsync(
        string mediaType,
        string? tmdbId,
        string? tvdbId = null,
        string? imdbId = null,
        CancellationToken cancellationToken = default)
    {
        var profiles = GetOrderedProfiles();
        using var client = new EmbyApiClient(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());

        var embyType = string.Equals(mediaType, "tv", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(mediaType, "series", StringComparison.OrdinalIgnoreCase)
            ? "Series"
            : "Movie";

        foreach (var profile in profiles)
        {
            var (baseUrl, token, _, srvId) = await client.EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            var items = await client.GetItemsForProfileAsync(
                profile,
                embyType,
                fields: "ProviderIds,ProductionYear",
                cancellationToken: cancellationToken).ConfigureAwait(false);

            foreach (var item in items)
            {
                if (!MatchesExternalId(item, tmdbId, tvdbId, imdbId))
                {
                    continue;
                }

                var effectiveSrvId = !string.IsNullOrWhiteSpace(item.ServerId) ? item.ServerId : srvId;
                return new EmbyAvailabilityMatch
                {
                    Available = true,
                    MediaType = mediaType,
                    EmbyItemId = item.Id,
                    Title = item.Name,
                    Year = item.ProductionYear,
                    EmbyWebUrl = profile.GetWebItemUrl(item.Id, effectiveSrvId, baseUrl),
                    DirectStreamUrl = client.GetDirectStreamUrl(baseUrl, item.Id, token, profile.GetEffectiveServerType())
                };
            }
        }

        return new EmbyAvailabilityMatch { Available = false, MediaType = mediaType };
    }

    public async Task<List<(EmbyServerProfile Profile, EmbyItemDto Item, string BaseUrl, string Token)>> FindMatchingItemsAcrossServersAsync(
        string embyType,
        string? tmdbId,
        string? tvdbId,
        string? imdbId,
        CancellationToken cancellationToken = default)
    {
        var matches = new List<(EmbyServerProfile, EmbyItemDto, string, string)>();
        if (string.IsNullOrWhiteSpace(tmdbId) && string.IsNullOrWhiteSpace(tvdbId) && string.IsNullOrWhiteSpace(imdbId))
        {
            return matches;
        }

        var profiles = GetOrderedProfiles();
        using var client = new EmbyApiClient(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());

        foreach (var profile in profiles)
        {
            try
            {
                var (baseUrl, token, _, _) = await client.EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
                {
                    continue;
                }

                var items = await client.GetItemsForProfileAsync(
                    profile,
                    embyType,
                    fields: "ProviderIds,MediaSources,MediaStreams",
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                var match = items.FirstOrDefault(i => MatchesExternalId(i, tmdbId, tvdbId, imdbId));
                if (match != null)
                {
                    matches.Add((profile, match, baseUrl, token));
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Multi-server lookup failed on {Server}", profile.Name);
            }
        }

        return matches;
    }

    public static bool MatchesExternalId(EmbyItemDto item, string? tmdbId, string? tvdbId, string? imdbId)
    {
        var itemTmdb = item.GetProviderId("Tmdb");
        var itemTvdb = item.GetProviderId("Tvdb");
        var itemImdb = item.GetProviderId("Imdb");

        return (!string.IsNullOrWhiteSpace(tmdbId) && string.Equals(itemTmdb, tmdbId.Trim(), StringComparison.OrdinalIgnoreCase)) ||
               (!string.IsNullOrWhiteSpace(tvdbId) && string.Equals(itemTvdb, tvdbId.Trim(), StringComparison.OrdinalIgnoreCase)) ||
               (!string.IsNullOrWhiteSpace(imdbId) && string.Equals(itemImdb, imdbId.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}

using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Providers;

internal static class EmbyMetadataMapper
{
    internal static EmbyServerProfile? ResolveProfileForPath(
        string? path,
        out bool isBlocked,
        PluginConfiguration? config = null)
    {
        isBlocked = false;
        var effectiveConfig = config ?? Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var profiles = effectiveConfig.GetEffectiveServerProfiles(includeDisabled: true);
        var normalizedPath = (path ?? string.Empty).Replace('\\', '/');
        var hasProfileSegment = normalizedPath.Contains("/profiles/", StringComparison.OrdinalIgnoreCase);

        var matched = profiles.FirstOrDefault(p =>
            p.LibraryMode != ProfileLibraryMode.Shared &&
            normalizedPath.Contains($"/profiles/{p.GetProfileSlug()}/", StringComparison.OrdinalIgnoreCase));

        if (matched != null)
        {
            if (!matched.Enabled)
            {
                isBlocked = true;
                return null;
            }

            return matched;
        }

        if (hasProfileSegment)
        {
            isBlocked = true;
            return null;
        }

        return profiles.FirstOrDefault(p => p.Enabled) ?? profiles.FirstOrDefault();
    }

    internal static void ApplyCommonMetadata<T>(EmbyItemDto item, T target, MetadataResult<T> result)
        where T : BaseItem
    {
        target.ForcedSortName = !string.IsNullOrWhiteSpace(item.ForcedSortName)
            ? item.ForcedSortName
            : item.SortName;
        target.CriticRating = item.CriticRating;
        target.CustomRating = item.CustomRating;

        if (item.Genres != null)
        {
            foreach (var g in item.Genres.Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                target.AddGenre(g.Trim());
            }
        }

        if (item.Tags != null)
        {
            foreach (var tag in item.Tags.Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                target.AddTag(tag.Trim());
            }
        }

        if (item.Studios != null)
        {
            foreach (var studio in item.Studios.Where(s => !string.IsNullOrWhiteSpace(s.Name)))
            {
                target.AddStudio(studio.Name.Trim());
            }
        }

        if (item.People != null)
        {
            foreach (var p in item.People.Where(x => !string.IsNullOrWhiteSpace(x.Name)))
            {
                result.AddPerson(new PersonInfo
                {
                    Name = p.Name.Trim(),
                    Role = p.Role,
                    Type = MapPersonKind(p.Type)
                });
            }
        }

        if (item.GetProviderId("Tmdb") is { } tmdb)
        {
            target.SetProviderId(MetadataProvider.Tmdb, tmdb);
        }

        if (item.GetProviderId("Imdb") is { } imdb)
        {
            target.SetProviderId(MetadataProvider.Imdb, imdb);
        }

        if (item.GetProviderId("Tvdb") is { } tvdb)
        {
            target.SetProviderId(MetadataProvider.Tvdb, tvdb);
        }
    }

    internal static PersonKind MapPersonKind(string? type) => type?.Trim().ToLowerInvariant() switch
    {
        "director" => PersonKind.Director,
        "writer" => PersonKind.Writer,
        "producer" => PersonKind.Producer,
        "composer" => PersonKind.Composer,
        "gueststar" => PersonKind.GuestStar,
        _ => PersonKind.Actor
    };

    internal static SeriesStatus? MapSeriesStatus(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        "continuing" => SeriesStatus.Continuing,
        "ended" => SeriesStatus.Ended,
        "unreleased" => SeriesStatus.Unreleased,
        _ => null
    };
}

public class EmbyMovieProvider : IRemoteMetadataProvider<Movie, MovieInfo>, IHasOrder
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;

    public EmbyMovieProvider(IHttpClientFactory httpClientFactory, ILoggerFactory loggerFactory)
    {
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
    }

    public string Name => "Emby";
    public int Order => 2;

    private EmbyApiClient CreateClient() =>
        new(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());

    public async Task<IEnumerable<RemoteSearchResult>> GetSearchResults(MovieInfo searchInfo, CancellationToken cancellationToken)
    {
        var results = new List<RemoteSearchResult>();
        var embyId = EmbyIdKeys.GetItemId(searchInfo.ProviderIds) ?? EmbyIdKeys.ExtractItemIdFromPath(searchInfo.Path);
        if (string.IsNullOrWhiteSpace(embyId))
        {
            return results;
        }

        var profile = EmbyMetadataMapper.ResolveProfileForPath(searchInfo.Path, out var isBlocked);
        if (isBlocked)
        {
            return results;
        }

        using var client = CreateClient();
        var (baseUrl, token, _, _) = profile != null
            ? await client.EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false)
            : await client.EnsureAuthenticatedAsync(null, cancellationToken).ConfigureAwait(false);
        var item = profile != null
            ? await client.GetItemForProfileAsync(profile, embyId, cancellationToken).ConfigureAwait(false)
            : await client.GetItemAsync(embyId, null, cancellationToken).ConfigureAwait(false);
        if (item != null)
        {
            var r = new RemoteSearchResult
            {
                Name = EmbyNfoFormatter.CleanTitle(item.Name, item.ProductionYear),
                Overview = string.IsNullOrWhiteSpace(item.Overview) ? null : item.Overview.Trim(),
                ProductionYear = item.ProductionYear,
                PremiereDate = item.PremiereDate,
                ImageUrl = !string.IsNullOrWhiteSpace(baseUrl) ? client.GetPrimaryImageUrl(baseUrl, item.Id, token, serverType: profile?.GetEffectiveServerType()) : null,
                SearchProviderName = Name
            };
            EmbyIdKeys.SetMovieId(r, item.Id);
            if (item.GetProviderId("Tmdb") is { } tmdb)
            {
                r.SetProviderId(MetadataProvider.Tmdb, tmdb);
            }

            if (item.GetProviderId("Imdb") is { } imdb)
            {
                r.SetProviderId(MetadataProvider.Imdb, imdb);
            }

            results.Add(r);
        }

        return results;
    }

    public async Task<MetadataResult<Movie>> GetMetadata(MovieInfo info, CancellationToken cancellationToken)
    {
        var result = new MetadataResult<Movie>();
        var embyId = EmbyIdKeys.GetItemId(info.ProviderIds) ?? EmbyIdKeys.ExtractItemIdFromPath(info.Path);
        if (string.IsNullOrWhiteSpace(embyId))
        {
            return result;
        }

        var profile = EmbyMetadataMapper.ResolveProfileForPath(info.Path, out var isBlocked);
        if (isBlocked)
        {
            return result;
        }

        using var client = CreateClient();
        var item = profile != null
            ? await client.GetItemForProfileAsync(profile, embyId, cancellationToken).ConfigureAwait(false)
            : await client.GetItemAsync(embyId, null, cancellationToken).ConfigureAwait(false);
        if (item == null)
        {
            return result;
        }

        var hasUpstreamIds = item.GetProviderId("Tmdb") != null || item.GetProviderId("Imdb") != null;
        if (EmbyNfoFormatter.IsSceneReleaseTitle(item.Name) && string.IsNullOrWhiteSpace(item.Overview) && !hasUpstreamIds)
        {
            // Defer to TMDB/IMDb providers instead of poisoning metadata with raw scene release names.
            return result;
        }

        var movie = new Movie
        {
            Name = EmbyNfoFormatter.CleanTitle(item.Name, item.ProductionYear),
            OriginalTitle = string.IsNullOrWhiteSpace(item.OriginalTitle) ? null : EmbyNfoFormatter.CleanTitle(item.OriginalTitle, item.ProductionYear),
            Overview = string.IsNullOrWhiteSpace(item.Overview) ? null : item.Overview.Trim(),
            ProductionYear = item.ProductionYear,
            PremiereDate = item.PremiereDate,
            CommunityRating = item.CommunityRating,
            OfficialRating = item.OfficialRating,
            RunTimeTicks = item.RunTimeTicks,
            Tagline = item.Taglines?.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))
        };

        EmbyIdKeys.SetMovieId(movie, item.Id);
        EmbyMetadataMapper.ApplyCommonMetadata(item, movie, result);

        result.Item = movie;
        result.HasMetadata = true;
        return result;
    }

    public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken cancellationToken) =>
        CreateClient().HttpClient.GetAsync(url, cancellationToken);
}

public class EmbySeriesProvider : IRemoteMetadataProvider<Series, SeriesInfo>, IHasOrder
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;

    public EmbySeriesProvider(IHttpClientFactory httpClientFactory, ILoggerFactory loggerFactory)
    {
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
    }

    public string Name => "Emby";
    public int Order => 2;

    private EmbyApiClient CreateClient() =>
        new(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());

    public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(SeriesInfo searchInfo, CancellationToken cancellationToken) =>
        Task.FromResult<IEnumerable<RemoteSearchResult>>(Array.Empty<RemoteSearchResult>());

    public async Task<MetadataResult<Series>> GetMetadata(SeriesInfo info, CancellationToken cancellationToken)
    {
        var result = new MetadataResult<Series>();
        var embyId = EmbyIdKeys.GetItemId(info.ProviderIds) ?? EmbyIdKeys.ExtractSeriesIdFromPath(info.Path);
        if (string.IsNullOrWhiteSpace(embyId))
        {
            return result;
        }

        var profile = EmbyMetadataMapper.ResolveProfileForPath(info.Path, out var isBlocked);
        if (isBlocked)
        {
            return result;
        }

        using var client = CreateClient();
        var item = profile != null
            ? await client.GetItemForProfileAsync(profile, embyId, cancellationToken).ConfigureAwait(false)
            : await client.GetItemAsync(embyId, null, cancellationToken).ConfigureAwait(false);
        if (item == null)
        {
            return result;
        }

        var hasUpstreamIds = item.GetProviderId("Tvdb") != null || item.GetProviderId("Tmdb") != null || item.GetProviderId("Imdb") != null;
        if (EmbyNfoFormatter.IsSceneReleaseTitle(item.Name) && string.IsNullOrWhiteSpace(item.Overview) && !hasUpstreamIds)
        {
            return result;
        }

        var series = new Series
        {
            Name = EmbyNfoFormatter.CleanTitle(item.Name, item.ProductionYear),
            OriginalTitle = string.IsNullOrWhiteSpace(item.OriginalTitle) ? null : EmbyNfoFormatter.CleanTitle(item.OriginalTitle, item.ProductionYear),
            Overview = string.IsNullOrWhiteSpace(item.Overview) ? null : item.Overview.Trim(),
            ProductionYear = item.ProductionYear,
            PremiereDate = item.PremiereDate,
            CommunityRating = item.CommunityRating,
            OfficialRating = item.OfficialRating,
            Status = EmbyMetadataMapper.MapSeriesStatus(item.Status),
            AirTime = item.AirTime,
            AirDays = item.AirDays?
                .Select(d => Enum.TryParse<DayOfWeek>(d, true, out var dow) ? (DayOfWeek?)dow : null)
                .Where(d => d.HasValue)
                .Select(d => d!.Value)
                .ToArray() ?? Array.Empty<DayOfWeek>()
        };

        EmbyIdKeys.SetSeriesId(series, item.Id);
        EmbyMetadataMapper.ApplyCommonMetadata(item, series, result);

        result.Item = series;
        result.HasMetadata = true;
        return result;
    }

    public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken cancellationToken) =>
        CreateClient().HttpClient.GetAsync(url, cancellationToken);
}

public class EmbyEpisodeProvider : IRemoteMetadataProvider<Episode, EpisodeInfo>, IHasOrder
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;

    public EmbyEpisodeProvider(IHttpClientFactory httpClientFactory, ILoggerFactory loggerFactory)
    {
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
    }

    public string Name => "Emby";
    public int Order => 2;

    private EmbyApiClient CreateClient() =>
        new(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());

    public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(EpisodeInfo searchInfo, CancellationToken cancellationToken) =>
        Task.FromResult<IEnumerable<RemoteSearchResult>>(Array.Empty<RemoteSearchResult>());

    public async Task<MetadataResult<Episode>> GetMetadata(EpisodeInfo info, CancellationToken cancellationToken)
    {
        var result = new MetadataResult<Episode>();
        var embyId = EmbyIdKeys.GetItemId(info.ProviderIds) ?? EmbyIdKeys.ExtractItemIdFromPath(info.Path);
        if (string.IsNullOrWhiteSpace(embyId))
        {
            return result;
        }

        var profile = EmbyMetadataMapper.ResolveProfileForPath(info.Path, out var isBlocked);
        if (isBlocked)
        {
            return result;
        }

        using var client = CreateClient();
        var item = profile != null
            ? await client.GetItemForProfileAsync(profile, embyId, cancellationToken).ConfigureAwait(false)
            : await client.GetItemAsync(embyId, null, cancellationToken).ConfigureAwait(false);
        if (item == null)
        {
            return result;
        }

        var ep = new Episode
        {
            Name = item.Name,
            OriginalTitle = item.OriginalTitle,
            Overview = item.Overview,
            IndexNumber = item.IndexNumber ?? info.IndexNumber,
            ParentIndexNumber = item.ParentIndexNumber ?? info.ParentIndexNumber,
            PremiereDate = item.PremiereDate,
            ProductionYear = item.ProductionYear,
            CommunityRating = item.CommunityRating,
            OfficialRating = item.OfficialRating,
            RunTimeTicks = item.RunTimeTicks
        };

        EmbyIdKeys.SetEpisodeId(ep, item.Id);
        EmbyMetadataMapper.ApplyCommonMetadata(item, ep, result);

        result.Item = ep;
        result.HasMetadata = true;
        return result;
    }

    public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken cancellationToken) =>
        CreateClient().HttpClient.GetAsync(url, cancellationToken);
}

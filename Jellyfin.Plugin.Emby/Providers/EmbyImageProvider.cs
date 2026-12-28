using System.Net;
using System.Net.Http.Headers;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Providers;

public class EmbyImageProvider : IRemoteImageProvider, IHasOrder
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;

    public EmbyImageProvider(
        IHttpClientFactory httpClientFactory,
        ILoggerFactory loggerFactory)
    {
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
    }

    public string Name => "Emby";
    public int Order => 2;

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    private EmbyApiClient CreateClient() =>
        new(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());

    public bool Supports(BaseItem item)
    {
        if (item is not (Movie or Series or Season or Episode))
        {
            return false;
        }

        return EmbyIdKeys.GetItemId(item.ProviderIds) != null ||
               EmbyIdKeys.ExtractItemIdFromPath(item.Path) != null ||
               EmbyIdKeys.ExtractSeriesIdFromPath(item.Path) != null;
    }

    public IEnumerable<ImageType> GetSupportedImages(BaseItem item)
    {
        return item switch
        {
            Movie or Series => new[] { ImageType.Primary, ImageType.Backdrop },
            Season or Episode => new[] { ImageType.Primary },
            _ => Array.Empty<ImageType>()
        };
    }

    public async Task<IEnumerable<RemoteImageInfo>> GetImages(BaseItem item, CancellationToken cancellationToken)
    {
        var list = new List<RemoteImageInfo>();
        if (!Config.FetchArtworkFromEmby)
        {
            return list;
        }

        var embyId = item is Series
            ? EmbyIdKeys.GetItemId(item.ProviderIds) ?? EmbyIdKeys.ExtractSeriesIdFromPath(item.Path)
            : EmbyIdKeys.GetItemId(item.ProviderIds) ?? EmbyIdKeys.ExtractItemIdFromPath(item.Path);

        if (string.IsNullOrWhiteSpace(embyId))
        {
            return list;
        }

        var config = Config;
        var profiles = config.GetEffectiveServerProfiles(includeDisabled: true);
        var normalizedPath = (item.Path ?? string.Empty).Replace('\\', '/');
        var profile = profiles.FirstOrDefault(p =>
            p.LibraryMode != ProfileLibraryMode.Shared &&
            normalizedPath.Contains($"/profiles/{p.GetProfileSlug()}/", StringComparison.OrdinalIgnoreCase))
            ?? (normalizedPath.Contains("/profiles/", StringComparison.OrdinalIgnoreCase)
                ? null
                : (profiles.FirstOrDefault(p => p.Enabled) ?? profiles.FirstOrDefault()));
        if ((profile == null && normalizedPath.Contains("/profiles/", StringComparison.OrdinalIgnoreCase)) ||
            (profile != null && !profile.Enabled))
        {
            return list;
        }

        using var client = CreateClient();
        if (profile != null && profile.GetEffectiveServerType() == RemoteServerType.Silo)
        {
            var now = DateTimeOffset.UtcNow;
            var siloItem = await client.GetItemForProfileAsync(profile, embyId, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(siloItem?.RemotePrimaryImageUrl) &&
                !EmbyStreamHealthService.IsSignedUrlExpired(siloItem.RemotePrimaryImageUrl, now) &&
                await IsImageReachableAsync(_httpClientFactory.CreateClient("Emby"), siloItem.RemotePrimaryImageUrl, cancellationToken).ConfigureAwait(false))
            {
                list.Add(new RemoteImageInfo
                {
                    ProviderName = Name,
                    Type = ImageType.Primary,
                    Url = siloItem.RemotePrimaryImageUrl
                });
            }

            if (item is Movie or Series &&
                !string.IsNullOrWhiteSpace(siloItem?.RemoteBackdropImageUrl) &&
                !EmbyStreamHealthService.IsSignedUrlExpired(siloItem.RemoteBackdropImageUrl, now) &&
                await IsImageReachableAsync(_httpClientFactory.CreateClient("Emby"), siloItem.RemoteBackdropImageUrl, cancellationToken).ConfigureAwait(false))
            {
                list.Add(new RemoteImageInfo
                {
                    ProviderName = Name,
                    Type = ImageType.Backdrop,
                    Url = siloItem.RemoteBackdropImageUrl
                });
            }

            return list;
        }

        var (baseUrl, token, _, _) = profile != null
            ? await client.EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false)
            : await client.EnsureAuthenticatedAsync(null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
        {
            return list;
        }

        // Synthetic ids (e.g. "episode-tvdb-…") have no image endpoint on the remote server: avoid 404 warnings.
        if (embyId.StartsWith("episode-", StringComparison.OrdinalIgnoreCase) || embyId.Contains("-tvdb-", StringComparison.OrdinalIgnoreCase))
        {
            return list;
        }

        var srvType = profile?.GetEffectiveServerType();
        var httpClient = _httpClientFactory.CreateClient("Emby");
        var primaryUrl = client.GetPrimaryImageUrl(baseUrl, embyId, token, serverType: srvType);
        if (await IsImageReachableAsync(httpClient, primaryUrl, cancellationToken).ConfigureAwait(false))
        {
            list.Add(new RemoteImageInfo
            {
                ProviderName = Name,
                Type = ImageType.Primary,
                Url = primaryUrl
            });
        }

        if (item is Movie or Series)
        {
            var backdropUrl = client.GetBackdropImageUrl(baseUrl, embyId, token, serverType: srvType);
            if (await IsImageReachableAsync(httpClient, backdropUrl, cancellationToken).ConfigureAwait(false))
            {
                list.Add(new RemoteImageInfo
                {
                    ProviderName = Name,
                    Type = ImageType.Backdrop,
                    Url = backdropUrl
                });
            }
        }

        return list;
    }

    internal static async Task<bool> IsImageReachableAsync(HttpClient httpClient, string url, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var headRequest = new HttpRequestMessage(HttpMethod.Head, url);
            using var headResponse = await httpClient.SendAsync(headRequest, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            if (headResponse.IsSuccessStatusCode)
            {
                return true;
            }

            if (headResponse.StatusCode is not (HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented))
            {
                return false;
            }

            using var getRequest = new HttpRequestMessage(HttpMethod.Get, url);
            getRequest.Headers.Range = new RangeHeaderValue(0, 0);
            using var getResponse = await httpClient.SendAsync(getRequest, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            return getResponse.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken cancellationToken) =>
        _httpClientFactory.CreateClient("Emby").GetAsync(url, cancellationToken);
}

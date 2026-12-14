using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Jellyfin.Plugin.Emby.Virtual;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Channels;

/// <summary>
/// Native Jellyfin Channel for on-demand browsing of the federated Emby server
/// (Latest Movies, Latest Series, Continue Watching, Recommendations) without .strm files.
/// </summary>
public class EmbyChannel : IChannel, ISupportsLatestMedia, IRequiresMediaInfoCallback, IHasCacheKey
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly EmbyVirtualStore _store;
    private readonly ILogger<EmbyChannel> _logger;
    private readonly ILoggerFactory _loggerFactory;

    public EmbyChannel(
        IHttpClientFactory httpClientFactory,
        EmbyVirtualStore store,
        ILogger<EmbyChannel> logger,
        ILoggerFactory loggerFactory)
    {
        _httpClientFactory = httpClientFactory;
        _store = store;
        _logger = logger;
        _loggerFactory = loggerFactory;
    }

    public string Name => "Media Federation";
    public string Description => "On-demand Movies & TV Series streamed directly from the federated Emby server.";
    public string DataVersion => "1.0.0";
    public string HomePageUrl => Config.EmbyServerUrl ?? string.Empty;
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    private EmbyApiClient CreateClient() =>
        new(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());

    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        ContentTypes = new List<ChannelMediaContentType> { ChannelMediaContentType.Movie, ChannelMediaContentType.Episode },
        MediaTypes = new List<ChannelMediaType> { ChannelMediaType.Video },
        SupportsContentDownloading = false,
        SupportsSortOrderToggle = true,
        MaxPageSize = 50
    };

    public bool IsEnabledFor(string userId) => Config.EnableStreamingChannel;

    public string GetCacheKey(string? userId) => $"{DataVersion}_{PluginConfiguration.NormalizeId(userId)}_{DateTime.UtcNow:yyyyMMddHHmm}";

    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        var config = Config;
        if (!config.EnableStreamingChannel)
        {
            return new ChannelItemResult();
        }

        var userId = query.UserId.Equals(Guid.Empty) ? null : query.UserId.ToString("N");
        if (string.IsNullOrWhiteSpace(query.FolderId))
        {
            var roots = new List<ChannelItemInfo>
            {
                Folder("cat_latest_movies", "🎬 Neueste Filme (Emby)", "Latest movies on the federated Emby server"),
                Folder("cat_latest_series", "📺 Neueste Serien (Emby)", "Latest TV series on the federated Emby server"),
                Folder("cat_continue", "▶️ Weiteransehen (Emby)", "Resume partially watched movies & episodes on Emby"),
                Folder("cat_top_movies", "⭐ Top Bewertete Filme (Emby)", "Highest-rated movies on Emby"),
                Folder("cat_top_series", "⭐ Top Bewertete Serien (Emby)", "Highest-rated TV series on Emby")
            };
            return new ChannelItemResult { Items = roots, TotalRecordCount = roots.Count };
        }

        using var client = CreateClient();
        var (baseUrl, token, _, _) = await client.EnsureAuthenticatedAsync(userId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
        {
            return new ChannelItemResult();
        }

        var limit = query.Limit ?? 40;
        if (query.FolderId.StartsWith("series_", StringComparison.Ordinal))
        {
            var seriesId = query.FolderId["series_".Length..];
            var episodes = await client.GetItemsAsync("Episode", parentId: seriesId, limit: 200, sortBy: "ParentIndexNumber,IndexNumber", sortOrder: "Ascending", jellyfinUserOrId: userId, cancellationToken: cancellationToken).ConfigureAwait(false);
            var epItems = episodes.Select(e => MapToChannelMedia(client, baseUrl, token, e)).ToList();
            return new ChannelItemResult { Items = epItems, TotalRecordCount = epItems.Count };
        }

        List<EmbyItemDto> fetched = query.FolderId switch
        {
            "cat_latest_movies" => await client.GetItemsAsync("Movie", limit: limit, sortBy: "DateCreated", sortOrder: "Descending", jellyfinUserOrId: userId, cancellationToken: cancellationToken).ConfigureAwait(false),
            "cat_latest_series" => await client.GetItemsAsync("Series", limit: limit, sortBy: "DateCreated", sortOrder: "Descending", jellyfinUserOrId: userId, cancellationToken: cancellationToken).ConfigureAwait(false),
            "cat_continue" => await client.GetItemsAsync("Movie,Episode", limit: limit, sortBy: "DatePlayed", sortOrder: "Descending", filters: "IsResumable", jellyfinUserOrId: userId, cancellationToken: cancellationToken).ConfigureAwait(false),
            "cat_top_movies" => await client.GetItemsAsync("Movie", limit: limit, sortBy: "CommunityRating", sortOrder: "Descending", jellyfinUserOrId: userId, cancellationToken: cancellationToken).ConfigureAwait(false),
            "cat_top_series" => await client.GetItemsAsync("Series", limit: limit, sortBy: "CommunityRating", sortOrder: "Descending", jellyfinUserOrId: userId, cancellationToken: cancellationToken).ConfigureAwait(false),
            _ => new List<EmbyItemDto>()
        };

        var mapped = fetched.Select(item =>
            string.Equals(item.Type, "Series", StringComparison.OrdinalIgnoreCase)
                ? MapToChannelFolder(client, baseUrl, token, item)
                : MapToChannelMedia(client, baseUrl, token, item)).ToList();

        return new ChannelItemResult { Items = mapped, TotalRecordCount = mapped.Count };
    }

    public async Task<IEnumerable<ChannelItemInfo>> GetLatestMedia(ChannelLatestMediaSearch request, CancellationToken cancellationToken)
    {
        if (!Config.EnableStreamingChannel)
        {
            return Array.Empty<ChannelItemInfo>();
        }

        using var client = CreateClient();
        var userId = string.IsNullOrWhiteSpace(request.UserId) ? null : request.UserId;
        var (baseUrl, token, _, _) = await client.EnsureAuthenticatedAsync(userId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
        {
            return Array.Empty<ChannelItemInfo>();
        }

        var items = await client.GetItemsAsync("Movie,Series", limit: 20, sortBy: "DateCreated", sortOrder: "Descending", jellyfinUserOrId: userId, cancellationToken: cancellationToken).ConfigureAwait(false);
        return items.Select(i => string.Equals(i.Type, "Series", StringComparison.OrdinalIgnoreCase)
            ? MapToChannelFolder(client, baseUrl, token, i)
            : MapToChannelMedia(client, baseUrl, token, i)).ToList();
    }

    public async Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        var embyId = id.StartsWith("emby_", StringComparison.Ordinal) ? id["emby_".Length..] : id;
        using var client = CreateClient();
        var (baseUrl, token, _, _) = await client.EnsureAuthenticatedAsync(null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
        {
            return Array.Empty<MediaSourceInfo>();
        }

        var item = await client.GetItemAsync(embyId, null, cancellationToken).ConfigureAwait(false);
        if (item == null)
        {
            return Array.Empty<MediaSourceInfo>();
        }

        var entry = _store.Register(item);
        return new[] { EmbyVirtualStore.BuildMediaSource(item, baseUrl, token, Config, entry.VirtualId) };
    }

    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
    {
        var res = type switch { ImageType.Backdrop => "movies_backdrop.png", _ => "movies_poster.png" };
        var asm = typeof(EmbyChannel).Assembly;
        var fullRes = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(res, StringComparison.OrdinalIgnoreCase));
        var stream = fullRes != null ? asm.GetManifestResourceStream(fullRes) : null;
        return Task.FromResult(stream != null ? new DynamicImageResponse { HasImage = true, Stream = stream, Format = ImageFormat.Png } : new DynamicImageResponse { HasImage = false });
    }

    public IEnumerable<ImageType> GetSupportedChannelImages() => new[] { ImageType.Primary, ImageType.Backdrop };

    private static ChannelItemInfo Folder(string id, string name, string overview) => new()
    {
        Id = id,
        Name = name,
        Overview = overview,
        Type = ChannelItemType.Folder,
        FolderType = ChannelFolderType.Container
    };

    private ChannelItemInfo MapToChannelFolder(EmbyApiClient client, string baseUrl, string token, EmbyItemDto item)
    {
        _store.Register(item, EmbyVirtualKind.Series);
        return new ChannelItemInfo
        {
            Id = $"series_{item.Id}",
            Name = item.Name,
            Overview = item.Overview,
            Type = ChannelItemType.Folder,
            FolderType = ChannelFolderType.Container,
            ProductionYear = item.ProductionYear,
            CommunityRating = item.CommunityRating,
            ImageUrl = client.GetPrimaryImageUrl(baseUrl, item.Id, token)
        };
    }

    private ChannelItemInfo MapToChannelMedia(EmbyApiClient client, string baseUrl, string token, EmbyItemDto item)
    {
        _store.Register(item);
        var isEp = string.Equals(item.Type, "Episode", StringComparison.OrdinalIgnoreCase);
        return new ChannelItemInfo
        {
            Id = $"emby_{item.Id}",
            Name = isEp && !string.IsNullOrWhiteSpace(item.SeriesName) ? $"{item.SeriesName} — S{item.ParentIndexNumber:D2}E{item.IndexNumber:D2} {item.Name}" : item.Name,
            SeriesName = item.SeriesName,
            Overview = item.Overview,
            Type = ChannelItemType.Media,
            ContentType = isEp ? ChannelMediaContentType.Episode : ChannelMediaContentType.Movie,
            MediaType = ChannelMediaType.Video,
            IndexNumber = item.IndexNumber,
            ParentIndexNumber = item.ParentIndexNumber,
            ProductionYear = item.ProductionYear,
            PremiereDate = item.PremiereDate,
            CommunityRating = item.CommunityRating,
            RunTimeTicks = item.RunTimeTicks,
            ImageUrl = client.GetPrimaryImageUrl(baseUrl, item.Id, token)
        };
    }
}

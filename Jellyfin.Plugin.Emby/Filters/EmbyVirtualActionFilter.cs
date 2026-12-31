using System.Security.Claims;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Jellyfin.Plugin.Emby.Providers;
using Jellyfin.Plugin.Emby.Virtual;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Search;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Filters;

/// <summary>
/// Server-side MVC action filter that surfaces virtual Emby Movies &amp; Series seamlessly in
/// global search (/Search/Hints, /Items), item details (/Items/{id}), series/episodes (/Shows/{id}/*),
/// artwork (/Items/{id}/Images/*), PlaybackInfo, and playhead/favorite sync across Web, TV, and Mobile.
/// </summary>
public sealed class EmbyVirtualActionFilter : IAsyncActionFilter
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly EmbyVirtualStore _store;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<EmbyVirtualActionFilter> _logger;

    public EmbyVirtualActionFilter(
        IHttpClientFactory httpClientFactory,
        ILibraryManager libraryManager,
        EmbyVirtualStore store,
        ILoggerFactory loggerFactory,
        ILogger<EmbyVirtualActionFilter> logger)
    {
        _httpClientFactory = httpClientFactory;
        _libraryManager = libraryManager;
        _store = store;
        _loggerFactory = loggerFactory;
        _logger = logger;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    private EmbyApiClient CreateClient() =>
        new(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var config = Config;
        var path = context.HttpContext.Request.Path.Value ?? string.Empty;
        var isPlaybackInfo = path.EndsWith("/PlaybackInfo", StringComparison.OrdinalIgnoreCase);
        if (!config.EnableVirtualMode)
        {
            var executed = await next().ConfigureAwait(false);
            if (isPlaybackInfo && executed.Result is ObjectResult { Value: PlaybackInfoResponse pbResp })
            {
                DeduplicateEmbyMediaSources(pbResp);
            }
            return;
        }

        var method = context.HttpContext.Request.Method;
        var userId = context.HttpContext.User.FindFirstValue("Jellyfin-UserId");

        // 1. Intercept direct virtual item lookups, hierarchy, images, playback, and progress
        if (TryExtractGuid(context, out var targetId) && _store.TryGet(targetId, out var entry))
        {
            if (path.Contains("/Images/", StringComparison.OrdinalIgnoreCase))
            {
                using var client = CreateClient();
                var (baseUrl, token, _, _) = await client.EnsureAuthenticatedAsync(userId, context.HttpContext.RequestAborted).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(baseUrl))
                {
                    var imgUrl = path.Contains("Backdrop", StringComparison.OrdinalIgnoreCase)
                        ? client.GetBackdropImageUrl(baseUrl, entry.EmbyId, token)
                        : client.GetPrimaryImageUrl(baseUrl, entry.EmbyId, token);
                    context.Result = new RedirectResult(imgUrl, permanent: false);
                    return;
                }
            }

            if (path.EndsWith("/PlaybackInfo", StringComparison.OrdinalIgnoreCase))
            {
                using var client = CreateClient();
                var (baseUrl, token, _, _) = await client.EnsureAuthenticatedAsync(userId, context.HttpContext.RequestAborted).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(baseUrl) && !string.IsNullOrWhiteSpace(token))
                {
                    var fullItem = await client.GetItemAsync(entry.EmbyId, userId, context.HttpContext.RequestAborted).ConfigureAwait(false) ?? entry.Item;
                    var source = EmbyVirtualStore.BuildMediaSource(fullItem, baseUrl, token, config, entry.VirtualId);
                    context.Result = new OkObjectResult(new PlaybackInfoResponse
                    {
                        MediaSources = new List<MediaSourceInfo> { source },
                        PlaySessionId = Guid.NewGuid().ToString("N")
                    });
                    return;
                }
            }

            if (path.EndsWith("/Seasons", StringComparison.OrdinalIgnoreCase) && entry.Kind == EmbyVirtualKind.Series)
            {
                using var client = CreateClient();
                var seasons = await client.GetItemsAsync("Season", parentId: entry.EmbyId, limit: 100, sortBy: "IndexNumber", sortOrder: "Ascending", jellyfinUserOrId: userId, cancellationToken: context.HttpContext.RequestAborted).ConfigureAwait(false);
                var dtos = seasons.Select(s => _store.ToBaseItemDto(_store.Register(s, EmbyVirtualKind.Season, entry.EmbyId), config, config.EmbyServerId)).ToArray();
                context.Result = new OkObjectResult(new QueryResult<BaseItemDto>(dtos));
                return;
            }

            if (path.EndsWith("/Episodes", StringComparison.OrdinalIgnoreCase) && entry.Kind is EmbyVirtualKind.Series or EmbyVirtualKind.Season)
            {
                using var client = CreateClient();
                var episodes = await client.GetItemsAsync("Episode", parentId: entry.EmbyId, limit: 500, sortBy: "ParentIndexNumber,IndexNumber", sortOrder: "Ascending", jellyfinUserOrId: userId, cancellationToken: context.HttpContext.RequestAborted).ConfigureAwait(false);
                var dtos = episodes.Select(e => _store.ToBaseItemDto(_store.Register(e, EmbyVirtualKind.Episode, entry.EmbyId), config, config.EmbyServerId)).ToArray();
                context.Result = new OkObjectResult(new QueryResult<BaseItemDto>(dtos));
                return;
            }

            if (path.Contains("/PlayedItems/", StringComparison.OrdinalIgnoreCase))
            {
                var played = HttpMethods.IsPost(method);
                using var client = CreateClient();
                await client.SetPlayedStatusAsync(entry.EmbyId, played, userId, context.HttpContext.RequestAborted).ConfigureAwait(false);
                context.Result = new OkObjectResult(new UserItemDataDto { Played = played, Key = $"emby:{entry.EmbyId}" });
                return;
            }

            if (path.Contains("/FavoriteItems/", StringComparison.OrdinalIgnoreCase))
            {
                var fav = HttpMethods.IsPost(method);
                using var client = CreateClient();
                await client.SetFavoriteStatusAsync(entry.EmbyId, fav, userId, context.HttpContext.RequestAborted).ConfigureAwait(false);
                context.Result = new OkObjectResult(new UserItemDataDto { IsFavorite = fav, Key = $"emby:{entry.EmbyId}" });
                return;
            }

            if (HttpMethods.IsGet(method) && path.Contains("/Items/", StringComparison.OrdinalIgnoreCase) && !path.Contains("/Similar", StringComparison.OrdinalIgnoreCase))
            {
                using var client = CreateClient();
                var fullItem = await client.GetItemAsync(entry.EmbyId, userId, context.HttpContext.RequestAborted).ConfigureAwait(false) ?? entry.Item;
                var refreshed = _store.Register(fullItem, entry.Kind, entry.ParentEmbyId);
                context.Result = new OkObjectResult(_store.ToBaseItemDto(refreshed, config, config.EmbyServerId));
                return;
            }
        }

        // 2. Intercept global search (/Search/Hints or /Items?searchTerm=...) in parallel
        var searchTerm = context.HttpContext.Request.Query["searchTerm"].FirstOrDefault();
        var isSearchRequest = config.EnableVirtualGlobalSearch &&
                              HttpMethods.IsGet(method) &&
                              !string.IsNullOrWhiteSpace(searchTerm) &&
                              searchTerm.Length >= 2 &&
                              (path.EndsWith("/Search/Hints", StringComparison.OrdinalIgnoreCase) ||
                               path.EndsWith("/Items", StringComparison.OrdinalIgnoreCase));

        Task<List<EmbyItemDto>>? embySearchTask = null;
        if (isSearchRequest && !IsYouTubeExplicitQuery(searchTerm!))
        {
            embySearchTask = SearchEmbyWithTimeoutAsync(searchTerm!, userId, config, context.HttpContext.RequestAborted);
        }

        var actionExecuted = await next().ConfigureAwait(false);

        if (isPlaybackInfo && actionExecuted.Result is ObjectResult { Value: PlaybackInfoResponse virtualPbResp })
        {
            DeduplicateEmbyMediaSources(virtualPbResp);
        }

        if (embySearchTask == null || actionExecuted.Result is not ObjectResult objResult)
        {
            return;
        }

        var embyHits = await embySearchTask.ConfigureAwait(false);
        if (embyHits.Count == 0)
        {
            return;
        }

        if (objResult.Value is SearchHintResult hintResult)
        {
            var existingNames = hintResult.SearchHints.Select(h => h.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = new List<SearchHint>();
            foreach (var item in embyHits)
            {
                if (existingNames.Contains(item.Name) && HasLocalMatch(item))
                {
                    continue;
                }

                var entryHit = _store.Register(item);
                added.Add(new SearchHint
                {
                    Id = entryHit.VirtualId,
                    Name = item.Name,
                    ProductionYear = item.ProductionYear,
                    Type = entryHit.Kind == EmbyVirtualKind.Series ? BaseItemKind.Series : BaseItemKind.Movie,
                    MediaType = MediaType.Video,
                    IsFolder = entryHit.Kind == EmbyVirtualKind.Series,
                    RunTimeTicks = item.RunTimeTicks,
                    PrimaryImageTag = "emby-v1",
                    ChannelName = "Emby"
                });
            }

            if (added.Count > 0)
            {
                objResult.Value = new SearchHintResult(
                    hintResult.SearchHints.Concat(added).ToList(),
                    hintResult.TotalRecordCount + added.Count);
            }
        }
        else if (objResult.Value is QueryResult<BaseItemDto> queryResult)
        {
            var existingNames = queryResult.Items.Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = new List<BaseItemDto>();
            foreach (var item in embyHits)
            {
                if (existingNames.Contains(item.Name) && HasLocalMatch(item))
                {
                    continue;
                }

                var entryHit = _store.Register(item);
                added.Add(_store.ToBaseItemDto(entryHit, config, config.EmbyServerId));
            }

            if (added.Count > 0)
            {
                queryResult.Items = queryResult.Items.Concat(added).ToArray();
                queryResult.TotalRecordCount += added.Count;
            }
        }
    }

    private async Task<List<EmbyItemDto>> SearchEmbyWithTimeoutAsync(
        string searchTerm,
        string? userId,
        PluginConfiguration config,
        CancellationToken ct)
    {
        var cacheKey = $"{userId ?? "pub"}:{searchTerm.Trim()}";
        if (_store.TryGetSearchCache(cacheKey, out var cached))
        {
            return cached;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Math.Clamp(config.VirtualSearchTimeoutMs, 400, 5000));
            using var client = CreateClient();
            var results = await client.GetItemsAsync(
                "Movie,Series",
                searchTerm: searchTerm.Trim(),
                limit: 15,
                jellyfinUserOrId: userId,
                cancellationToken: cts.Token).ConfigureAwait(false);
            _store.SetSearchCache(cacheKey, results);
            return results;
        }
        catch (OperationCanceledException)
        {
            return new List<EmbyItemDto>();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Emby virtual search failed for {Term}", LogSanitizer.Sanitize(searchTerm));
            return new List<EmbyItemDto>();
        }
    }

    private bool HasLocalMatch(EmbyItemDto item)
    {
        var matches = _libraryManager.GetItemList(new InternalItemsQuery
        {
            Name = item.Name,
            IncludeItemTypes = new[] { EmbyVirtualStore.MapKind(item.Type) == EmbyVirtualKind.Series ? BaseItemKind.Series : BaseItemKind.Movie },
            Limit = 1
        });
        return matches.Count > 0;
    }

    private static bool IsYouTubeExplicitQuery(string term) =>
        term.Contains("youtube", StringComparison.OrdinalIgnoreCase) ||
        System.Text.RegularExpressions.Regex.IsMatch(term, @"\byt\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    internal static void DeduplicateEmbyMediaSources(PlaybackInfoResponse response)
    {
        if (response.MediaSources == null || response.MediaSources.Count < 2)
        {
            return;
        }

        var hasDynamicEmby = response.MediaSources.Any(s => EmbyMediaSourceProvider.IsDynamicEmbySourceId(s.Id));
        if (!hasDynamicEmby)
        {
            return;
        }

        var filtered = response.MediaSources
            .Where(s =>
                EmbyMediaSourceProvider.IsDynamicEmbySourceId(s.Id) ||
                !(s.Size is > 0 and <= 2048 &&
                  !string.IsNullOrWhiteSpace(s.Path) &&
                  s.Path.Contains("/api/embyPlugin/stream/", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (filtered.Count > 0 && filtered.Count < response.MediaSources.Count)
        {
            response.MediaSources = filtered;
        }
    }

    private static bool TryExtractGuid(ActionExecutingContext context, out Guid guid)
    {
        foreach (var key in new[] { "itemId", "seriesId", "id" })
        {
            if (context.ActionArguments.TryGetValue(key, out var val) && val is Guid g && g != Guid.Empty)
            {
                guid = g;
                return true;
            }

            if (context.RouteData.Values.TryGetValue(key, out var rv) && rv is string s && Guid.TryParse(s, out var parsed))
            {
                guid = parsed;
                return true;
            }
        }

        guid = Guid.Empty;
        return false;
    }
}

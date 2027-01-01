using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Providers;

/// <summary>
/// Persists Emby MediaStreams (Video Width/Height, Audio, Subtitle) into Jellyfin's MediaSourceManager
/// during metadata refreshes and library syncs so /Items?Fields=MediaSources exposes full stream info
/// for .strm items (required by Seerr/Jellyseerr and clients without FFmpeg probing).
/// </summary>
public class EmbyMediaStreamPersistence : ICustomMetadataProvider<Movie>, ICustomMetadataProvider<Episode>, IHasOrder
{
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly IMediaStreamRepository _mediaStreamRepository;
    private readonly EmbyMediaSourceProvider _mediaSourceProvider;
    private readonly ILogger<EmbyMediaStreamPersistence> _logger;

    public EmbyMediaStreamPersistence(
        IMediaSourceManager mediaSourceManager,
        IMediaStreamRepository mediaStreamRepository,
        EmbyMediaSourceProvider mediaSourceProvider,
        ILogger<EmbyMediaStreamPersistence> logger)
    {
        _mediaSourceManager = mediaSourceManager;
        _mediaStreamRepository = mediaStreamRepository;
        _mediaSourceProvider = mediaSourceProvider;
        _logger = logger;
    }

    public string Name => "Emby Stream Metadata";

    /// <summary>
    /// Run after Jellyfin's built-in FFProbeProvider so unprobed .strm items receive Emby streams.
    /// </summary>
    public int Order => 100;

    public Task<ItemUpdateType> FetchAsync(Movie item, MetadataRefreshOptions options, CancellationToken cancellationToken) =>
        EnsurePersistedStreamsAsync(item, cancellationToken);

    public Task<ItemUpdateType> FetchAsync(Episode item, MetadataRefreshOptions options, CancellationToken cancellationToken) =>
        EnsurePersistedStreamsAsync(item, cancellationToken);

    public async Task<ItemUpdateType> EnsurePersistedStreamsAsync(BaseItem item, CancellationToken cancellationToken)
    {
        var embyId = EmbyIdKeys.GetItemId(item.ProviderIds) ?? EmbyIdKeys.ExtractItemIdFromPath(item.Path);
        if (string.IsNullOrWhiteSpace(embyId))
        {
            return ItemUpdateType.None;
        }

        var existing = _mediaSourceManager.GetMediaStreams(item.Id);
        if (existing.Any(s => s.Type == MediaStreamType.Video && (s.Width ?? 0) > 0))
        {
            return ItemUpdateType.None;
        }

        var sources = await _mediaSourceProvider.GetMediaSources(item, cancellationToken).ConfigureAwait(false);
        var primary = sources.FirstOrDefault();
        if (primary?.MediaStreams == null || primary.MediaStreams.Count == 0)
        {
            return ItemUpdateType.None;
        }

        _mediaStreamRepository.SaveMediaStreams(item.Id, NormalizeUniqueStreamIndices(primary.MediaStreams), cancellationToken);
        return ItemUpdateType.MetadataImport;
    }

    internal static List<MediaStream> NormalizeUniqueStreamIndices(IEnumerable<MediaStream> streams)
    {
        var used = new HashSet<int>();
        var result = new List<MediaStream>();
        foreach (var stream in streams)
        {
            var idx = stream.Index >= 0 ? stream.Index : 0;
            while (!used.Add(idx))
            {
                idx++;
            }

            stream.Index = idx;
            result.Add(stream);
        }

        return result;
    }

    public static async Task<int> BackfillMissingStreamsAsync(
        ILibraryManager libraryManager,
        IMediaSourceManager mediaSourceManager,
        IMediaStreamRepository mediaStreamRepository,
        EmbyMediaSourceProvider provider,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var items = Jellyfin.Plugin.Emby.Services.EmbyLibraryQueryHelper.GetItemsPaged(
            libraryManager,
            new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
                IsVirtualItem = false,
                Recursive = true
            });

        // Bound backfill per sync run so library syncs never stall for 30+ minutes on large remote libraries
        const int maxPerRun = 60;
        var deadline = DateTime.UtcNow.AddSeconds(45);
        var candidates = new List<BaseItem>(maxPerRun);
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (candidates.Count >= maxPerRun)
            {
                break;
            }

            var embyId = EmbyIdKeys.GetItemId(item.ProviderIds) ?? EmbyIdKeys.ExtractItemIdFromPath(item.Path);
            if (string.IsNullOrWhiteSpace(embyId))
            {
                continue;
            }

            var existing = mediaSourceManager.GetMediaStreams(item.Id);
            if (existing.Any(s => s.Type == MediaStreamType.Video && (s.Width ?? 0) > 0))
            {
                continue;
            }

            candidates.Add(item);
        }

        var updated = 0;
        using var gate = new SemaphoreSlim(6, 6);
        var tasks = candidates.Select(async item =>
        {
            if (DateTime.UtcNow >= deadline)
            {
                return;
            }

            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (DateTime.UtcNow >= deadline)
                {
                    return;
                }

                var sources = await provider.GetMediaSources(item, cancellationToken).ConfigureAwait(false);
                var primary = sources.FirstOrDefault();
                if (primary?.MediaStreams == null || primary.MediaStreams.Count == 0)
                {
                    return;
                }

                mediaStreamRepository.SaveMediaStreams(item.Id, NormalizeUniqueStreamIndices(primary.MediaStreams), cancellationToken);
                Interlocked.Increment(ref updated);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Skipping stream backfill for item {ItemId} due to transient error", item.Id);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);

        if (updated > 0)
        {
            logger.LogInformation("Media Federation: Persisted MediaStreams for {Count} federated .strm items (batch cap {Cap}).", updated, maxPerRun);
        }

        return updated;
    }
}

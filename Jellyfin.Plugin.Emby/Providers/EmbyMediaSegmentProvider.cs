using System.Xml.Linq;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Jellyfin.Plugin.Emby.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Providers;

public class EmbyMediaSegmentProvider : IMediaSegmentProvider
{
    private readonly ILibraryManager _libraryManager;
    private readonly IChapterRepository _chapterRepository;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<EmbyMediaSegmentProvider> _logger;
    private readonly EmbyMultiServerCoordinator? _coordinator;

    public EmbyMediaSegmentProvider(
        ILibraryManager libraryManager,
        IChapterRepository chapterRepository,
        IHttpClientFactory httpClientFactory,
        ILoggerFactory loggerFactory,
        ILogger<EmbyMediaSegmentProvider> logger,
        EmbyMultiServerCoordinator? coordinator = null)
    {
        _libraryManager = libraryManager;
        _chapterRepository = chapterRepository;
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
        _logger = logger;
        _coordinator = coordinator;
    }

    public string Name => "Emby Federation (Chapters & Intro/Outro Markers)";

    public ValueTask<bool> Supports(BaseItem item)
    {
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!cfg.EnableMediaSegments || (item is not Episode && item is not Movie))
        {
            return ValueTask.FromResult(false);
        }

        var embyId = EmbyIdKeys.GetItemId(item.ProviderIds) ?? EmbyIdKeys.ExtractItemIdFromPath(item.Path);
        return ValueTask.FromResult(!string.IsNullOrWhiteSpace(embyId));
    }

    public Task CleanupExtractedData(Guid itemId, CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task<IReadOnlyList<MediaSegmentDto>> GetMediaSegments(
        MediaSegmentGenerationRequest request,
        CancellationToken cancellationToken)
    {
        var item = _libraryManager.GetItemById(request.ItemId);
        if (item == null || (item is not Episode && item is not Movie))
        {
            return Array.Empty<MediaSegmentDto>();
        }

        var embyId = EmbyIdKeys.GetItemId(item.ProviderIds) ?? EmbyIdKeys.ExtractItemIdFromPath(item.Path);
        if (string.IsNullOrWhiteSpace(embyId))
        {
            return Array.Empty<MediaSegmentDto>();
        }

        var segments = new List<MediaSegmentDto>();
        try
        {
            using var client = new EmbyApiClient(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());
            var shortcutPath = (item as Video)?.ShortcutPath;
            var profile = _coordinator?.ResolveProfileForItem(item.Path, shortcutPath: shortcutPath);
            if (profile != null && !profile.Enabled)
            {
                return Array.Empty<MediaSegmentDto>();
            }

            var embyItem = profile != null
                ? await client.GetItemForProfileAsync(profile, embyId, cancellationToken).ConfigureAwait(false)
                : await client.GetItemAsync(embyId, null, cancellationToken).ConfigureAwait(false);
            if (embyItem?.Chapters != null && embyItem.Chapters.Count > 0)
            {
                segments.AddRange(MapEmbyChaptersToSegments(request.ItemId, embyItem.Chapters, embyItem.RunTimeTicks ?? item.RunTimeTicks));

                var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
                if (cfg.EnableTimelineChapters &&
                    !string.IsNullOrWhiteSpace(item.Path) &&
                    item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
                {
                    var existing = _chapterRepository.GetChapters(item.Id);
                    if (existing == null || existing.Count == 0)
                    {
                        var chapters = Common.EmbyNfoFormatter.DeduplicateChapters(embyItem.Chapters).Select(c => new ChapterInfo
                        {
                            StartPositionTicks = c.StartPositionTicks,
                            Name = string.IsNullOrWhiteSpace(c.Name) ? (c.MarkerType ?? "Chapter") : c.Name.Trim()
                        }).ToList();
                        _chapterRepository.SaveChapters(item.Id, chapters);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not fetch Emby chapters for segment mapping ({EmbyId})", embyId);
        }

        if (segments.Count == 0 && !string.IsNullOrWhiteSpace(item.Path))
        {
            TryReadNfoSegments(request.ItemId, item.Path, segments);
        }

        return segments;
    }

    public static List<MediaSegmentDto> MapEmbyChaptersToSegments(
        Guid itemId,
        IReadOnlyList<EmbyChapterDto> chapters,
        long? totalRunTimeTicks)
    {
        var result = new List<MediaSegmentDto>();
        var ordered = chapters.OrderBy(c => c.StartPositionTicks).ToList();
        long? introStart = null;

        for (var i = 0; i < ordered.Count; i++)
        {
            var c = ordered[i];
            var marker = (c.MarkerType ?? string.Empty).Trim();
            var name = (c.Name ?? string.Empty).Trim();
            var nextTick = i + 1 < ordered.Count
                ? ordered[i + 1].StartPositionTicks
                : (totalRunTimeTicks ?? c.StartPositionTicks + TimeSpan.FromSeconds(90).Ticks);

            if (marker.Equals("IntroStart", StringComparison.OrdinalIgnoreCase) ||
                (string.IsNullOrWhiteSpace(marker) && (name.Equals("Intro", StringComparison.OrdinalIgnoreCase) || name.Equals("Opening", StringComparison.OrdinalIgnoreCase))))
            {
                if (c.EndPositionTicks.HasValue && c.EndPositionTicks.Value > c.StartPositionTicks)
                {
                    result.Add(new MediaSegmentDto { ItemId = itemId, Type = MediaSegmentType.Intro, StartTicks = c.StartPositionTicks, EndTicks = c.EndPositionTicks.Value });
                    introStart = null;
                }
                else
                {
                    introStart = c.StartPositionTicks;
                    if (string.IsNullOrWhiteSpace(marker) && nextTick > c.StartPositionTicks)
                    {
                        result.Add(new MediaSegmentDto { ItemId = itemId, Type = MediaSegmentType.Intro, StartTicks = c.StartPositionTicks, EndTicks = nextTick });
                        introStart = null;
                    }
                }
            }
            else if (marker.Equals("IntroEnd", StringComparison.OrdinalIgnoreCase) && introStart.HasValue && c.StartPositionTicks > introStart.Value)
            {
                result.Add(new MediaSegmentDto { ItemId = itemId, Type = MediaSegmentType.Intro, StartTicks = introStart.Value, EndTicks = c.StartPositionTicks });
                introStart = null;
            }
            else if (marker.Equals("OutroStart", StringComparison.OrdinalIgnoreCase) ||
                     marker.Equals("CreditsStart", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Credits", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("Outro", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("Ending", StringComparison.OrdinalIgnoreCase))
            {
                var outroEnd = c.EndPositionTicks.HasValue && c.EndPositionTicks.Value > c.StartPositionTicks
                    ? c.EndPositionTicks.Value
                    : (totalRunTimeTicks ?? c.StartPositionTicks + TimeSpan.FromSeconds(120).Ticks);
                if (outroEnd > c.StartPositionTicks)
                {
                    result.Add(new MediaSegmentDto { ItemId = itemId, Type = MediaSegmentType.Outro, StartTicks = c.StartPositionTicks, EndTicks = outroEnd });
                }
            }
            else if (marker.Equals("Recap", StringComparison.OrdinalIgnoreCase) || name.Equals("Recap", StringComparison.OrdinalIgnoreCase))
            {
                if (nextTick > c.StartPositionTicks)
                {
                    result.Add(new MediaSegmentDto { ItemId = itemId, Type = MediaSegmentType.Recap, StartTicks = c.StartPositionTicks, EndTicks = nextTick });
                }
            }
        }

        return result;
    }

    private static void TryReadNfoSegments(Guid itemId, string mediaPath, List<MediaSegmentDto> segments)
    {
        var nfoPath = Path.ChangeExtension(mediaPath, ".nfo");
        if (!File.Exists(nfoPath))
        {
            return;
        }

        try
        {
            var doc = XDocument.Load(nfoPath);
            TryAddNfoSegment(doc, "intro", itemId, MediaSegmentType.Intro, segments);
            TryAddNfoSegment(doc, "outro", itemId, MediaSegmentType.Outro, segments);
        }
        catch
        {
            // Ignore malformed NFOs
        }
    }

    private static void TryAddNfoSegment(XDocument doc, string tag, Guid itemId, MediaSegmentType type, List<MediaSegmentDto> segments)
    {
        var el = doc.Root?.Element(tag);
        if (el == null) return;
        if (double.TryParse(el.Attribute("start")?.Value, System.Globalization.CultureInfo.InvariantCulture, out var startSec) &&
            double.TryParse(el.Attribute("end")?.Value, System.Globalization.CultureInfo.InvariantCulture, out var endSec) &&
            endSec > startSec)
        {
            segments.Add(new MediaSegmentDto
            {
                ItemId = itemId,
                Type = type,
                StartTicks = TimeSpan.FromSeconds(startSec).Ticks,
                EndTicks = TimeSpan.FromSeconds(endSec).Ticks
            });
        }
    }
}

using System.Collections.Concurrent;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Jellyfin.Plugin.Emby.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Providers;

/// <summary>
/// Dynamic MediaSource provider for federated Emby .strm and library items.
/// Supplies pre-populated Video, Audio, and Subtitle MediaStreams directly from the peer Emby API
/// so clients (Web, Android TV, Fire TV, Mobile) start playback immediately with full quality,
/// language, and subtitle track selection without FFmpeg probing delays.
/// </summary>
public class EmbyMediaSourceProvider : IMediaSourceProvider, IHasOrder
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<EmbyMediaSourceProvider> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly EmbyMultiServerCoordinator? _coordinator;
    private readonly IHttpContextAccessor? _httpContextAccessor;

    public int Order => -100;

    private static readonly ConcurrentDictionary<string, (IReadOnlyList<MediaSourceInfo> Sources, DateTime CachedAt)> _sourceCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, DateTime> _negativeCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<IReadOnlyList<MediaSourceInfo>>> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(8);
    internal const string DynamicSourceIdMarker = "_emby_";

    public static string BuildDynamicSourceId(Guid itemId, int sourceIndex) => $"{itemId:N}{DynamicSourceIdMarker}{sourceIndex}";

    public static bool IsDynamicEmbySourceId(string? sourceId) =>
        !string.IsNullOrWhiteSpace(sourceId) && sourceId.Contains(DynamicSourceIdMarker, StringComparison.OrdinalIgnoreCase);

    public EmbyMediaSourceProvider(
        IHttpClientFactory httpClientFactory,
        ILogger<EmbyMediaSourceProvider> logger,
        ILoggerFactory loggerFactory,
        EmbyMultiServerCoordinator? coordinator = null,
        IHttpContextAccessor? httpContextAccessor = null)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _coordinator = coordinator;
        _httpContextAccessor = httpContextAccessor;
    }

    public async Task<IEnumerable<MediaSourceInfo>> GetMediaSources(BaseItem item, CancellationToken cancellationToken)
    {
        if (item is not Movie && item is not Episode)
        {
            return Enumerable.Empty<MediaSourceInfo>();
        }

        var embyId = EmbyIdKeys.GetItemId(item.ProviderIds) ?? EmbyIdKeys.ExtractItemIdFromPath(item.Path);
        if (string.IsNullOrWhiteSpace(embyId))
        {
            return Enumerable.Empty<MediaSourceInfo>();
        }

        var shortcutPath = (item as Video)?.ShortcutPath;
        var profile = _coordinator?.ResolveProfileForItem(item.Path, shortcutPath: shortcutPath);
        if (profile != null && !profile.Enabled)
        {
            return Enumerable.Empty<MediaSourceInfo>();
        }

        if (profile == null &&
            !string.IsNullOrWhiteSpace(item.Path) &&
            item.Path.Replace('\\', '/').Contains("/profiles/", StringComparison.OrdinalIgnoreCase))
        {
            return Enumerable.Empty<MediaSourceInfo>();
        }

        var cacheKey = $"emby_{profile?.Id ?? "default"}_{embyId}";
        if (_sourceCache.TryGetValue(cacheKey, out var cached) && DateTime.UtcNow - cached.CachedAt < CacheTtl)
        {
            var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            return cached.Sources.Select((s, i) => CloneMediaSource(s, BuildDynamicSourceId(item.Id, i), _httpContextAccessor, cfg.PublicServerUrl)).ToList();
        }

        if (_negativeCache.TryGetValue(cacheKey, out var failedAt) && DateTime.UtcNow - failedAt < NegativeCacheTtl)
        {
            return Enumerable.Empty<MediaSourceInfo>();
        }

        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(LookupTimeout);
            var lookupTask = _inFlight.GetOrAdd(cacheKey, _ => FetchMediaSourcesCoreAsync(item, embyId, profile, config, cacheKey));
            var completed = await Task.WhenAny(lookupTask, Task.Delay(Timeout.Infinite, timeoutCts.Token)).ConfigureAwait(false);
            if (completed != lookupTask)
            {
                _negativeCache[cacheKey] = DateTime.UtcNow;
                _logger.LogWarning("EmbyMediaSourceProvider timed out ({Timeout}s) for {ItemId} on {Profile}", LookupTimeout.TotalSeconds, LogSanitizer.Sanitize(embyId), LogSanitizer.Sanitize(profile?.Name ?? "default"));
                return Enumerable.Empty<MediaSourceInfo>();
            }

            var resolved = await lookupTask.ConfigureAwait(false);
            if (resolved.Count == 0)
            {
                _negativeCache[cacheKey] = DateTime.UtcNow;
                return Enumerable.Empty<MediaSourceInfo>();
            }

            _negativeCache.TryRemove(cacheKey, out _);
            return resolved.Select((s, i) => CloneMediaSource(s, BuildDynamicSourceId(item.Id, i), _httpContextAccessor, config.PublicServerUrl)).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _negativeCache[cacheKey] = DateTime.UtcNow;
            _logger.LogWarning(ex, "EmbyMediaSourceProvider failed for {ItemId} on {Profile}", LogSanitizer.Sanitize(embyId), LogSanitizer.Sanitize(profile?.Name ?? "default"));
            return Enumerable.Empty<MediaSourceInfo>();
        }
    }

    private async Task<IReadOnlyList<MediaSourceInfo>> FetchMediaSourcesCoreAsync(
        BaseItem item,
        string embyId,
        EmbyServerProfile? profile,
        PluginConfiguration config,
        string cacheKey)
    {
        try
        {
            using var client = new EmbyApiClient(
                _httpClientFactory.CreateClient("Emby"),
                _loggerFactory.CreateLogger<EmbyApiClient>());
            using var fetchCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var cancellationToken = fetchCts.Token;

            var (baseUrl, token, _, _) = profile != null
                ? await client.EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false)
                : await client.EnsureAuthenticatedAsync(null, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
            {
                return Array.Empty<MediaSourceInfo>();
            }

            var embyItem = profile != null
                ? await client.GetItemForProfileAsync(profile, embyId, cancellationToken).ConfigureAwait(false)
                : await client.GetItemAsync(embyId, null, cancellationToken).ConfigureAwait(false);
            if (embyItem == null)
            {
                return Array.Empty<MediaSourceInfo>();
            }

            var embySources = embyItem.MediaSources != null && embyItem.MediaSources.Count > 0
                ? embyItem.MediaSources
                : new List<EmbyMediaSourceDto>();

            if (embySources.Count == 0)
            {
                embySources.Add(new EmbyMediaSourceDto
                {
                    Id = embyId,
                    Container = "mkv"
                });
            }

            var resultSources = new List<MediaSourceInfo>();
            var sourceIndex = 0;

            foreach (var embySource in embySources)
            {
                var container = !string.IsNullOrWhiteSpace(embySource.Container) ? embySource.Container : "mkv";
                var isSilo = profile?.GetEffectiveServerType() == RemoteServerType.Silo;
                var mediaSourceIdArg = sourceIndex > 0 && !string.IsNullOrWhiteSpace(embySource.Id) ? embySource.Id : null;
                var queryParts = new List<string>();
                if (profile != null && !string.IsNullOrWhiteSpace(profile.Id))
                {
                    queryParts.Add($"profileId={Uri.EscapeDataString(profile.Id)}");
                }
                if (!string.IsNullOrWhiteSpace(mediaSourceIdArg))
                {
                    queryParts.Add($"mediaSourceId={Uri.EscapeDataString(mediaSourceIdArg)}");
                }
                var profileQuery = queryParts.Count > 0 ? $"?{string.Join("&", queryParts)}" : string.Empty;

                var useProxy = isSilo || profile?.ProxyStreams == true || !config.UseDirectEmbyStreamUrls;
                string streamUrl;
                bool isDirectPlayContainer;
                if (!useProxy)
                {
                    streamUrl = client.GetDirectStreamUrl(baseUrl, embyId, token, profile?.GetEffectiveServerType(), mediaSourceIdArg);
                    isDirectPlayContainer = true;
                }
                else if (!string.IsNullOrWhiteSpace(config.PublicServerUrl))
                {
                    streamUrl = $"{config.PublicServerUrl.TrimEnd('/')}/api/embyPlugin/stream/{embyId}/stream.{container}{profileQuery}";
                    isDirectPlayContainer = true;
                }
                else
                {
                    // Localhost proxy URL cannot be direct-played by remote clients; let Jellyfin direct-stream/remux server-side
                    streamUrl = $"http://127.0.0.1:8096/api/embyPlugin/stream/{embyId}/stream.{container}{profileQuery}";
                    isDirectPlayContainer = false;
                }

                var streams = new List<MediaStream>();
                var usedStreamIndices = new HashSet<int>();
                var apiPrefix = profile?.GetApiPrefix() ?? "/emby";
                int? defaultAudioIdx = null;
                int? defaultSubIdx = null;

                int AllocateUniqueIndex(int preferred)
                {
                    var idx = preferred >= 0 ? preferred : 0;
                    while (!usedStreamIndices.Add(idx))
                    {
                        idx++;
                    }
                    return idx;
                }

                if (embySource.MediaStreams != null && embySource.MediaStreams.Count > 0)
                {
                    foreach (var es in embySource.MediaStreams)
                    {
                        if (string.Equals(es.Type, "Video", StringComparison.OrdinalIgnoreCase))
                        {
                            var streamIdx = AllocateUniqueIndex(es.Index);
                            var videoTitle = es.DisplayTitle ?? es.Title ?? $"{es.Height ?? 1080}p {(es.Codec ?? "H264").ToUpperInvariant()}";
                            streams.Add(new MediaStream
                            {
                                Type = MediaStreamType.Video,
                                Index = streamIdx,
                                Codec = !string.IsNullOrWhiteSpace(es.Codec) ? es.Codec : "h264",
                                Width = es.Width ?? 1920,
                                Height = es.Height ?? 1080,
                                BitRate = es.BitRate ?? embySource.Bitrate ?? 8000000,
                                AverageFrameRate = es.AverageFrameRate,
                                RealFrameRate = es.RealFrameRate,
                                Profile = es.Profile,
                                Level = es.Level,
                                PixelFormat = es.PixelFormat,
                                AspectRatio = es.AspectRatio,
                                Language = es.Language,
                                Title = videoTitle,
                                IsDefault = es.IsDefault || streams.All(s => s.Type != MediaStreamType.Video)
                            });
                        }
                        else if (string.Equals(es.Type, "Audio", StringComparison.OrdinalIgnoreCase))
                        {
                            var streamIdx = AllocateUniqueIndex(es.Index);
                            var langNorm = (es.Language ?? string.Empty).Trim().ToLowerInvariant();
                            var isPreferredLang = langNorm is "deu" or "ger" or "de" or "eng" or "en";
                            var currentDefault = streams.FirstOrDefault(s => s.Type == MediaStreamType.Audio && s.Index == defaultAudioIdx);
                            var currentLang = (currentDefault?.Language ?? string.Empty).Trim().ToLowerInvariant();
                            var currentIsDe = currentLang is "deu" or "ger" or "de";
                            var thisIsDe = langNorm is "deu" or "ger" or "de";
                            var thisIsEn = langNorm is "eng" or "en";
                            var currentIsEn = currentLang is "eng" or "en";

                            var shouldPromote = defaultAudioIdx == null
                                || (thisIsDe && !currentIsDe)
                                || (thisIsEn && !currentIsDe && !currentIsEn)
                                || (es.IsDefault && !currentIsDe && !currentIsEn && !isPreferredLang);
                            if (shouldPromote)
                            {
                                if (currentDefault != null)
                                {
                                    currentDefault.IsDefault = false;
                                }
                                defaultAudioIdx = streamIdx;
                            }

                            var channelDesc = es.Channels switch
                            {
                                1 => "Mono",
                                2 => "Stereo 2.0",
                                6 => "5.1 Surround",
                                8 => "7.1 Surround",
                                _ => es.Channels.HasValue ? $"{es.Channels}ch" : ""
                            };
                            var audioTitle = es.DisplayTitle ?? es.Title;
                            if (string.IsNullOrWhiteSpace(audioTitle) && !string.IsNullOrWhiteSpace(es.Language))
                            {
                                audioTitle = $"{es.Language.ToUpperInvariant()} ({es.Codec?.ToUpperInvariant() ?? "Audio"} {channelDesc})".Trim();
                            }

                            streams.Add(new MediaStream
                            {
                                Type = MediaStreamType.Audio,
                                Index = streamIdx,
                                Codec = !string.IsNullOrWhiteSpace(es.Codec) ? es.Codec : "aac",
                                Channels = es.Channels ?? 2,
                                ChannelLayout = es.ChannelLayout,
                                Profile = es.Profile,
                                SampleRate = es.SampleRate ?? 48000,
                                BitRate = es.BitRate ?? 192000,
                                Language = es.Language ?? "und",
                                Title = audioTitle ?? "Audio",
                                IsDefault = defaultAudioIdx == streamIdx
                            });
                        }
                        else if (string.Equals(es.Type, "Subtitle", StringComparison.OrdinalIgnoreCase))
                        {
                            var streamIdx = AllocateUniqueIndex(es.Index);
                            if (defaultSubIdx == null && es.IsDefault)
                            {
                                defaultSubIdx = streamIdx;
                            }

                            var isExt = es.IsExternal;
                            var subUrl = isExt && !useProxy
                                ? $"{baseUrl.TrimEnd('/')}{apiPrefix}/Videos/{Uri.EscapeDataString(embyId)}/{Uri.EscapeDataString(embySource.Id ?? embyId)}/Subtitles/{es.Index}/Stream.{es.Codec ?? "srt"}?api_key={Uri.EscapeDataString(token)}"
                                : null;

                            streams.Add(new MediaStream
                            {
                                Type = MediaStreamType.Subtitle,
                                Index = streamIdx,
                                Codec = !string.IsNullOrWhiteSpace(es.Codec) ? es.Codec : "subrip",
                                Language = es.Language ?? "und",
                                Title = es.DisplayTitle ?? es.Title ?? (es.Language != null ? $"{es.Language.ToUpperInvariant()} (Subtitle)" : "Subtitle"),
                                IsDefault = es.IsDefault,
                                IsForced = es.IsForced,
                                IsExternal = isExt,
                                DeliveryMethod = !string.IsNullOrWhiteSpace(subUrl)
                                    ? MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.External
                                    : MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.Embed,
                                DeliveryUrl = subUrl
                            });
                        }
                    }
                }

                if (streams.Count == 0)
                {
                    streams.Add(new MediaStream
                    {
                        Type = MediaStreamType.Video,
                        Index = 0,
                        Codec = "h264",
                        Width = 1920,
                        Height = 1080,
                        BitRate = embySource.Bitrate ?? 8000000,
                        IsDefault = true
                    });
                    streams.Add(new MediaStream
                    {
                        Type = MediaStreamType.Audio,
                        Index = 1,
                        Codec = "aac",
                        Channels = 2,
                        Language = "und",
                        Title = "Stereo 2.0",
                        IsDefault = true
                    });
                    defaultAudioIdx = 1;
                }

                var sourceId = BuildDynamicSourceId(item.Id, sourceIndex);
                var videoStream = streams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
                var resLabel = videoStream != null && videoStream.Height.HasValue
                    ? $"{videoStream.Height}p"
                    : string.Empty;

                var bitrateLabel = embySource.Bitrate.HasValue && embySource.Bitrate.Value > 0
                    ? $"{embySource.Bitrate.Value / 1_000_000.0:F1} Mbps"
                    : string.Empty;

                string sourceName;
                if (!string.IsNullOrWhiteSpace(embySource.Name))
                {
                    sourceName = embySource.Name;
                    if (!string.IsNullOrWhiteSpace(resLabel) && !sourceName.Contains(resLabel, StringComparison.OrdinalIgnoreCase))
                    {
                        sourceName += $" ({resLabel})";
                    }
                }
                else
                {
                    var qualityTag = !string.IsNullOrWhiteSpace(resLabel) ? resLabel : container.ToUpperInvariant();
                    sourceName = !string.IsNullOrWhiteSpace(bitrateLabel)
                        ? $"{qualityTag} ({bitrateLabel})"
                        : $"{item.Name} ({qualityTag})";
                }

                var source = new MediaSourceInfo
                {
                    Id = sourceId,
                    Name = sourceName,
                    Path = streamUrl,
                    Protocol = MediaProtocol.Http,
                    Container = container,
                    Size = embySource.Size,
                    Bitrate = embySource.Bitrate,
                    IsRemote = true,
                    SupportsDirectPlay = isDirectPlayContainer,
                    SupportsDirectStream = true,
                    SupportsTranscoding = true,
                    SupportsProbing = false,
                    DefaultAudioStreamIndex = defaultAudioIdx,
                    DefaultSubtitleStreamIndex = defaultSubIdx,
                    RunTimeTicks = embySource.RunTimeTicks ?? embyItem?.RunTimeTicks ?? item.RunTimeTicks,
                    MediaStreams = streams
                };

                resultSources.Add(source);
                sourceIndex++;
            }

            _sourceCache[cacheKey] = (resultSources, DateTime.UtcNow);
            return resultSources;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "EmbyMediaSourceProvider failed for {EmbyId}", embyId);
            return Array.Empty<MediaSourceInfo>();
        }
        finally
        {
            _inFlight.TryRemove(cacheKey, out _);
        }
    }

    private static MediaSourceInfo CloneMediaSource(
        MediaSourceInfo src,
        string id,
        IHttpContextAccessor? httpContextAccessor = null,
        string? configuredPublicUrl = null)
    {
        var rewrittenPath = !string.IsNullOrWhiteSpace(src.Path)
            ? RequestOriginRewriter.RewriteSelfHostedUrl(src.Path, httpContextAccessor, configuredPublicUrl)
            : src.Path;
        var supportsDirectPlay = src.SupportsDirectPlay;
        if (!supportsDirectPlay &&
            !string.IsNullOrWhiteSpace(rewrittenPath) &&
            !RequestOriginRewriter.IsLoopbackUrl(rewrittenPath) &&
            rewrittenPath.Contains("/api/embyPlugin/stream/", StringComparison.OrdinalIgnoreCase))
        {
            supportsDirectPlay = true;
        }

        return new MediaSourceInfo
        {
            Id = id,
            Name = src.Name,
            Path = rewrittenPath,
            Protocol = src.Protocol,
            Container = src.Container,
            Size = src.Size,
            Bitrate = src.Bitrate,
            IsRemote = src.IsRemote,
            SupportsDirectPlay = supportsDirectPlay,
            SupportsDirectStream = src.SupportsDirectStream,
            SupportsTranscoding = src.SupportsTranscoding,
            SupportsProbing = src.SupportsProbing,
            DefaultAudioStreamIndex = src.DefaultAudioStreamIndex,
            DefaultSubtitleStreamIndex = src.DefaultSubtitleStreamIndex,
            RunTimeTicks = src.RunTimeTicks,
            MediaStreams = src.MediaStreams?.Select(s => new MediaStream
            {
                Type = s.Type, Index = s.Index, Codec = s.Codec, Width = s.Width, Height = s.Height,
                BitRate = s.BitRate, AverageFrameRate = s.AverageFrameRate, RealFrameRate = s.RealFrameRate,
                Profile = s.Profile, Level = s.Level, PixelFormat = s.PixelFormat, AspectRatio = s.AspectRatio,
                Channels = s.Channels, ChannelLayout = s.ChannelLayout, SampleRate = s.SampleRate,
                Language = s.Language, Title = s.Title, IsDefault = s.IsDefault, IsForced = s.IsForced,
                IsExternal = s.IsExternal, DeliveryMethod = s.DeliveryMethod, DeliveryUrl = s.DeliveryUrl
            }).ToList()
        };
    }

    public Task<ILiveStream> OpenMediaSource(string openToken, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken) =>
        Task.FromResult<ILiveStream>(null!);
}

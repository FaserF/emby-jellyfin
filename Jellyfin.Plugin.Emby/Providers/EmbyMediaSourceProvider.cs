using System.Collections.Concurrent;
using Jellyfin.Plugin.Emby.Api;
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

    public int Order => -100;

    private static readonly ConcurrentDictionary<string, (IReadOnlyList<MediaSourceInfo> Sources, DateTime CachedAt)> _sourceCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(20);

    public EmbyMediaSourceProvider(
        IHttpClientFactory httpClientFactory,
        ILogger<EmbyMediaSourceProvider> logger,
        ILoggerFactory loggerFactory,
        EmbyMultiServerCoordinator? coordinator = null)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _coordinator = coordinator;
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

        var profile = _coordinator?.ResolveProfileForItem(item.Path);
        var cacheKey = $"emby_{profile?.Id ?? "default"}_{embyId}";
        if (_sourceCache.TryGetValue(cacheKey, out var cached) && DateTime.UtcNow - cached.CachedAt < CacheTtl)
        {
            return cached.Sources.Select((s, i) => CloneMediaSource(s, i == 0 ? item.Id.ToString("N") : $"{item.Id:N}_{i}")).ToList();
        }

        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            using var client = new EmbyApiClient(
                _httpClientFactory.CreateClient("Emby"),
                _loggerFactory.CreateLogger<EmbyApiClient>());

            var (baseUrl, token, _, _) = profile != null
                ? await client.EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false)
                : await client.EnsureAuthenticatedAsync(null, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
            {
                return Enumerable.Empty<MediaSourceInfo>();
            }

            var embyItem = profile != null
                ? await client.GetItemForProfileAsync(profile, embyId, cancellationToken).ConfigureAwait(false)
                : await client.GetItemAsync(embyId, null, cancellationToken).ConfigureAwait(false);
            var embySources = embyItem?.MediaSources != null && embyItem.MediaSources.Count > 0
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
                var isDirectPlayContainer = true;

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
                // Always route through the local plugin stream endpoint so 401 re-auth and offline 503 handling work cleanly
                var streamUrl = $"http://127.0.0.1:8096/api/embyPlugin/stream/{embyId}/stream.{container}{profileQuery}";

                var streams = new List<MediaStream>();
                int? defaultAudioIdx = null;
                int? defaultSubIdx = null;

                if (embySource.MediaStreams != null && embySource.MediaStreams.Count > 0)
                {
                    foreach (var es in embySource.MediaStreams)
                    {
                        if (string.Equals(es.Type, "Video", StringComparison.OrdinalIgnoreCase))
                        {
                            var videoTitle = es.DisplayTitle ?? es.Title ?? $"{es.Height ?? 1080}p {(es.Codec ?? "H264").ToUpperInvariant()}";
                            streams.Add(new MediaStream
                            {
                                Type = MediaStreamType.Video,
                                Index = es.Index,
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
                            if (defaultAudioIdx == null || es.IsDefault)
                            {
                                defaultAudioIdx = es.Index;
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
                                Index = es.Index,
                                Codec = !string.IsNullOrWhiteSpace(es.Codec) ? es.Codec : "aac",
                                Channels = es.Channels ?? 2,
                                ChannelLayout = es.ChannelLayout,
                                Profile = es.Profile,
                                SampleRate = es.SampleRate ?? 48000,
                                BitRate = es.BitRate ?? 192000,
                                Language = es.Language ?? "und",
                                Title = audioTitle ?? "Audio",
                                IsDefault = es.IsDefault
                            });
                        }
                        else if (string.Equals(es.Type, "Subtitle", StringComparison.OrdinalIgnoreCase))
                        {
                            if (defaultSubIdx == null && es.IsDefault)
                            {
                                defaultSubIdx = es.Index;
                            }

                            var isExt = es.IsExternal;
                            var subUrl = $"{baseUrl.TrimEnd('/')}/emby/Videos/{Uri.EscapeDataString(embyId)}/{Uri.EscapeDataString(embySource.Id ?? embyId)}/Subtitles/{es.Index}/Stream.{es.Codec ?? "srt"}?api_key={Uri.EscapeDataString(token)}";

                            var isTextSub = es.IsTextSubtitleStream ||
                                            string.Equals(es.Codec, "subrip", StringComparison.OrdinalIgnoreCase) ||
                                            string.Equals(es.Codec, "srt", StringComparison.OrdinalIgnoreCase) ||
                                            string.Equals(es.Codec, "vtt", StringComparison.OrdinalIgnoreCase);

                            streams.Add(new MediaStream
                            {
                                Type = MediaStreamType.Subtitle,
                                Index = es.Index,
                                Codec = !string.IsNullOrWhiteSpace(es.Codec) ? es.Codec : "subrip",
                                Language = es.Language ?? "und",
                                Title = es.DisplayTitle ?? es.Title ?? (es.Language != null ? $"{es.Language.ToUpperInvariant()} (Subtitle)" : "Subtitle"),
                                IsDefault = es.IsDefault,
                                IsForced = es.IsForced,
                                IsExternal = isExt,
                                DeliveryMethod = isExt || isTextSub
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

                var sourceId = sourceIndex == 0 ? item.Id.ToString("N") : $"{item.Id:N}_{sourceIndex}";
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

            if (_coordinator != null && _coordinator.GetOrderedProfiles().Count > 1)
            {
                var tmdb = item.ProviderIds.TryGetValue("Tmdb", out var tv) ? tv : embyItem?.GetProviderId("Tmdb");
                var tvdb = item.ProviderIds.TryGetValue("Tvdb", out var tvv) ? tvv : embyItem?.GetProviderId("Tvdb");
                var imdb = item.ProviderIds.TryGetValue("Imdb", out var iv) ? iv : embyItem?.GetProviderId("Imdb");
                var embyType = item is Episode ? "Episode" : "Movie";
                var extraMatches = await _coordinator.FindMatchingItemsAcrossServersAsync(embyType, tmdb, tvdb, imdb, cancellationToken).ConfigureAwait(false);
                foreach (var (srvProfile, altItem, altBaseUrl, altToken) in extraMatches)
                {
                    if (string.Equals(altBaseUrl.TrimEnd('/'), baseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var altUrl = config.UseDirectEmbyStreamUrls
                        ? client.GetDirectStreamUrl(altBaseUrl, altItem.Id, altToken, srvProfile.GetEffectiveServerType())
                        : $"http://127.0.0.1:8096/api/embyPlugin/stream/{altItem.Id}/stream.mkv?profileId={Uri.EscapeDataString(srvProfile.Id)}";
                    resultSources.Add(new MediaSourceInfo
                    {
                        Id = $"{item.Id:N}_{sourceIndex++}",
                        Name = $"[{srvProfile.Name}] {altItem.Name}",
                        Path = altUrl,
                        Protocol = MediaProtocol.Http,
                        Container = altItem.MediaSources?.FirstOrDefault()?.Container ?? "mkv",
                        Size = altItem.MediaSources?.FirstOrDefault()?.Size,
                        Bitrate = altItem.MediaSources?.FirstOrDefault()?.Bitrate,
                        IsRemote = true,
                        SupportsDirectPlay = true,
                        SupportsDirectStream = true,
                        SupportsTranscoding = true,
                        SupportsProbing = false,
                        RunTimeTicks = altItem.RunTimeTicks ?? item.RunTimeTicks
                    });
                }
            }

            _sourceCache[cacheKey] = (resultSources, DateTime.UtcNow);
            return resultSources.Select((s, i) => CloneMediaSource(s, i == 0 ? item.Id.ToString("N") : $"{item.Id:N}_{i}")).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "EmbyMediaSourceProvider failed for {EmbyId}", embyId);
            return Enumerable.Empty<MediaSourceInfo>();
        }
    }

    private static MediaSourceInfo CloneMediaSource(MediaSourceInfo src, string id)
    {
        return new MediaSourceInfo
        {
            Id = id,
            Name = src.Name,
            Path = src.Path,
            Protocol = src.Protocol,
            Container = src.Container,
            Size = src.Size,
            Bitrate = src.Bitrate,
            IsRemote = src.IsRemote,
            SupportsDirectPlay = src.SupportsDirectPlay,
            SupportsDirectStream = src.SupportsDirectStream,
            SupportsTranscoding = src.SupportsTranscoding,
            SupportsProbing = src.SupportsProbing,
            DefaultAudioStreamIndex = src.DefaultAudioStreamIndex,
            DefaultSubtitleStreamIndex = src.DefaultSubtitleStreamIndex,
            RunTimeTicks = src.RunTimeTicks,
            MediaStreams = src.MediaStreams?.Select(s => new MediaStream
            {
                Type = s.Type,
                Index = s.Index,
                Codec = s.Codec,
                Width = s.Width,
                Height = s.Height,
                BitRate = s.BitRate,
                AverageFrameRate = s.AverageFrameRate,
                RealFrameRate = s.RealFrameRate,
                Profile = s.Profile,
                Level = s.Level,
                PixelFormat = s.PixelFormat,
                AspectRatio = s.AspectRatio,
                Channels = s.Channels,
                ChannelLayout = s.ChannelLayout,
                SampleRate = s.SampleRate,
                Language = s.Language,
                Title = s.Title,
                IsDefault = s.IsDefault,
                IsForced = s.IsForced,
                IsExternal = s.IsExternal,
                DeliveryMethod = s.DeliveryMethod,
                DeliveryUrl = s.DeliveryUrl
            }).ToList()
        };
    }

    public Task<ILiveStream> OpenMediaSource(string openToken, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken) =>
        Task.FromResult<ILiveStream>(null!);
}

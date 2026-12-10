using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Jellyfin.Plugin.Emby.Providers;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Providers;

namespace Jellyfin.Plugin.Emby.Virtual;

public enum EmbyVirtualKind
{
    Movie,
    Series,
    Season,
    Episode,
    BoxSet
}

public sealed record EmbyVirtualEntry(
    Guid VirtualId,
    EmbyVirtualKind Kind,
    string EmbyId,
    string? ParentEmbyId,
    string? SeriesEmbyId,
    int? SeasonNumber,
    EmbyItemDto Item,
    DateTime CachedAtUtc);

/// <summary>
/// Thread-safe deterministic GUID &amp; metadata cache for virtual Emby items.
/// Eliminates the need for 40k+ .strm/.nfo files on disk while keeping full Jellyfin UI parity.
/// </summary>
public sealed class EmbyVirtualStore
{
    private static readonly TimeSpan EntryTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan SearchCacheTtl = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<Guid, EmbyVirtualEntry> _entries = new();
    private readonly ConcurrentDictionary<string, (List<EmbyItemDto> Items, DateTime CachedAt)> _searchCache = new(StringComparer.OrdinalIgnoreCase);

    public static Guid CreateVirtualGuid(EmbyVirtualKind kind, string embyId)
    {
        var input = $"emby:{kind}:{embyId}";
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(input));
        return new Guid(hash);
    }

    public EmbyVirtualEntry Register(EmbyItemDto item, EmbyVirtualKind? kindOverride = null, string? parentEmbyId = null)
    {
        var kind = kindOverride ?? MapKind(item.Type);
        var id = CreateVirtualGuid(kind, item.Id);
        var entry = new EmbyVirtualEntry(
            id,
            kind,
            item.Id,
            parentEmbyId ?? item.SeasonId ?? item.SeriesId,
            item.SeriesId,
            item.ParentIndexNumber,
            item,
            DateTime.UtcNow);
        _entries[id] = entry;
        EvictIfNeeded();
        return entry;
    }

    public bool TryGet(Guid virtualId, out EmbyVirtualEntry entry)
    {
        if (_entries.TryGetValue(virtualId, out var found))
        {
            if (DateTime.UtcNow - found.CachedAtUtc < EntryTtl)
            {
                entry = found;
                return true;
            }

            _entries.TryRemove(virtualId, out _);
        }

        entry = default!;
        return false;
    }

    public bool TryGetSearchCache(string cacheKey, out List<EmbyItemDto> items)
    {
        if (_searchCache.TryGetValue(cacheKey, out var cached) && DateTime.UtcNow - cached.CachedAt < SearchCacheTtl)
        {
            items = cached.Items;
            return true;
        }

        items = new List<EmbyItemDto>();
        return false;
    }

    public void SetSearchCache(string cacheKey, List<EmbyItemDto> items)
    {
        _searchCache[cacheKey] = (items, DateTime.UtcNow);
        if (_searchCache.Count > 256)
        {
            var cutoff = DateTime.UtcNow - SearchCacheTtl;
            foreach (var kv in _searchCache)
            {
                if (kv.Value.CachedAt < cutoff)
                {
                    _searchCache.TryRemove(kv.Key, out _);
                }
            }
        }
    }

    public static EmbyVirtualKind MapKind(string? embyType) => embyType?.ToLowerInvariant() switch
    {
        "series" => EmbyVirtualKind.Series,
        "season" => EmbyVirtualKind.Season,
        "episode" => EmbyVirtualKind.Episode,
        "boxset" => EmbyVirtualKind.BoxSet,
        _ => EmbyVirtualKind.Movie
    };

    public BaseItemDto ToBaseItemDto(EmbyVirtualEntry entry, PluginConfiguration config, string serverId)
    {
        var m = entry.Item;
        var kind = entry.Kind switch
        {
            EmbyVirtualKind.Series => BaseItemKind.Series,
            EmbyVirtualKind.Season => BaseItemKind.Season,
            EmbyVirtualKind.Episode => BaseItemKind.Episode,
            EmbyVirtualKind.BoxSet => BaseItemKind.BoxSet,
            _ => BaseItemKind.Movie
        };

        var hasSeries = !string.IsNullOrWhiteSpace(m.SeriesId);
        var seriesGuid = hasSeries ? CreateVirtualGuid(EmbyVirtualKind.Series, m.SeriesId!) : (Guid?)null;
        var seasonGuid = !string.IsNullOrWhiteSpace(m.SeasonId) ? CreateVirtualGuid(EmbyVirtualKind.Season, m.SeasonId!) : (Guid?)null;

        var providerIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (m.ProviderIds != null)
        {
            foreach (var kv in m.ProviderIds)
            {
                if (!string.IsNullOrWhiteSpace(kv.Value))
                {
                    providerIds[kv.Key] = kv.Value;
                }
            }
        }
        providerIds[EmbyIdKeys.Item] = m.Id;
        if (!string.IsNullOrWhiteSpace(m.ServerId))
        {
            providerIds["EmbyServer"] = m.ServerId;
        }

        var imageTags = new Dictionary<ImageType, string>();
        if (m.ImageTags != null && m.ImageTags.Count > 0)
        {
            foreach (var kv in m.ImageTags)
            {
                if (Enum.TryParse<ImageType>(kv.Key, true, out var imgType))
                {
                    imageTags[imgType] = kv.Value;
                }
            }
        }
        if (!imageTags.ContainsKey(ImageType.Primary))
        {
            imageTags[ImageType.Primary] = "emby-v1";
        }

        var backdropTags = m.BackdropImageTags != null && m.BackdropImageTags.Count > 0
            ? m.BackdropImageTags.ToArray()
            : new[] { "emby-bd-1" };

        var externalUrls = new List<ExternalUrl>();
        var webBase = !string.IsNullOrWhiteSpace(config.PublicServerUrl) ? config.PublicServerUrl : config.EmbyServerUrl;
        if (!string.IsNullOrWhiteSpace(webBase))
        {
            var srv = !string.IsNullOrWhiteSpace(config.EmbyServerId) ? config.EmbyServerId : "4cc53aaa34c54807874062c289fd8d47";
            externalUrls.Add(new ExternalUrl
            {
                Name = "Emby Web",
                Url = $"{webBase.TrimEnd('/')}/web/index.html#!/item?id={Uri.EscapeDataString(m.Id)}&serverId={Uri.EscapeDataString(srv)}"
            });
        }

        var dto = new BaseItemDto
        {
            Id = entry.VirtualId,
            ServerId = serverId,
            Name = m.Name,
            OriginalTitle = m.OriginalTitle,
            SortName = m.SortName ?? m.Name,
            ForcedSortName = m.ForcedSortName,
            Overview = m.Overview,
            Type = kind,
            MediaType = kind is BaseItemKind.Movie or BaseItemKind.Episode ? MediaType.Video : MediaType.Unknown,
            IsFolder = kind is BaseItemKind.Series or BaseItemKind.Season or BaseItemKind.BoxSet,
            ProductionYear = m.ProductionYear,
            PremiereDate = m.PremiereDate,
            DateCreated = m.DateCreated,
            CommunityRating = m.CommunityRating,
            CriticRating = m.CriticRating,
            OfficialRating = m.OfficialRating,
            CustomRating = m.CustomRating,
            RunTimeTicks = m.RunTimeTicks,
            Genres = m.Genres?.ToArray() ?? Array.Empty<string>(),
            Tags = m.Tags?.ToArray() ?? Array.Empty<string>(),
            Taglines = m.Taglines?.ToArray() ?? Array.Empty<string>(),
            SeriesId = seriesGuid,
            SeriesName = m.SeriesName,
            SeasonId = seasonGuid,
            ParentIndexNumber = m.ParentIndexNumber,
            IndexNumber = m.IndexNumber,
            ProviderIds = providerIds,
            ImageTags = imageTags,
            BackdropImageTags = backdropTags,
            ExternalUrls = externalUrls.ToArray(),
            CanDownload = false,
            CanDelete = false,
            UserData = m.UserData != null
                ? new UserItemDataDto
                {
                    PlaybackPositionTicks = m.UserData.PlaybackPositionTicks,
                    Played = m.UserData.Played,
                    IsFavorite = m.UserData.IsFavorite,
                    PlayCount = m.UserData.PlayCount,
                    Key = $"emby:{m.Id}"
                }
                : new UserItemDataDto { Key = $"emby:{m.Id}" }
        };

        if (m.People != null && m.People.Count > 0)
        {
            dto.People = m.People.Take(20).Select(p => new BaseItemPerson
            {
                Name = p.Name,
                Role = p.Role,
                Type = Enum.TryParse<PersonKind>(p.Type, true, out var pk) ? pk : PersonKind.Actor
            }).ToArray();
        }

        if (m.Studios != null && m.Studios.Count > 0)
        {
            dto.Studios = m.Studios.Select(s => new NameGuidPair { Name = s.Name }).ToArray();
        }

        return dto;
    }

    public static MediaSourceInfo BuildMediaSource(EmbyItemDto item, string baseUrl, string token, PluginConfiguration config, Guid virtualId)
    {
        var embySource = item.MediaSources?.FirstOrDefault() ?? new EmbyMediaSourceDto { Id = item.Id, Container = "mkv" };
        var container = !string.IsNullOrWhiteSpace(embySource.Container) ? embySource.Container : "mkv";
        var streamUrl = config.UseDirectEmbyStreamUrls
            ? $"{baseUrl.TrimEnd('/')}/emby/Videos/{Uri.EscapeDataString(item.Id)}/stream?static=true&api_key={Uri.EscapeDataString(token)}"
            : $"http://127.0.0.1:8096/api/embyPlugin/stream/{item.Id}/stream.{container}";

        var streams = new List<MediaStream>();
        int? defaultAudio = null;
        int? defaultSub = null;

        if (embySource.MediaStreams != null)
        {
            foreach (var es in embySource.MediaStreams)
            {
                if (string.Equals(es.Type, "Video", StringComparison.OrdinalIgnoreCase))
                {
                    streams.Add(new MediaStream
                    {
                        Type = MediaStreamType.Video,
                        Index = es.Index,
                        Codec = es.Codec ?? "h264",
                        Width = es.Width ?? 1920,
                        Height = es.Height ?? 1080,
                        BitRate = es.BitRate ?? embySource.Bitrate,
                        Title = es.DisplayTitle ?? es.Title ?? $"{es.Height ?? 1080}p",
                        IsDefault = es.IsDefault || streams.All(s => s.Type != MediaStreamType.Video)
                    });
                }
                else if (string.Equals(es.Type, "Audio", StringComparison.OrdinalIgnoreCase))
                {
                    if (defaultAudio == null || es.IsDefault) defaultAudio = es.Index;
                    streams.Add(new MediaStream
                    {
                        Type = MediaStreamType.Audio,
                        Index = es.Index,
                        Codec = es.Codec ?? "aac",
                        Channels = es.Channels ?? 2,
                        SampleRate = es.SampleRate ?? 48000,
                        BitRate = es.BitRate ?? 192000,
                        Language = es.Language ?? "und",
                        Title = es.DisplayTitle ?? es.Title ?? es.Language ?? "Audio",
                        IsDefault = es.IsDefault
                    });
                }
                else if (string.Equals(es.Type, "Subtitle", StringComparison.OrdinalIgnoreCase))
                {
                    if (defaultSub == null && es.IsDefault) defaultSub = es.Index;
                    var subUrl = $"{baseUrl.TrimEnd('/')}/emby/Videos/{Uri.EscapeDataString(item.Id)}/{Uri.EscapeDataString(embySource.Id ?? item.Id)}/Subtitles/{es.Index}/Stream.{es.Codec ?? "srt"}?api_key={Uri.EscapeDataString(token)}";
                    streams.Add(new MediaStream
                    {
                        Type = MediaStreamType.Subtitle,
                        Index = es.Index,
                        Codec = es.Codec ?? "srt",
                        Language = es.Language ?? "und",
                        Title = es.DisplayTitle ?? es.Title ?? es.Language ?? "Subtitle",
                        IsDefault = es.IsDefault,
                        IsForced = es.IsForced,
                        IsExternal = es.IsExternal,
                        DeliveryMethod = es.IsExternal ? SubtitleDeliveryMethod.External : SubtitleDeliveryMethod.Embed,
                        DeliveryUrl = subUrl
                    });
                }
            }
        }

        if (streams.All(s => s.Type != MediaStreamType.Video))
        {
            streams.Insert(0, new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = "h264", Width = 1920, Height = 1080, IsDefault = true });
        }

        return new MediaSourceInfo
        {
            Id = virtualId.ToString("N"),
            Name = $"{item.Name} (Emby Stream)",
            Path = streamUrl,
            Protocol = MediaProtocol.Http,
            Container = container,
            Size = embySource.Size,
            Bitrate = embySource.Bitrate,
            IsRemote = true,
            SupportsDirectPlay = true,
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            SupportsProbing = false,
            DefaultAudioStreamIndex = defaultAudio,
            DefaultSubtitleStreamIndex = defaultSub,
            RunTimeTicks = embySource.RunTimeTicks ?? item.RunTimeTicks,
            MediaStreams = streams
        };
    }

    private void EvictIfNeeded()
    {
        if (_entries.Count <= 2000) return;
        var cutoff = DateTime.UtcNow - EntryTtl;
        foreach (var kv in _entries)
        {
            if (kv.Value.CachedAtUtc < cutoff)
            {
                _entries.TryRemove(kv.Key, out _);
            }
        }
    }
}

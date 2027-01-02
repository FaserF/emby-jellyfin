using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Api;

internal sealed partial class SiloApiAdapter
{
    private static string? ResolveAbsoluteUrl(string baseUrl, string? relativeOrAbsolute)
    {
        if (string.IsNullOrWhiteSpace(relativeOrAbsolute))
        {
            return null;
        }

        return relativeOrAbsolute.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? relativeOrAbsolute
            : $"{baseUrl.TrimEnd('/')}/{relativeOrAbsolute.TrimStart('/')}";
    }

    private static DateTime? ParseDate(string? dateStr)
        => DateTime.TryParse(dateStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt) ? dt : null;

    private static Dictionary<string, string> BuildProviderIds(string? tmdb, string? imdb, string? tvdb)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(tmdb)) dict["Tmdb"] = tmdb.Trim();
        if (!string.IsNullOrWhiteSpace(imdb)) dict["Imdb"] = imdb.Trim();
        if (!string.IsNullOrWhiteSpace(tvdb)) dict["Tvdb"] = tvdb.Trim();
        return dict;
    }

    private static EmbyItemDto MapCatalogItem(SiloCatalogItemDto src, string serverId, string baseUrl)
    {
        var itemType = string.Equals(src.Type, "series", StringComparison.OrdinalIgnoreCase) ? "Series" : "Movie";
        var dto = new EmbyItemDto
        {
            Id = src.ContentId,
            ServerId = serverId,
            Name = src.Title,
            OriginalTitle = src.OriginalTitle,
            Type = itemType,
            Overview = src.Overview,
            ProductionYear = src.Year,
            PremiereDate = ParseDate(src.ReleaseDate),
            DateCreated = src.AddedAt,
            CommunityRating = src.RatingTmdb ?? src.RatingImdb,
            OfficialRating = src.ContentRating,
            Status = src.ShowStatus,
            RunTimeTicks = src.Runtime.HasValue ? TimeSpan.FromMinutes(src.Runtime.Value).Ticks : null,
            Genres = src.Genres,
            Studios = src.Studios?.Select(s => new EmbyStudioDto { Name = s }).ToList(),
            Taglines = !string.IsNullOrWhiteSpace(src.Tagline) ? new List<string> { src.Tagline! } : null,
            ProviderIds = BuildProviderIds(src.TmdbId, src.ImdbId, src.TvdbId),
            RemotePrimaryImageUrl = ResolveAbsoluteUrl(baseUrl, src.PosterUrl),
            RemoteBackdropImageUrl = ResolveAbsoluteUrl(baseUrl, src.BackdropUrl),
            People = src.Cast?.Select(c => new EmbyPersonDto
            {
                Name = c.Name,
                Role = c.Character,
                Type = "Actor",
                Id = c.PersonId
            }).ToList()
        };

        if (src.UserState != null)
        {
            dto.UserData = new EmbyUserDataDto
            {
                Played = src.UserState.Played,
                IsFavorite = src.UserState.IsFavorite,
                PlaybackPositionTicks = (src.UserState.PositionMs ?? 0) * TimeSpan.TicksPerMillisecond
            };
        }

        return dto;
    }

    private static EmbyItemDto MapSeason(SiloSeasonDto src, string seriesId, string serverId) => new()
    {
        Id = src.ContentId,
        ServerId = serverId,
        SeriesId = seriesId,
        Name = src.Title,
        Type = "Season",
        IndexNumber = src.SeasonNumber,
        Overview = src.Overview,
        PremiereDate = ParseDate(src.AirDate)
    };

    private static EmbyItemDto MapEpisode(SiloEpisodeDto src, string seriesId, string seasonId, string serverId, string baseUrl)
    {
        var dto = new EmbyItemDto
        {
            Id = src.ContentId,
            ServerId = serverId,
            SeriesId = seriesId,
            SeasonId = seasonId,
            Name = src.Title,
            Type = "Episode",
            ParentIndexNumber = src.SeasonNumber,
            IndexNumber = src.EpisodeNumber,
            Overview = src.Overview,
            PremiereDate = ParseDate(src.AirDate),
            RunTimeTicks = src.Runtime.HasValue ? TimeSpan.FromMinutes(src.Runtime.Value).Ticks : null,
            ProviderIds = BuildProviderIds(src.TmdbId, src.ImdbId, src.TvdbId),
            RemotePrimaryImageUrl = ResolveAbsoluteUrl(baseUrl, src.StillUrl)
        };

        if (src.Files != null && src.Files.Count > 0)
        {
            dto.MediaSources = src.Files.Select(f =>
            {
                var height = ParseResolutionHeight(f.Resolution);
                var streams = new List<EmbyMediaStreamDto>();
                if (height.HasValue || !string.IsNullOrWhiteSpace(f.CodecVideo))
                {
                    streams.Add(new EmbyMediaStreamDto
                    {
                        Type = "Video",
                        Codec = f.CodecVideo,
                        Height = height,
                        Width = height switch
                        {
                            2160 => 3840,
                            1440 => 2560,
                            1080 => 1920,
                            720 => 1280,
                            480 => 854,
                            _ => null
                        }
                    });
                }

                return new EmbyMediaSourceDto
                {
                    Id = f.FileId,
                    Name = string.IsNullOrWhiteSpace(f.Resolution) ? f.Container : $"{f.Resolution} {f.CodecVideo}".Trim(),
                    Container = f.Container ?? "mkv",
                    Size = f.FileSize,
                    MediaStreams = streams
                };
            }).ToList();
        }

        return dto;
    }

    internal static int? ParseResolutionHeight(string? resolution)
    {
        if (string.IsNullOrWhiteSpace(resolution))
        {
            return null;
        }

        var r = resolution.Trim().ToLowerInvariant();
        if (r.Contains("2160", StringComparison.Ordinal) || r.Contains("4k", StringComparison.Ordinal) || r.Contains("uhd", StringComparison.Ordinal))
        {
            return 2160;
        }

        if (r.Contains("1440", StringComparison.Ordinal)) return 1440;
        if (r.Contains("1080", StringComparison.Ordinal)) return 1080;
        if (r.Contains("720", StringComparison.Ordinal)) return 720;
        if (r.Contains("480", StringComparison.Ordinal)) return 480;
        return null;
    }

    private static EmbyMediaSourceDto MapVersionToMediaSource(SiloVersionDto v, string title)
    {
        var streams = new List<EmbyMediaStreamDto>();
        if (v.VideoTracks != null && v.VideoTracks.Count > 0)
        {
            foreach (var vt in v.VideoTracks)
            {
                streams.Add(new EmbyMediaStreamDto
                {
                    Type = "Video",
                    Index = vt.Index,
                    Codec = vt.Codec ?? v.CodecVideo,
                    Width = vt.Width,
                    Height = vt.Height,
                    BitRate = vt.Bitrate,
                    BitDepth = vt.BitDepth,
                    VideoRange = vt.Hdr || v.Hdr ? "HDR" : "SDR"
                });
            }
        }
        else if (ParseResolutionHeight(v.Resolution) is { } fallbackHeight)
        {
            streams.Add(new EmbyMediaStreamDto
            {
                Type = "Video",
                Index = 0,
                Codec = v.CodecVideo,
                Height = fallbackHeight,
                Width = fallbackHeight switch
                {
                    2160 => 3840,
                    1440 => 2560,
                    1080 => 1920,
                    720 => 1280,
                    480 => 854,
                    _ => null
                },
                VideoRange = v.Hdr ? "HDR" : "SDR"
            });
        }

        if (v.AudioTracks != null)
        {
            foreach (var at in v.AudioTracks)
            {
                streams.Add(new EmbyMediaStreamDto
                {
                    Type = "Audio",
                    Index = at.Index,
                    Codec = at.Codec ?? v.CodecAudio,
                    Language = at.Language,
                    Title = at.Title,
                    DisplayTitle = at.Title,
                    Channels = at.Channels,
                    ChannelLayout = at.ChannelLayout,
                    IsDefault = at.Default
                });
            }
        }

        if (v.SubtitleTracks != null)
        {
            foreach (var st in v.SubtitleTracks)
            {
                streams.Add(new EmbyMediaStreamDto
                {
                    Type = "Subtitle",
                    Index = st.Index,
                    Codec = st.Codec,
                    Language = st.Language,
                    Title = st.Title,
                    DisplayTitle = st.Title,
                    IsForced = st.Forced,
                    IsDefault = st.Default,
                    IsHearingImpaired = st.HearingImpaired
                });
            }
        }

        return new EmbyMediaSourceDto
        {
            Id = v.FileId,
            Name = !string.IsNullOrWhiteSpace(v.Resolution) ? $"{title} ({v.Resolution})" : title,
            Container = !string.IsNullOrWhiteSpace(v.Container) ? v.Container : "mkv",
            Size = v.FileSize,
            Bitrate = v.Bitrate.HasValue ? v.Bitrate.Value * 1000 : null,
            RunTimeTicks = v.DurationSeconds.HasValue ? TimeSpan.FromSeconds(v.DurationSeconds.Value).Ticks : null,
            MediaStreams = streams
        };
    }

    private static List<EmbyChapterDto> MapChaptersAndMarkers(SiloVersionDto version, SiloMarkerSegmentDto? credits)
    {
        var result = new List<EmbyChapterDto>();
        if (version.Chapters != null)
        {
            foreach (var ch in version.Chapters)
            {
                result.Add(new EmbyChapterDto
                {
                    Name = ch.Title,
                    StartPositionTicks = TimeSpan.FromSeconds(ch.StartSeconds).Ticks
                });
            }
        }

        var markers = version.MarkerSegments ?? new List<SiloMarkerSegmentDto>();
        if (credits != null && !markers.Any(m => string.Equals(m.Kind, credits.Kind, StringComparison.OrdinalIgnoreCase)))
        {
            markers.Add(credits);
        }

        foreach (var marker in markers)
        {
            var markerType = marker.Kind.ToLowerInvariant() switch
            {
                "intro" => "IntroStart",
                "credits" or "outro" => "OutroStart",
                "recap" => "RecapStart",
                _ => null
            };
            if (markerType == null)
            {
                continue;
            }

            result.Add(new EmbyChapterDto
            {
                Name = marker.Kind,
                MarkerType = markerType,
                StartPositionTicks = TimeSpan.FromSeconds(marker.StartSeconds).Ticks,
                EndPositionTicks = TimeSpan.FromSeconds(marker.EndSeconds).Ticks
            });
        }

        return result;
    }
}

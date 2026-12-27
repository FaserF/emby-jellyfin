using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Emby.Models;

public sealed class SiloWatchResponseDto
{
    [JsonPropertyName("versions")]
    public List<SiloVersionDto>? Versions { get; set; }

    [JsonPropertyName("credits")]
    public SiloMarkerSegmentDto? Credits { get; set; }
}

public sealed class SiloVersionDto
{
    [JsonPropertyName("file_id")]
    public string FileId { get; set; } = string.Empty;

    [JsonPropertyName("resolution")]
    public string? Resolution { get; set; }

    [JsonPropertyName("codec_video")]
    public string? CodecVideo { get; set; }

    [JsonPropertyName("codec_audio")]
    public string? CodecAudio { get; set; }

    [JsonPropertyName("hdr")]
    public bool Hdr { get; set; }

    [JsonPropertyName("container")]
    public string? Container { get; set; }

    [JsonPropertyName("file_size")]
    public long? FileSize { get; set; }

    [JsonPropertyName("duration_seconds")]
    public double? DurationSeconds { get; set; }

    [JsonPropertyName("bitrate")]
    public int? Bitrate { get; set; }

    [JsonPropertyName("video_tracks")]
    public List<SiloVideoTrackDto>? VideoTracks { get; set; }

    [JsonPropertyName("audio_tracks")]
    public List<SiloAudioTrackDto>? AudioTracks { get; set; }

    [JsonPropertyName("subtitle_tracks")]
    public List<SiloSubtitleTrackDto>? SubtitleTracks { get; set; }

    [JsonPropertyName("chapters")]
    public List<SiloChapterDto>? Chapters { get; set; }

    [JsonPropertyName("marker_segments")]
    public List<SiloMarkerSegmentDto>? MarkerSegments { get; set; }
}

public sealed class SiloVideoTrackDto
{
    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("codec")]
    public string? Codec { get; set; }

    [JsonPropertyName("width")]
    public int? Width { get; set; }

    [JsonPropertyName("height")]
    public int? Height { get; set; }

    [JsonPropertyName("bitrate")]
    public int? Bitrate { get; set; }

    [JsonPropertyName("bit_depth")]
    public int? BitDepth { get; set; }

    [JsonPropertyName("hdr")]
    public bool Hdr { get; set; }
}

public sealed class SiloAudioTrackDto
{
    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("codec")]
    public string? Codec { get; set; }

    [JsonPropertyName("language")]
    public string? Language { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("channels")]
    public int? Channels { get; set; }

    [JsonPropertyName("channel_layout")]
    public string? ChannelLayout { get; set; }

    [JsonPropertyName("default")]
    public bool Default { get; set; }
}

public sealed class SiloSubtitleTrackDto
{
    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("codec")]
    public string? Codec { get; set; }

    [JsonPropertyName("language")]
    public string? Language { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("forced")]
    public bool Forced { get; set; }

    [JsonPropertyName("default")]
    public bool Default { get; set; }

    [JsonPropertyName("hearing_impaired")]
    public bool HearingImpaired { get; set; }
}

public sealed class SiloChapterDto
{
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("start_seconds")]
    public double StartSeconds { get; set; }
}

public sealed class SiloMarkerSegmentDto
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("start_seconds")]
    public double StartSeconds { get; set; }

    [JsonPropertyName("end_seconds")]
    public double EndSeconds { get; set; }
}

public sealed class SiloPlaybackCapabilitiesDto
{
    [JsonPropertyName("installation_id")]
    public string InstallationId { get; set; } = string.Empty;
}

public sealed class SiloPlaybackStartResponseDto
{
    [JsonPropertyName("outcome")]
    public string Outcome { get; set; } = string.Empty;

    [JsonPropertyName("session_id")]
    public string SessionId { get; set; } = string.Empty;

    [JsonPropertyName("playback_plan")]
    public SiloPlaybackPlanDto? PlaybackPlan { get; set; }
}

public sealed class SiloPlaybackPlanDto
{
    [JsonPropertyName("stream")]
    public SiloStreamInfoDto? Stream { get; set; }
}

public sealed class SiloStreamInfoDto
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("container")]
    public string? Container { get; set; }

    [JsonPropertyName("mime_type")]
    public string? MimeType { get; set; }
}

public sealed class SiloProgressResponseDto
{
    [JsonPropertyName("items")]
    public List<SiloProgressItemDto> Items { get; set; } = new();
}

public sealed class SiloProgressItemDto
{
    [JsonPropertyName("media_item_id")]
    public string MediaItemId { get; set; } = string.Empty;

    [JsonPropertyName("position_ms")]
    public long PositionMs { get; set; }

    [JsonPropertyName("duration_ms")]
    public long DurationMs { get; set; }

    [JsonPropertyName("completed")]
    public bool Completed { get; set; }
}

public sealed class SiloFavoritesResponseDto
{
    [JsonPropertyName("items")]
    public List<SiloCatalogItemDto> Items { get; set; } = new();
}

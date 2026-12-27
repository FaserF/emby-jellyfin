using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Emby.Models;

public sealed class SiloHealthDto
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("server_name")]
    public string ServerName { get; set; } = string.Empty;

    [JsonPropertyName("server_id")]
    public string ServerId { get; set; } = string.Empty;
}

public sealed class SiloAuthResponseDto
{
    [JsonPropertyName("access_token")]
    public string AccessToken { get; set; } = string.Empty;

    [JsonPropertyName("refresh_token")]
    public string RefreshToken { get; set; } = string.Empty;

    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; set; }

    [JsonPropertyName("user")]
    public SiloAuthUserDto? User { get; set; }
}

public sealed class SiloAuthUserDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("username")]
    public string Username { get; set; } = string.Empty;

    [JsonPropertyName("role")]
    public string Role { get; set; } = string.Empty;

    [JsonPropertyName("download_allowed")]
    public bool DownloadAllowed { get; set; }
}

public sealed class SiloProfilesResponseDto
{
    [JsonPropertyName("items")]
    public List<SiloProfileDto> Items { get; set; } = new();
}

public sealed class SiloProfileDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("is_primary")]
    public bool IsPrimary { get; set; }
}

public sealed class SiloLibrariesResponseDto
{
    [JsonPropertyName("items")]
    public List<SiloLibraryDto> Items { get; set; } = new();
}

public sealed class SiloLibraryDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;
}

public sealed class SiloCatalogQueryResponseDto
{
    [JsonPropertyName("items")]
    public List<SiloCatalogItemDto> Items { get; set; } = new();

    [JsonPropertyName("page")]
    public SiloPageInfoDto? Page { get; set; }

    [JsonPropertyName("total")]
    public int Total { get; set; }
}

public sealed class SiloPageInfoDto
{
    [JsonPropertyName("next_cursor")]
    public string? NextCursor { get; set; }

    [JsonPropertyName("has_more")]
    public bool HasMore { get; set; }
}

public class SiloCatalogItemDto
{
    [JsonPropertyName("content_id")]
    public string ContentId { get; set; } = string.Empty;

    [JsonPropertyName("play_content_id")]
    public string? PlayContentId { get; set; }

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("original_language")]
    public string? OriginalLanguage { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("original_title")]
    public string? OriginalTitle { get; set; }

    [JsonPropertyName("year")]
    public int? Year { get; set; }

    [JsonPropertyName("runtime")]
    public int? Runtime { get; set; }

    [JsonPropertyName("genres")]
    public List<string>? Genres { get; set; }

    [JsonPropertyName("studios")]
    public List<string>? Studios { get; set; }

    [JsonPropertyName("content_rating")]
    public string? ContentRating { get; set; }

    [JsonPropertyName("show_status")]
    public string? ShowStatus { get; set; }

    [JsonPropertyName("rating_imdb")]
    public float? RatingImdb { get; set; }

    [JsonPropertyName("rating_tmdb")]
    public float? RatingTmdb { get; set; }

    [JsonPropertyName("imdb_id")]
    public string? ImdbId { get; set; }

    [JsonPropertyName("tmdb_id")]
    public string? TmdbId { get; set; }

    [JsonPropertyName("tvdb_id")]
    public string? TvdbId { get; set; }

    [JsonPropertyName("overview")]
    public string? Overview { get; set; }

    [JsonPropertyName("tagline")]
    public string? Tagline { get; set; }

    [JsonPropertyName("release_date")]
    public string? ReleaseDate { get; set; }

    [JsonPropertyName("added_at")]
    public DateTime? AddedAt { get; set; }

    [JsonPropertyName("poster_url")]
    public string? PosterUrl { get; set; }

    [JsonPropertyName("backdrop_url")]
    public string? BackdropUrl { get; set; }

    [JsonPropertyName("cast")]
    public List<SiloCastMemberDto>? Cast { get; set; }

    [JsonPropertyName("user_state")]
    public SiloUserStateDto? UserState { get; set; }
}

public sealed class SiloCastMemberDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("character")]
    public string? Character { get; set; }

    [JsonPropertyName("person_id")]
    public string? PersonId { get; set; }

    [JsonPropertyName("photo_url")]
    public string? PhotoUrl { get; set; }
}

public sealed class SiloUserStateDto
{
    [JsonPropertyName("played")]
    public bool Played { get; set; }

    [JsonPropertyName("is_favorite")]
    public bool IsFavorite { get; set; }

    [JsonPropertyName("position_ms")]
    public long? PositionMs { get; set; }
}

public sealed class SiloSeasonsResponseDto
{
    [JsonPropertyName("items")]
    public List<SiloSeasonDto> Items { get; set; } = new();
}

public sealed class SiloSeasonDto
{
    [JsonPropertyName("content_id")]
    public string ContentId { get; set; } = string.Empty;

    [JsonPropertyName("season_number")]
    public int SeasonNumber { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("overview")]
    public string? Overview { get; set; }

    [JsonPropertyName("air_date")]
    public string? AirDate { get; set; }

    [JsonPropertyName("poster_url")]
    public string? PosterUrl { get; set; }
}

public sealed class SiloEpisodesResponseDto
{
    [JsonPropertyName("items")]
    public List<SiloEpisodeDto> Items { get; set; } = new();
}

public sealed class SiloEpisodeDto
{
    [JsonPropertyName("content_id")]
    public string ContentId { get; set; } = string.Empty;

    [JsonPropertyName("season_number")]
    public int SeasonNumber { get; set; }

    [JsonPropertyName("episode_number")]
    public int EpisodeNumber { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("overview")]
    public string? Overview { get; set; }

    [JsonPropertyName("air_date")]
    public string? AirDate { get; set; }

    [JsonPropertyName("runtime")]
    public int? Runtime { get; set; }

    [JsonPropertyName("tmdb_id")]
    public string? TmdbId { get; set; }

    [JsonPropertyName("tvdb_id")]
    public string? TvdbId { get; set; }

    [JsonPropertyName("imdb_id")]
    public string? ImdbId { get; set; }

    [JsonPropertyName("still_url")]
    public string? StillUrl { get; set; }

    [JsonPropertyName("files")]
    public List<SiloFileSummaryDto>? Files { get; set; }
}

public sealed class SiloFileSummaryDto
{
    [JsonPropertyName("file_id")]
    public string FileId { get; set; } = string.Empty;

    [JsonPropertyName("resolution")]
    public string? Resolution { get; set; }

    [JsonPropertyName("codec_video")]
    public string? CodecVideo { get; set; }

    [JsonPropertyName("container")]
    public string? Container { get; set; }

    [JsonPropertyName("file_size")]
    public long? FileSize { get; set; }
}


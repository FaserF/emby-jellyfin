using FluentAssertions;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Models;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class SiloJunkTitleFilterTests
{
    [Theory]
    [InlineData("www UIndex org - One Shot")]
    [InlineData("www UIndex org - Man Of War")]
    [InlineData("www UIndex org - Platonic 2023")]
    [InlineData("www.example.com - Movie Title")]
    [InlineData("https://example.org/movie")]
    [InlineData("[1337x] Some Release")]
    public void IsJunkReleaseTitle_FlagsRawTorrentPrefixes(string title)
    {
        SiloApiAdapter.IsJunkReleaseTitle(title).Should().BeTrue();
    }

    [Theory]
    [InlineData("One Shot")]
    [InlineData("The Ramparts of Ice")]
    [InlineData("World Wide Web Documentary")]
    [InlineData("")]
    [InlineData(null)]
    public void IsJunkReleaseTitle_AllowsNormalTitles(string? title)
    {
        SiloApiAdapter.IsJunkReleaseTitle(title).Should().BeFalse();
    }

    [Theory]
    [InlineData("local-abc123", "series", null, null, true)]
    [InlineData("local-himym-last-cig", "series", "", "", true)]
    [InlineData("local-vikings-valhalla", "series", "401234", null, false)]
    [InlineData("local-alien-earth", "series", null, "tt13623632", false)]
    [InlineData("tmdb-12345", "series", null, null, false)]
    [InlineData("local-movie-1", "movie", null, null, false)]
    public void IsSiloLocalEpisodeSeries_FiltersOnlyUnmatchedLocalSeries(
        string contentId,
        string type,
        string? tvdbId,
        string? imdbId,
        bool expectedFiltered)
    {
        var dto = new SiloCatalogItemDto
        {
            ContentId = contentId,
            Type = type,
            TvdbId = tvdbId,
            ImdbId = imdbId
        };

        SiloApiAdapter.IsSiloLocalEpisodeSeries(dto).Should().Be(expectedFiltered);
    }
}

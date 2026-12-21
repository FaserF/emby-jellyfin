using FluentAssertions;
using Jellyfin.Plugin.Emby.Api;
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
}

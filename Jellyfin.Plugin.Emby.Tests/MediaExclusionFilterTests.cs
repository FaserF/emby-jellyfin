using Jellyfin.Plugin.Emby.Common;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class MediaExclusionFilterTests
{
    [Fact]
    public void ExcludeMakingOfAndBts_IsOptInAndMatchesOnlyExtras()
    {
        Assert.False(MediaExclusionFilter.IsExcluded("Squid Game: Making Season 2", "", excludeMakingOfAndBts: false));
        Assert.True(MediaExclusionFilter.IsExcluded("Squid Game: Making Season 2", "", excludeMakingOfAndBts: true));
        Assert.True(MediaExclusionFilter.IsExcluded("Behind the Scenes of Dune", "", excludeMakingOfAndBts: true));
        Assert.False(MediaExclusionFilter.IsExcluded("Squid Game", "", excludeMakingOfAndBts: true));
    }

    [Fact]
    public void IsExcluded_SupportsYearScopingAndPunctuationNormalization()
    {
        var csv = "One Piece (2023), Panty & Stocking, Mr. Hiiragi's Homeroom, MF Ghost";
        Assert.True(MediaExclusionFilter.IsExcluded("One Piece", csv, false, 2023));
        Assert.False(MediaExclusionFilter.IsExcluded("One Piece", csv, false, 1999));
        Assert.True(MediaExclusionFilter.IsExcluded("Panty and Stocking", csv, false));
        Assert.True(MediaExclusionFilter.IsExcluded("Mr Hiiragis Homeroom", csv, false));
        Assert.True(MediaExclusionFilter.IsExcluded("MF Ghost", csv, false));
    }
}

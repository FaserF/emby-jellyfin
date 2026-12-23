using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Models;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class SeriesGapBackfillTests
{
    [Fact]
    public void HasDoubledYear_DetectsDuplicatedYearTokens()
    {
        Assert.True(SeriesGapBackfillHelper.HasDoubledYear("/data/emby/profiles/silo/tv/Tracker (2024) (2024) [tvdbid-428433]"));
        Assert.False(SeriesGapBackfillHelper.HasDoubledYear("/data/emby/profiles/silo/tv/Tracker (2024) [tvdbid-428433]"));
        Assert.False(SeriesGapBackfillHelper.HasDoubledYear("2001 (2002)"));
    }

    [Fact]
    public void HasMissingEpisodesOrGaps_FlagsOnlyEpisode12AndGaps()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "emby-gap-" + Guid.NewGuid().ToString("N"));
        try
        {
            var only12 = Path.Combine(tmp, "Only12", "Season 01");
            Directory.CreateDirectory(only12);
            File.WriteAllText(Path.Combine(only12, "S01E12 - Finale.strm"), "https://example.invalid/12");
            Assert.True(SeriesGapBackfillHelper.HasMissingEpisodesOrGaps(Path.Combine(tmp, "Only12"), out var c1));
            Assert.Equal(1, c1);

            var complete = Path.Combine(tmp, "Complete", "Season 01");
            Directory.CreateDirectory(complete);
            for (var i = 1; i <= 3; i++)
                File.WriteAllText(Path.Combine(complete, $"S01E0{i} - Ep {i}.strm"), $"https://example.invalid/{i}");
            Assert.False(SeriesGapBackfillHelper.HasMissingEpisodesOrGaps(Path.Combine(tmp, "Complete"), out var c2));
            Assert.Equal(3, c2);

            var gapped = Path.Combine(tmp, "Gapped", "Season 01");
            Directory.CreateDirectory(gapped);
            File.WriteAllText(Path.Combine(gapped, "S01E01.strm"), "https://example.invalid/1");
            File.WriteAllText(Path.Combine(gapped, "S01E03.strm"), "https://example.invalid/3");
            Assert.True(SeriesGapBackfillHelper.HasMissingEpisodesOrGaps(Path.Combine(tmp, "Gapped"), out _));
        }
        finally { if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true); }
    }
}

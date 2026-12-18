using System;
using System.IO;
using Jellyfin.Plugin.Emby.Common;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class SeasonCollisionTests : IDisposable
{
    private readonly string _tempDir;

    public SeasonCollisionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"emby-collision-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void HasExistingNonEmbyEpisodeFile_DetectsStreamHubStrmAndIgnoresEmbyStrm()
    {
        var s2 = Path.Combine(_tempDir, "Season 02");
        Directory.CreateDirectory(s2);
        File.WriteAllText(Path.Combine(s2, "Polar Opposites - S02E01 - Episode 1.strm"), "https://example/StreamHub/DirectStream/anime?aniListId=1&ep=1");
        File.WriteAllText(Path.Combine(s2, "S02E02 - Title [EmbyEpisode-abc123].strm"), "https://example/emby/Videos/abc123/stream");

        Assert.True(LocalLibraryMatcher.HasExistingNonEmbyEpisodeFile(s2, 2, 1));
        Assert.False(LocalLibraryMatcher.HasExistingNonEmbyEpisodeFile(s2, 2, 2));
        Assert.False(LocalLibraryMatcher.HasExistingNonEmbyEpisodeFile(s2, 2, 3));
    }
}

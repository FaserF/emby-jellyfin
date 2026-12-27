using FluentAssertions;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class CrossSourceDeduplicatorTests : IDisposable
{
    private readonly string _tempRoot;

    public CrossSourceDeduplicatorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"emby_dedup_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void DeduplicateMovies_ShouldRespectPriorityOrder_AndPreserveLocal()
    {
        var localMovies = Path.Combine(_tempRoot, "local", "movies");
        var embyRoot = Path.Combine(_tempRoot, "emby");
        var streamHubRoot = Path.Combine(_tempRoot, "animekai");

        var localMovieDir = Path.Combine(localMovies, "Akira (1988) [tmdbid-149]");
        var blessedMovieDir = Path.Combine(embyRoot, "profiles", "blessed-media", "movies", "Akira (1988) [tmdbid-149] [EmbyMovie-1]");
        var hubMovieDir = Path.Combine(streamHubRoot, "movies", "Akira (1988) [tmdbid-149]");
        var hubOnlyDir = Path.Combine(streamHubRoot, "movies", "Unique Anime Movie (2024) [tmdbid-999999]");
        var blessedOnlyDir = Path.Combine(embyRoot, "profiles", "blessed-media", "movies", "Suzume (2022) [tmdbid-916224] [EmbyMovie-2]");
        var hubDupBlessedDir = Path.Combine(streamHubRoot, "movies", "Suzume (2022) [tmdbid-916224]");

        foreach (var d in new[] { localMovieDir, blessedMovieDir, hubMovieDir, hubOnlyDir, blessedOnlyDir, hubDupBlessedDir })
        {
            Directory.CreateDirectory(d);
        }

        File.WriteAllText(Path.Combine(localMovieDir, "Akira (1988).mkv"), "real-video");
        File.WriteAllText(Path.Combine(blessedMovieDir, "Akira.strm"), "https://blessed/1");
        File.WriteAllText(Path.Combine(hubMovieDir, "Akira.strm"), "https://hub/1");
        File.WriteAllText(Path.Combine(hubOnlyDir, "Unique.strm"), "https://hub/unique");
        File.WriteAllText(Path.Combine(blessedOnlyDir, "Suzume.strm"), "https://blessed/2");
        File.WriteAllText(Path.Combine(hubDupBlessedDir, "Suzume.strm"), "https://hub/2");

        var config = new PluginConfiguration
        {
            StrmLibraryPath = embyRoot,
            StreamHubRootPath = streamHubRoot
        };
        var profiles = new List<EmbyServerProfile>
        {
            new() { Id = "blessed", Name = "Blessed Media", Priority = 20, LibraryMode = ProfileLibraryMode.Dedicated, Enabled = true, EnableLibraryFederation = true }
        };

        var summary = CrossSourceDeduplicator.Run(config, profiles, new[] { localMovies }, Array.Empty<string>());

        summary.RemovedMovies.Should().Be(3); // blessed Akira, hub Akira, hub Suzume
        Directory.Exists(localMovieDir).Should().BeTrue();
        Directory.Exists(blessedMovieDir).Should().BeFalse();
        Directory.Exists(hubMovieDir).Should().BeFalse();
        Directory.Exists(blessedOnlyDir).Should().BeTrue();
        Directory.Exists(hubDupBlessedDir).Should().BeFalse();
        Directory.Exists(hubOnlyDir).Should().BeTrue();
    }

    [Fact]
    public void DeduplicateSeries_ShouldMergePartialEpisodesIntoHighestPriorityRemoteFolder()
    {
        var embyRoot = Path.Combine(_tempRoot, "emby");
        var streamHubRoot = Path.Combine(_tempRoot, "animekai");

        var embySeries = Path.Combine(embyRoot, "tv", "Frieren (2023) [tvdbid-424536] [EmbySeries-10]");
        var blessedSeries = Path.Combine(embyRoot, "profiles", "blessed-media", "tv", "Frieren (2023) [tvdbid-424536] [EmbySeries-20]");
        var hubSeries = Path.Combine(streamHubRoot, "tv", "Frieren (2023) [tvdbid-424536]");

        Directory.CreateDirectory(Path.Combine(embySeries, "Season 01"));
        Directory.CreateDirectory(Path.Combine(blessedSeries, "Season 01"));
        Directory.CreateDirectory(Path.Combine(hubSeries, "Season 01"));

        File.WriteAllText(Path.Combine(embySeries, "Season 01", "S01E01 - Emby.strm"), "https://emby/e1");
        File.WriteAllText(Path.Combine(blessedSeries, "Season 01", "S01E01 - Blessed.strm"), "https://blessed/e1");
        File.WriteAllText(Path.Combine(blessedSeries, "Season 01", "S01E02 - Blessed.strm"), "https://blessed/e2");
        File.WriteAllText(Path.Combine(blessedSeries, "Season 01", "S01E02 - Blessed.nfo"), "<episodedetails/>");
        File.WriteAllText(Path.Combine(hubSeries, "Season 01", "S01E02 - Hub.strm"), "https://hub/e2");
        File.WriteAllText(Path.Combine(hubSeries, "Season 01", "S01E03 - Hub.strm"), "https://hub/e3");

        var config = new PluginConfiguration
        {
            StrmLibraryPath = embyRoot,
            StreamHubRootPath = streamHubRoot
        };
        var profiles = new List<EmbyServerProfile>
        {
            new() { Id = "primary-emby", Name = "Primary Emby", Priority = 10, LibraryMode = ProfileLibraryMode.Shared, Enabled = true, EnableLibraryFederation = true },
            new() { Id = "blessed-media", Name = "Blessed Media", Priority = 20, LibraryMode = ProfileLibraryMode.Dedicated, Enabled = true, EnableLibraryFederation = true }
        };

        var summary = CrossSourceDeduplicator.Run(config, profiles, Array.Empty<string>(), Array.Empty<string>());

        summary.RemovedEpisodes.Should().Be(2); // blessed E01, hub E02
        summary.MergedEpisodes.Should().Be(2);  // blessed E02 -> emby, hub E03 -> emby
        summary.RemovedEmptyDirs.Should().Be(2); // blessedSeries + hubSeries

        File.Exists(Path.Combine(embySeries, "Season 01", "S01E01 - Emby.strm")).Should().BeTrue();
        File.Exists(Path.Combine(embySeries, "Season 01", "S01E02 - Blessed.strm")).Should().BeTrue();
        File.Exists(Path.Combine(embySeries, "Season 01", "S01E02 - Blessed.nfo")).Should().BeTrue();
        File.Exists(Path.Combine(embySeries, "Season 01", "S01E03 - Hub.strm")).Should().BeTrue();
        Directory.Exists(blessedSeries).Should().BeFalse();
        Directory.Exists(hubSeries).Should().BeFalse();
    }

    [Fact]
    public void SanitizeOverviewHtml_StripsTagsAndConvertsBreaks()
    {
        var raw = "Hello<br><br><i>Note: early release.</i>&amp; more";
        var cleaned = EmbyNfoFormatter.SanitizeOverviewHtml(raw);
        cleaned.Should().NotContain("<br>");
        cleaned.Should().NotContain("<i>");
        cleaned.Should().Contain("Hello\n\nNote: early release.& more");
    }

    [Fact]
    public void MatchesSeriesYearFilter_AllowsOngoingPre2010SeriesAndRejectsEndedPre2010()
    {
        var profile = new EmbyServerProfile { MinReleaseYear = 2010, IncludeUnknownYear = true };

        var onePiece = new Jellyfin.Plugin.Emby.Models.EmbyItemDto { Name = "One Piece", ProductionYear = 1999, Status = "Continuing" };
        profile.MatchesSeriesYearFilter(onePiece).Should().BeTrue();

        var endedOld = new Jellyfin.Plugin.Emby.Models.EmbyItemDto { Name = "Old Show", ProductionYear = 2004, Status = "Ended" };
        profile.MatchesSeriesYearFilter(endedOld).Should().BeFalse();

        var newSeason = new Jellyfin.Plugin.Emby.Models.EmbyItemDto { Name = "Revived", ProductionYear = 2004, Status = "Ended" };
        var eps = new[] { new Jellyfin.Plugin.Emby.Models.EmbyItemDto { ProductionYear = 2015 } };
        profile.MatchesSeriesYearFilter(newSeason, eps).Should().BeTrue();
    }

    [Fact]
    public void ScoreDirectoryNfo_PrefersDualAudioAndHigherResolution()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nfo_score_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var dualDir = Path.Combine(temp, "dual");
            var jpDir = Path.Combine(temp, "jp");
            Directory.CreateDirectory(dualDir);
            Directory.CreateDirectory(jpDir);

            File.WriteAllText(Path.Combine(dualDir, "movie.nfo"), "<movie><fileinfo><streamdetails><video><height>1080</height></video><audio><language>deu</language></audio><audio><language>eng</language></audio></streamdetails></fileinfo></movie>");
            File.WriteAllText(Path.Combine(jpDir, "movie.nfo"), "<movie><fileinfo><streamdetails><video><height>720</height></video><audio><language>jpn</language></audio></streamdetails></fileinfo></movie>");

            CrossSourceDeduplicator.ScoreDirectoryNfo(dualDir).Should().BeGreaterThan(CrossSourceDeduplicator.ScoreDirectoryNfo(jpDir));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void Run_DeduplicatesHtmlEncodedFrierenTitleAndRemovesTrailerOnlySeriesDir()
    {
        var temp = Path.Combine(Path.GetTempPath(), "dedup_html_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var localTv = Path.Combine(temp, "local_tv");
            var embyRoot = Path.Combine(temp, "emby");
            var blessedSeries = Path.Combine(embyRoot, "profiles", "blessed", "tv", "Frieren - Beyond Journey's End (2025) [tvdbid-424536]");
            var localFrieren = Path.Combine(localTv, "Frieren Beyond Journeys End (2023)");
            var trailerOnlySeries = Path.Combine(embyRoot, "profiles", "secondary", "tv", "Dexter (2006) [tmdbid-1405]");

            Directory.CreateDirectory(Path.Combine(localFrieren, "Season 01"));
            File.WriteAllText(Path.Combine(localFrieren, "tvshow.nfo"), "<tvshow><title>Frieren Beyond Journeys End</title></tvshow>");
            File.WriteAllText(Path.Combine(localFrieren, "Season 01", "S01E01.mkv"), "real");

            Directory.CreateDirectory(Path.Combine(blessedSeries, "Season 01"));
            File.WriteAllText(Path.Combine(blessedSeries, "tvshow.nfo"), "<tvshow><title>Frieren: Beyond Journey&#39;s End</title></tvshow>");
            File.WriteAllText(Path.Combine(blessedSeries, "Season 01", "S01E01.strm"), "http://blessed/s01e01");

            Directory.CreateDirectory(Path.Combine(localTv, "Dexter (2006)"));
            Directory.CreateDirectory(Path.Combine(localTv, "Dexter (2006)", "Season 01"));
            File.WriteAllText(Path.Combine(localTv, "Dexter (2006)", "Season 01", "S01E01.mkv"), "real");

            Directory.CreateDirectory(Path.Combine(trailerOnlySeries, "Season 01"));
            File.WriteAllText(Path.Combine(trailerOnlySeries, "tvshow.nfo"), "<tvshow><title>Dexter</title></tvshow>");
            File.WriteAllText(Path.Combine(trailerOnlySeries, "trailer.strm"), "http://dexter/trailer");
            File.WriteAllText(Path.Combine(trailerOnlySeries, "Season 01", "S01E01.strm"), "http://dexter/s01e01");
            File.WriteAllText(Path.Combine(trailerOnlySeries, "Season 01", "Dexter - S01E01-thumb.jpg"), "thumb");

            var config = new PluginConfiguration
            {
                StrmLibraryPath = embyRoot,
                StreamHubRootPath = string.Empty
            };
            var profiles = new List<EmbyServerProfile>
            {
                new() { Name = "Blessed", Priority = 20, LibraryMode = ProfileLibraryMode.Dedicated, Enabled = true, EnableLibraryFederation = true },
                new() { Name = "Secondary", Priority = 30, LibraryMode = ProfileLibraryMode.Dedicated, Enabled = true, EnableLibraryFederation = true }
            };

            var summary = CrossSourceDeduplicator.Run(config, profiles, Array.Empty<string>(), new[] { localTv });
            summary.RemovedEpisodes.Should().Be(2);
            Directory.Exists(blessedSeries).Should().BeFalse();
            Directory.Exists(trailerOnlySeries).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void DeduplicateSeries_SameTierDuplicates_ConsolidatesIntoLargerSeriesKeepingS01E01()
    {
        var embyRoot = Path.Combine(_tempRoot, "same_tier_emby");
        var tvDir = Path.Combine(embyRoot, "profiles", "blessed-media", "tv");

        // Folder 1: 11 episodes, missing S01E01 (alphabetically earlier folder name!)
        var partial = Path.Combine(tvDir, "Smoking Behind the Supermarket with You (2026) [tvdbid-465973] [EmbySeries-100]");
        // Folder 2: 24 episodes, includes S01E01 (plus matches same title)
        var full = Path.Combine(tvDir, "Smoking Behind the Supermarket with You (2026) [tvdbid-483430] [EmbySeries-200]");

        Directory.CreateDirectory(Path.Combine(partial, "Season 01"));
        Directory.CreateDirectory(Path.Combine(full, "Season 01"));

        for (var ep = 2; ep <= 12; ep++)
        {
            File.WriteAllText(Path.Combine(partial, "Season 01", $"S01E{ep:D2} - Partial.strm"), $"https://blessed/p/{ep}");
        }
        for (var ep = 1; ep <= 24; ep++)
        {
            File.WriteAllText(Path.Combine(full, "Season 01", $"S01E{ep:D2} - Full.strm"), $"https://blessed/f/{ep}");
        }

        var config = new PluginConfiguration
        {
            StrmLibraryPath = embyRoot,
            StreamHubRootPath = string.Empty,
            DedupPriorityMode = "QualityLanguageFirst"
        };
        var profiles = new List<EmbyServerProfile>
        {
            new() { Id = "blessed-media", Name = "Blessed Media", Priority = 20, LibraryMode = ProfileLibraryMode.Dedicated, Enabled = true, EnableLibraryFederation = true }
        };

        var summary = CrossSourceDeduplicator.Run(config, profiles, Array.Empty<string>(), Array.Empty<string>());

        summary.RemovedEpisodes.Should().Be(11);
        summary.RemovedEmptyDirs.Should().Be(1);
        Directory.Exists(partial).Should().BeFalse();
        Directory.Exists(full).Should().BeTrue();
        File.Exists(Path.Combine(full, "Season 01", "S01E01 - Full.strm")).Should().BeTrue();
    }

    [Fact]
    public void DeduplicateSeries_EmptyHigherPriorityFolder_RemovedAndLowerPriorityKept()
    {
        var embyRoot = Path.Combine(_tempRoot, "empty_prio_emby");
        var emptyVikings = Path.Combine(embyRoot, "tv", "Vikings (2013) [tvdbid-260449] [EmbySeries-1]");
        var siloVikings = Path.Combine(embyRoot, "profiles", "silo", "tv", "Vikings (2013) [tvdbid-260449] [EmbySeries-2]");

        Directory.CreateDirectory(Path.Combine(emptyVikings, "Season 01"));
        Directory.CreateDirectory(Path.Combine(siloVikings, "Season 01"));
        File.WriteAllText(Path.Combine(siloVikings, "Season 01", "S01E01.strm"), "https://silo/vikings/e1");

        var config = new PluginConfiguration
        {
            StrmLibraryPath = embyRoot,
            StreamHubRootPath = string.Empty,
            DedupPriorityMode = "QualityLanguageFirst"
        };
        var profiles = new List<EmbyServerProfile>
        {
            new() { Id = "primary-emby", Name = "Primary Emby", Priority = 10, LibraryMode = ProfileLibraryMode.Shared, Enabled = true, EnableLibraryFederation = true },
            new() { Id = "silo", Name = "Silo", Priority = 30, LibraryMode = ProfileLibraryMode.Dedicated, Enabled = true, EnableLibraryFederation = true }
        };

        var summary = CrossSourceDeduplicator.Run(config, profiles, Array.Empty<string>(), Array.Empty<string>());

        summary.RemovedEmptyDirs.Should().Be(1);
        Directory.Exists(emptyVikings).Should().BeFalse();
        Directory.Exists(siloVikings).Should().BeTrue();
        File.Exists(Path.Combine(siloVikings, "Season 01", "S01E01.strm")).Should().BeTrue();
    }

    [Fact]
    public void EmbyNfoFormatter_WritesThumbAndFanartUrlsWithoutLocalDownloads()
    {
        var siloMovie = new Jellyfin.Plugin.Emby.Models.EmbyItemDto
        {
            Id = "movie-123",
            Name = "Test Movie",
            Type = "Movie",
            RemotePrimaryImageUrl = "https://img.example/poster.jpg",
            RemoteBackdropImageUrl = "https://img.example/backdrop.jpg"
        };

        var movieNfo = EmbyNfoFormatter.FormatMovieNfo(siloMovie, "https://silo.example", "srv-1");
        movieNfo.Should().Contain("<thumb aspect=\"poster\">https://img.example/poster.jpg</thumb>");
        movieNfo.Should().Contain("<fanart>");
        movieNfo.Should().Contain("<thumb>https://img.example/backdrop.jpg</thumb>");

        var embySeries = new Jellyfin.Plugin.Emby.Models.EmbyItemDto
        {
            Id = "series-456",
            Name = "Vikings",
            Type = "Series",
            ImageTags = new Dictionary<string, string> { ["Primary"] = "abc123" },
            BackdropImageTags = new List<string> { "bg999" }
        };

        var seriesNfo = EmbyNfoFormatter.FormatSeriesNfo(embySeries, "https://emby.example", "srv-2");
        seriesNfo.Should().Contain("<thumb aspect=\"poster\">https://emby.example/Items/series-456/Images/Primary?tag=abc123</thumb>");
        seriesNfo.Should().Contain("<thumb>https://emby.example/Items/series-456/Images/Backdrop/0?tag=bg999</thumb>");
    }

    [Fact]
    public void DeduplicateSeries_LocalTvWithRealVideoAndMergedStrm_RemovesOnlyStaleStrmAndSidecars()
    {
        var localTv = Path.Combine(_tempRoot, "local_tv_with_merged_strm");
        var seasonDir = Path.Combine(localTv, "Strongest Sage (2022)", "Season 01");
        Directory.CreateDirectory(seasonDir);

        var mkvPath = Path.Combine(seasonDir, "S01E01-Real.mkv");
        var strmPath = Path.Combine(seasonDir, "Strongest Sage (2022) - S01E01 - Ep1.strm");
        var nfoPath = Path.Combine(seasonDir, "Strongest Sage (2022) - S01E01 - Ep1.nfo");
        var thumbPath = Path.Combine(seasonDir, "Strongest Sage (2022) - S01E01 - Ep1-thumb.jpg");
        var ep2Strm = Path.Combine(seasonDir, "Strongest Sage (2022) - S01E02 - Ep2.strm");

        File.WriteAllText(mkvPath, "fake-mkv");
        File.WriteAllText(strmPath, "https://streamhub/ep1");
        File.WriteAllText(nfoPath, "<episodedetails />");
        File.WriteAllText(thumbPath, "jpg");
        File.WriteAllText(ep2Strm, "https://streamhub/ep2");

        var config = new PluginConfiguration
        {
            StrmLibraryPath = Path.Combine(_tempRoot, "empty_emby"),
            StreamHubRootPath = string.Empty
        };

        var summary = CrossSourceDeduplicator.Run(config, Array.Empty<EmbyServerProfile>(), Array.Empty<string>(), new[] { localTv });

        summary.RemovedEpisodes.Should().Be(1);
        File.Exists(mkvPath).Should().BeTrue();
        File.Exists(strmPath).Should().BeFalse();
        File.Exists(nfoPath).Should().BeFalse();
        File.Exists(thumbPath).Should().BeFalse();
        File.Exists(ep2Strm).Should().BeTrue();
    }
}

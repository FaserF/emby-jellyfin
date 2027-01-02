using System.Net;
using System.Text;
using FluentAssertions;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Jellyfin.Plugin.Emby.ScheduledTasks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class EmbyExclusionHardeningTests
{
    [Fact]
    public void ParseAndMatch_CommaTitles_WithSemicolonAndNewlineDelimiters()
    {
        var semiList = "Love, Victor; ONE PIECE (2023); MM!";
        var newlineList = "Love, Victor\nONE PIECE (2023)\nMM!";

        foreach (var list in new[] { semiList, newlineList })
        {
            MediaExclusionFilter.IsExcluded("Love, Victor", list, false).Should().BeTrue();
            MediaExclusionFilter.IsExcluded("Love Victor", list, false).Should().BeTrue();
            MediaExclusionFilter.IsExcluded("Love, Victor (2020) [tvdbid-378642] [EmbySeries-55]", list, false).Should().BeTrue();
            MediaExclusionFilter.IsExcluded("Love Story", list, false).Should().BeFalse();
            MediaExclusionFilter.IsExcluded("Victor Frankenstein", list, false).Should().BeFalse();
        }

        // Also works in comma-delimited list when normalized form is written without comma
        MediaExclusionFilter.IsExcluded("Love, Victor", "Love Victor, GTO", false).Should().BeTrue();
    }

    [Fact]
    public void IsExcluded_HandlesShortAndSpecialTokens_WithoutFalsePositives()
    {
        var exclusions = "ONE PIECE (2023); MM!; GTO; 50m2; #blackAF; O11CE; Nana";

        // Exact & normalized matches
        MediaExclusionFilter.IsExcluded("One Piece 2023", exclusions, false).Should().BeTrue();
        MediaExclusionFilter.IsExcluded("ONE PIECE (2023) [tvdbid-392276] [EmbySeries-1]", exclusions, false).Should().BeTrue();
        MediaExclusionFilter.IsExcluded("One Piece", exclusions, false, 2023).Should().BeTrue();
        MediaExclusionFilter.IsExcluded("One Piece", exclusions, false, 1999).Should().BeFalse();
        MediaExclusionFilter.IsExcluded("One Piece (1999)", exclusions, false).Should().BeFalse();

        MediaExclusionFilter.IsExcluded("MM!", exclusions, false).Should().BeTrue();
        MediaExclusionFilter.IsExcluded("MM! (2010) [tvdbid-195181]", exclusions, false).Should().BeTrue();
        MediaExclusionFilter.IsExcluded("GTO", exclusions, false).Should().BeTrue();
        MediaExclusionFilter.IsExcluded("GTO: Great Teacher Onizuka", exclusions, false).Should().BeTrue();
        MediaExclusionFilter.IsExcluded("50m2", exclusions, false).Should().BeTrue();
        MediaExclusionFilter.IsExcluded("50m² (2021)", exclusions, false).Should().BeTrue();
        MediaExclusionFilter.IsExcluded("#blackAF", exclusions, false).Should().BeTrue();
        MediaExclusionFilter.IsExcluded("Black AF (2020)", exclusions, false).Should().BeTrue();
        MediaExclusionFilter.IsExcluded("O11CE", exclusions, false).Should().BeTrue();
        MediaExclusionFilter.IsExcluded("O11ce (2017)", exclusions, false).Should().BeTrue();

        // Short tokens (<= 4 chars) must NEVER falsely exclude unrelated shows
        MediaExclusionFilter.IsExcluded("Summer Time Rendering", exclusions, false).Should().BeFalse();
        MediaExclusionFilter.IsExcluded("Hammer", exclusions, false).Should().BeFalse();
        MediaExclusionFilter.IsExcluded("Commando", exclusions, false).Should().BeFalse();
        MediaExclusionFilter.IsExcluded("35mm", exclusions, false).Should().BeFalse();
        MediaExclusionFilter.IsExcluded("Washington", exclusions, false).Should().BeFalse();
        MediaExclusionFilter.IsExcluded("Krypton", exclusions, false).Should().BeFalse();
        MediaExclusionFilter.IsExcluded("Banana Fish", exclusions, false).Should().BeFalse();
        MediaExclusionFilter.IsExcluded("Once Upon a Time", exclusions, false).Should().BeFalse();
    }

    [Fact]
    public void ContinuingStatus_NeverBypasses_ExcludedSeriesTitles()
    {
        var profile = new EmbyServerProfile
        {
            Name = "TestProfile",
            MinReleaseYear = 2020,
            ExcludedSeriesTitles = "ONE PIECE (2023); Love, Victor; GTO"
        };

        var continuingExcluded = new EmbyItemDto
        {
            Id = "100",
            Name = "ONE PIECE",
            ProductionYear = 2023,
            Status = "Continuing"
        };

        var continuingAllowed = new EmbyItemDto
        {
            Id = "101",
            Name = "One Piece",
            ProductionYear = 1999,
            Status = "Continuing"
        };

        profile.MatchesSeriesPolicy(continuingExcluded, null).Should().BeFalse();
        profile.MatchesSeriesYearFilter(continuingExcluded, null).Should().BeFalse();

        profile.MatchesSeriesPolicy(continuingAllowed, null).Should().BeTrue();
        profile.MatchesSeriesYearFilter(continuingAllowed, null).Should().BeTrue();
    }

    [Fact]
    public async Task PerformSyncAsync_PrunesGlobalAndProfileExclusions_EvenWhenServerIsOffline()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"emby-offline-prune-{Guid.NewGuid():N}");
        try
        {
            var profile = new EmbyServerProfile
            {
                Id = "offline-srv",
                Name = "OfflineSource",
                ServerUrl = "http://127.0.0.1:1",
                ApiKey = "test-token",
                Enabled = true,
                EnableLibraryFederation = true,
                MinReleaseYear = 2020,
                ExcludedSeriesTitles = "Love, Victor; MM!; GTO"
            };

            var config = new PluginConfiguration
            {
                StrmLibraryPath = tempRoot,
                EnableLibraryFederation = true,
                EnableMoviesFederation = true,
                EnableSeriesFederation = true,
                ExcludedSeriesTitles = "ONE PIECE (2023); #blackAF; 50m2; O11CE",
                ExcludedMovieTitles = "Bad Movie (2022)"
            };

            var (moviesDir, tvDir) = profile.GetStorageDirectories(tempRoot);
            Directory.CreateDirectory(moviesDir);
            Directory.CreateDirectory(tvDir);

            // Seed series directories (including Continuing status NFO on excluded shows)
            var excludedDirs = new[]
            {
                Path.Combine(tvDir, "Love, Victor (2020) [tvdbid-378642] [EmbySeries-1]"),
                Path.Combine(tvDir, "MM! (2010) [tvdbid-195181] [EmbySeries-2]"),
                Path.Combine(tvDir, "ONE PIECE (2023) [tvdbid-392276] [EmbySeries-3]"),
                Path.Combine(tvDir, "Black AF (2020) [tvdbid-378555] [EmbySeries-4]"),
                Path.Combine(tvDir, "50m2 (2021) [tvdbid-394534] [EmbySeries-5]"),
                Path.Combine(tvDir, "O11CE (2017) [tvdbid-326776] [EmbySeries-6]")
            };
            foreach (var d in excludedDirs)
            {
                Directory.CreateDirectory(d);
                File.WriteAllText(
                    Path.Combine(d, "tvshow.nfo"),
                    "<tvshow><status>Continuing</status></tvshow>",
                    new UTF8Encoding(false));
            }

            var keptSeriesDir = Path.Combine(tvDir, "Summer Time Rendering (2022) [tvdbid-401234] [EmbySeries-7]");
            Directory.CreateDirectory(keptSeriesDir);
            File.WriteAllText(Path.Combine(keptSeriesDir, "tvshow.nfo"), "<tvshow><title>Summer Time Rendering</title><year>2022</year></tvshow>", new UTF8Encoding(false));

            var excludedMovieDir = Path.Combine(moviesDir, "Bad Movie (2022) [tmdbid-111] [EmbyMovie-1]");
            var keptMovieDir = Path.Combine(moviesDir, "Good Movie (2024) [tmdbid-222] [EmbyMovie-2]");
            Directory.CreateDirectory(excludedMovieDir);
            Directory.CreateDirectory(keptMovieDir);

            using var http = new HttpClient(new OfflineStubHandler());
            using var client = new EmbyApiClient(http, NullLogger<EmbyApiClient>.Instance);

            var changes = await SyncEmbyLibraryTask.PerformSyncAsync(
                client,
                config,
                NullLogger<SyncEmbyLibraryTask>.Instance,
                progress: null,
                cancellationToken: CancellationToken.None,
                isManual: true,
                profile: profile);

            changes.Should().Be(7);
            profile.IsOnline.Should().BeFalse();

            foreach (var d in excludedDirs)
            {
                Directory.Exists(d).Should().BeFalse($"excluded series '{Path.GetFileName(d)}' must be pruned even while offline");
            }

            Directory.Exists(excludedMovieDir).Should().BeFalse();
            Directory.Exists(keptSeriesDir).Should().BeTrue();
            Directory.Exists(keptMovieDir).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void PruneLocalDirectories_PrunesExcludedTmdbIdsAndOriginalTitles()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"emby-id-orig-prune-{Guid.NewGuid():N}");
        var moviesDir = Path.Combine(tempRoot, "movies");
        var tvDir = Path.Combine(tempRoot, "tv");
        try
        {
            Directory.CreateDirectory(moviesDir);
            Directory.CreateDirectory(tvDir);

            // Matched by ExcludedTmdbIds via folder tag [tmdbid-820067]
            var movieByDirTag = Path.Combine(moviesDir, "Some Localized Title (2022) [tmdbid-820067] [EmbyMovie-1]");
            Directory.CreateDirectory(movieByDirTag);

            // Matched by ExcludedTmdbIds via movie.nfo <tmdbid>
            var movieByNfoId = Path.Combine(moviesDir, "Another Title (2023) [EmbyMovie-2]");
            Directory.CreateDirectory(movieByNfoId);
            File.WriteAllText(
                Path.Combine(movieByNfoId, "movie.nfo"),
                "<movie><title>Another Title</title><tmdbid>1153706</tmdbid></movie>",
                new UTF8Encoding(false));

            // Matched by OriginalTitle via movie.nfo <originaltitle>
            var movieByOriginalTitle = Path.Combine(moviesDir, "Die Fuenflinge (2022) [tmdbid-999999] [EmbyMovie-3]");
            Directory.CreateDirectory(movieByOriginalTitle);
            File.WriteAllText(
                Path.Combine(movieByOriginalTitle, "movie.nfo"),
                "<movie><title>Die Fuenflinge</title><originaltitle>Eiga Go-Toubun no Hanayome</originaltitle><tmdbid>999999</tmdbid></movie>",
                new UTF8Encoding(false));

            // Matched by OriginalTitle via tvshow.nfo <originaltitle>
            var seriesByOriginalTitle = Path.Combine(tvDir, "Localized Show (2019) [tvdbid-12345] [EmbySeries-1]");
            Directory.CreateDirectory(seriesByOriginalTitle);
            File.WriteAllText(
                Path.Combine(seriesByOriginalTitle, "tvshow.nfo"),
                "<tvshow><title>Localized Show</title><originaltitle>Go-toubun no Hanayome</originaltitle><status>Continuing</status></tvshow>",
                new UTF8Encoding(false));

            // Unrelated movie must be preserved
            var keptMovie = Path.Combine(moviesDir, "Your Name (2016) [tmdbid-372058] [EmbyMovie-4]");
            Directory.CreateDirectory(keptMovie);
            File.WriteAllText(
                Path.Combine(keptMovie, "movie.nfo"),
                "<movie><title>Your Name</title><originaltitle>Kimi no Na wa.</originaltitle><tmdbid>372058</tmdbid></movie>",
                new UTF8Encoding(false));

            var config = new PluginConfiguration
            {
                ExcludedTmdbIds = "820067,1153706",
                ExcludedMovieTitles = "The Quintessential Quintuplets;Go-Toubun no Hanayome",
                ExcludedSeriesTitles = "Go-Toubun no Hanayome"
            };

            var removed = EmbyLocalExclusionPruner.PruneLocalDirectories(moviesDir, tvDir, config, profile: null);

            removed.Should().Be(4);
            Directory.Exists(movieByDirTag).Should().BeFalse();
            Directory.Exists(movieByNfoId).Should().BeFalse();
            Directory.Exists(movieByOriginalTitle).Should().BeFalse();
            Directory.Exists(seriesByOriginalTitle).Should().BeFalse();
            Directory.Exists(keptMovie).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void MatchesSeriesPolicy_BlocksByOriginalTitle_AndQuintupletsVariants()
    {
        var profile = new EmbyServerProfile
        {
            Name = "TestProfile",
            ExcludedSeriesTitles = "Go-Toubun no Hanayome"
        };

        var series = new EmbyItemDto
        {
            Id = "200",
            Name = "Die Fuenflinge",
            OriginalTitle = "Go-toubun no Hanayome",
            ProductionYear = 2019,
            Status = "Continuing"
        };

        profile.MatchesSeriesPolicy(series, null).Should().BeFalse();
        profile.MatchesSeriesYearFilter(series, null).Should().BeFalse();

        MediaExclusionFilter.IsExcluded("The Quintessential Quintuplets Movie (2022) [tmdbid-820067]", "The Quintessential Quintuplets", false, 2022).Should().BeTrue();
        MediaExclusionFilter.IsExcluded("The Quintessential Quintuplets ~ (2023) [tmdbid-1153706]", "The Quintessential Quintuplets", false, 2023).Should().BeTrue();
        MediaExclusionFilter.IsExcluded("Eiga Go-Toubun no Hanayome", "Go-Toubun no Hanayome", false, 2022).Should().BeTrue();
    }

    [Fact]
    public void MinReleaseYear_IsInclusive()
    {
        var profile = new EmbyServerProfile
        {
            Name = "TestProfile",
            MinReleaseYear = 2002
        };

        profile.MatchesYearFilter(2001).Should().BeFalse();
        profile.MatchesYearFilter(2002).Should().BeTrue();
        profile.MatchesYearFilter(2003).Should().BeTrue();

        var s2001 = new EmbyItemDto { Id = "1", Name = "Old Show", ProductionYear = 2001 };
        var s2002 = new EmbyItemDto { Id = "2", Name = "Boundary Show", ProductionYear = 2002 };
        var s2003 = new EmbyItemDto { Id = "3", Name = "Newer Show", ProductionYear = 2003 };

        profile.MatchesSeriesYearFilter(s2001, null).Should().BeFalse();
        profile.MatchesSeriesYearFilter(s2002, null).Should().BeTrue();
        profile.MatchesSeriesYearFilter(s2003, null).Should().BeTrue();
    }

    [Fact]
    public void PruneLocalDirectories_HonorsBypassYearFilterTmdbIds_ForMoviesAndSeries()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"emby-bypass-{Guid.NewGuid():N}");
        var moviesDir = Path.Combine(tempRoot, "movies");
        var tvDir = Path.Combine(tempRoot, "tv");
        Directory.CreateDirectory(moviesDir);
        Directory.CreateDirectory(tvDir);

        try
        {
            var bypassedMovie = Path.Combine(moviesDir, "Harry Potter und der Stein der Weisen (2001) [tmdbid-671] [EmbyMovie-1]");
            Directory.CreateDirectory(bypassedMovie);
            File.WriteAllText(Path.Combine(bypassedMovie, "movie.nfo"), "<movie><title>Harry Potter 1</title><year>2001</year><tmdbid>671</tmdbid></movie>", new UTF8Encoding(false));

            var oldMovie = Path.Combine(moviesDir, "Random Old Film (1999) [tmdbid-999] [EmbyMovie-2]");
            Directory.CreateDirectory(oldMovie);
            File.WriteAllText(Path.Combine(oldMovie, "movie.nfo"), "<movie><title>Random Old Film</title><year>1999</year><tmdbid>999</tmdbid></movie>", new UTF8Encoding(false));

            var bypassedSeries = Path.Combine(tvDir, "Classic Mini (1998) [EmbySeries-3]");
            Directory.CreateDirectory(bypassedSeries);
            File.WriteAllText(Path.Combine(bypassedSeries, "tvshow.nfo"), "<tvshow><title>Classic Mini</title><year>1998</year><uniqueid type=\"tmdb\">4242</uniqueid></tvshow>", new UTF8Encoding(false));

            var oldSeries = Path.Combine(tvDir, "Old Show (1996) [tvdbid-76876] [EmbySeries-4]");
            Directory.CreateDirectory(oldSeries);
            File.WriteAllText(Path.Combine(oldSeries, "tvshow.nfo"), "<tvshow><title>Old Show</title><year>1996</year></tvshow>", new UTF8Encoding(false));

            var profile = new EmbyServerProfile
            {
                Name = "Primary Emby",
                MinReleaseYear = 2002,
                BypassYearFilterTmdbIds = "671, 4242"
            };

            var dto = new EmbyItemDto
            {
                Id = "3",
                Name = "Classic Mini",
                ProductionYear = 1998,
                ProviderIds = new Dictionary<string, string> { { "Tmdb", "4242" } }
            };
            profile.MatchesSeriesYearFilter(dto, null).Should().BeTrue();

            var removed = EmbyLocalExclusionPruner.PruneLocalDirectories(moviesDir, tvDir, new PluginConfiguration(), profile);
            removed.Should().Be(2);
            Directory.Exists(bypassedMovie).Should().BeTrue();
            Directory.Exists(bypassedSeries).Should().BeTrue();
            Directory.Exists(oldMovie).Should().BeFalse();
            Directory.Exists(oldSeries).Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class OfflineStubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}

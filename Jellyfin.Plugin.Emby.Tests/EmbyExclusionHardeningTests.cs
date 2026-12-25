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

    private sealed class OfflineStubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}

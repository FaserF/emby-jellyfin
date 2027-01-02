using FluentAssertions;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Jellyfin.Plugin.Emby.Services;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class MultiServerConfigTests
{
    [Fact]
    public void DefaultSyncMode_ShouldBeStrm()
    {
        var config = new PluginConfiguration();
        config.DefaultSyncMode.Should().Be(EmbySyncMode.Strm);
        config.GetEffectiveSyncMode().Should().Be(EmbySyncMode.Strm);
        config.MaxConcurrentDownloads.Should().Be(2);
        config.AutoRemoveStrmOnDownload.Should().BeTrue();
    }

    [Fact]
    public void GetEffectiveServerProfiles_ShouldMigrateLegacySingleServerConfig()
    {
        var config = new PluginConfiguration
        {
            EmbyServerUrl = "https://emby.legacy.example.com/",
            EmbyUsername = "fabian",
            EmbyApiKey = "tok_123",
            EmbyUserId = "uid_1"
        };

        var profiles = config.GetEffectiveServerProfiles();
        profiles.Should().HaveCount(1);
        profiles[0].Id.Should().Be("default");
        profiles[0].ServerUrl.Should().Be("https://emby.legacy.example.com");
        profiles[0].ApiKey.Should().Be("tok_123");
        profiles[0].SyncMode.Should().Be(EmbySyncMode.Strm);
    }

    [Fact]
    public void GetEffectiveServerProfiles_ShouldOrderByPriorityAndFilterDisabled()
    {
        var config = new PluginConfiguration
        {
            DefaultSyncMode = EmbySyncMode.Strm,
            ServerProfiles = new List<EmbyServerProfile>
            {
                new() { Id = "s2", Name = "Secondary", Priority = 20, ServerUrl = "https://s2.example.com", Enabled = true, SyncMode = EmbySyncMode.FullDownload },
                new() { Id = "s3", Name = "Disabled", Priority = 1, ServerUrl = "https://s3.example.com", Enabled = false },
                new() { Id = "s1", Name = "Primary", Priority = 5, ServerUrl = "https://s1.example.com", Enabled = true }
            }
        };

        var profiles = config.GetEffectiveServerProfiles();
        profiles.Should().HaveCount(2);
        profiles[0].Id.Should().Be("s1");
        profiles[1].Id.Should().Be("s2");
        config.GetEffectiveSyncMode(profiles[0]).Should().Be(EmbySyncMode.Strm);
        config.GetEffectiveSyncMode(profiles[1]).Should().Be(EmbySyncMode.FullDownload);
    }

    [Fact]
    public void MatchesExternalId_ShouldMatchTmdbTvdbOrImdb()
    {
        var item = new EmbyItemDto
        {
            ProviderIds = new Dictionary<string, string>
            {
                ["Tmdb"] = "27205",
                ["Imdb"] = "tt1375666"
            }
        };

        EmbyMultiServerCoordinator.MatchesExternalId(item, "27205", null, null).Should().BeTrue();
        EmbyMultiServerCoordinator.MatchesExternalId(item, null, null, "tt1375666").Should().BeTrue();
        EmbyMultiServerCoordinator.MatchesExternalId(item, "99999", null, null).Should().BeFalse();
    }

    [Fact]
    public void ResolveProfileForItem_ShouldMatchMergeIntoMainAndDisabledProfilesByPathSlug()
    {
        var config = new PluginConfiguration
        {
            ServerProfiles = new List<EmbyServerProfile>
            {
                new() { Id = "primary-emby", Name = "Primary Emby", Priority = 10, LibraryMode = ProfileLibraryMode.Dedicated, Enabled = true },
                new() { Id = "blessed-media", Name = "Blessed Media", Priority = 20, LibraryMode = ProfileLibraryMode.MergeIntoMain, Enabled = true },
                new() { Id = "voidmedia", Name = "VoidMedia", Priority = 30, LibraryMode = ProfileLibraryMode.MergeIntoMain, Enabled = false }
            }
        };

        var factory = new Moq.Mock<IHttpClientFactory>();
        var coordinator = new EmbyMultiServerCoordinator(
            factory.Object,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EmbyMultiServerCoordinator>.Instance,
            () => config);

        coordinator.ResolveProfileForItem("/data/emby/profiles/blessed-media/tv/Show/Season 01/S01E01.strm")?.Id
            .Should().Be("blessed-media");
        coordinator.ResolveProfileForItem("/data/emby/profiles/voidmedia/tv/Show/Season 01/S01E01.strm")?.Id
            .Should().Be("voidmedia");
        coordinator.ResolveProfileForItem("/data/emby/profiles/removed-server/tv/Show/Season 01/S01E01.strm")
            .Should().BeNull();
        coordinator.ResolveProfileForItem("/data/emby/tv/SharedShow/Season 01/S01E01.strm")?.Id
            .Should().Be("primary-emby");
    }

    [Fact]
    public void ResolveProfileForItem_ShouldGuardSharedSiloServerIdCollisions()
    {
        const string sharedServerId = "b2d9e6c9-1237-5add-a687-5dae547ece33";
        var config = new PluginConfiguration
        {
            ServerProfiles = new List<EmbyServerProfile>
            {
                new() { Id = "eris", Name = "Eris", Priority = 20, ServerType = RemoteServerType.Silo, LibraryMode = ProfileLibraryMode.Dedicated, ServerUrl = "https://eris.example.org", ServerId = sharedServerId, Enabled = true },
                new() { Id = "silo-saiflix", Name = "Silo", Priority = 30, ServerType = RemoteServerType.Silo, LibraryMode = ProfileLibraryMode.Dedicated, ServerUrl = "https://silo.example.icu", ServerId = sharedServerId, Enabled = true }
            }
        };

        var factory = new Moq.Mock<IHttpClientFactory>();
        var coordinator = new EmbyMultiServerCoordinator(
            factory.Object,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EmbyMultiServerCoordinator>.Instance,
            () => config);

        // Without path/shortcut hint, ambiguous ServerId must return null (no cross-routing).
        coordinator.ResolveProfileForItem(null, serverId: sharedServerId).Should().BeNull();
        // Path slug and ?profileId= shortcut disambiguate cleanly.
        coordinator.ResolveProfileForItem("/data/emby/profiles/eris/movies/Test/Test.strm", serverId: sharedServerId)?.Id.Should().Be("eris");
        coordinator.ResolveProfileForItem(null, serverId: sharedServerId, shortcutPath: "https://stream.example.com/api/embyPlugin/stream/movie-tmdb-1/stream.mkv?profileId=silo-saiflix")?.Id.Should().Be("silo-saiflix");
        coordinator.ResolveProfileForItem(null, serverId: sharedServerId, shortcutPath: "https://eris.example.org/api/v2/watch/movie-tmdb-1")?.Id.Should().Be("eris");
    }

    [Fact]
    public void EmbyNfoFormatter_ShouldEmitSiloWebUrlsWhenServerTypeIsSilo()
    {
        var movie = new EmbyItemDto { Id = "movie-tmdb-1003596", Name = "Avengers: Doomsday", ProductionYear = 2026 };
        var siloMovieNfo = Common.EmbyNfoFormatter.FormatMovieNfo(movie, "https://eris.example.org", "srv-1", "Eris", serverType: RemoteServerType.Silo);
        siloMovieNfo.Should().Contain("<website>https://eris.example.org/item/movie-tmdb-1003596</website>");
        siloMovieNfo.Should().NotContain("/web/index.html#!/item");

        var embyMovieNfo = Common.EmbyNfoFormatter.FormatMovieNfo(movie, "https://emby.example.org", "srv-2", "Emby");
        embyMovieNfo.Should().Contain("<website>https://emby.example.org/web/index.html#!/item?id=movie-tmdb-1003596&amp;serverId=srv-2</website>");

        var series = new EmbyItemDto { Id = "series-tvdb-433637", Name = "Harry Potter", ProductionYear = 2026 };
        var siloSeriesNfo = Common.EmbyNfoFormatter.FormatSeriesNfo(series, "https://eris.example.org", "srv-1", "Eris", serverType: RemoteServerType.Silo);
        siloSeriesNfo.Should().Contain("<website>https://eris.example.org/item/series-tvdb-433637</website>");
    }

    [Fact]
    public void CrossSourceDeduplicator_ShouldIgnoreTrailersAndUpgradeLowerQualityStrmEpisodes()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "emby-dedup-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var localMovies = Path.Combine(tmp, "local", "movies");
            var localTv = Path.Combine(tmp, "local", "tv");
            var erisMovies = Path.Combine(tmp, "emby", "profiles", "eris", "movies");
            var erisTv = Path.Combine(tmp, "emby", "profiles", "eris", "tv");
            Directory.CreateDirectory(Path.Combine(localMovies, "Avengers - Doomsday (2026)"));
            File.WriteAllText(Path.Combine(localMovies, "Avengers - Doomsday (2026)", "Avengers Doomsday (2026)-trailer.strm"), "https://yt/trailer");

            var erisMovieDir = Path.Combine(erisMovies, "Avengers Doomsday (2026) [tmdbid-1003596] [EmbyMovie-movie-tmdb-1003596]");
            Directory.CreateDirectory(erisMovieDir);
            File.WriteAllText(Path.Combine(erisMovieDir, "movie.strm"), "https://eris/stream.mkv?profileId=eris");
            File.WriteAllText(Path.Combine(erisMovieDir, "movie.nfo"), "<movie><title>Avengers: Doomsday</title><tmdbid>1003596</tmdbid><fileinfo><streamdetails><video><height>2160</height></video><audio><language>en</language></audio></streamdetails></fileinfo></movie>");

            // Local TV has only S01E03.strm (low/unknown quality) for Harry Potter
            var localHpS1 = Path.Combine(localTv, "Harry Potter (2026)", "Season 01");
            Directory.CreateDirectory(localHpS1);
            File.WriteAllText(Path.Combine(localHpS1, "Harry Potter - S01E03.strm"), "https://dexter/e3");
            File.WriteAllText(Path.Combine(localHpS1, "Harry Potter - S01E03.nfo"), "<episodedetails><title>E3</title></episodedetails>");

            // Eris has S01E01 (2160p) + S01E02 (2160p) + higher-quality S01E03 (2160p EN)
            var erisHpS1 = Path.Combine(erisTv, "Harry Potter (2026) [tvdbid-433637]", "Season 01");
            Directory.CreateDirectory(erisHpS1);
            File.WriteAllText(Path.Combine(erisHpS1, "Harry Potter - S01E01.strm"), "https://eris/e1");
            File.WriteAllText(Path.Combine(erisHpS1, "Harry Potter - S01E01.nfo"), "<episodedetails><fileinfo><streamdetails><video><height>2160</height></video><audio><language>en</language></audio></streamdetails></fileinfo></episodedetails>");
            File.WriteAllText(Path.Combine(erisHpS1, "Harry Potter - S01E03.strm"), "https://eris/e3-4k");
            File.WriteAllText(Path.Combine(erisHpS1, "Harry Potter - S01E03.nfo"), "<episodedetails><fileinfo><streamdetails><video><height>2160</height></video><audio><language>en</language></audio></streamdetails></fileinfo></episodedetails>");

            var cfg = new PluginConfiguration { StrmLibraryPath = Path.Combine(tmp, "emby"), StreamHubRootPath = Path.Combine(tmp, "hub"), DedupPriorityMode = "QualityLanguageFirst" };
            var profiles = new List<EmbyServerProfile> { new() { Id = "eris", Name = "Eris", Priority = 20, LibraryMode = ProfileLibraryMode.Dedicated, Enabled = true, EnableLibraryFederation = true } };
            var summary = Common.CrossSourceDeduplicator.Run(cfg, profiles, new[] { localMovies }, new[] { localTv });

            // Trailer-only local Doomsday must NOT delete Eris's real 2160p movie.
            Directory.Exists(erisMovieDir).Should().BeTrue();
            summary.RemovedMovies.Should().Be(0);
            // Harry Potter S01E01 must be gap-filled AND S01E03 upgraded to Eris 2160p.
            File.Exists(Path.Combine(localHpS1, "Harry Potter - S01E01.strm")).Should().BeTrue();
            File.ReadAllText(Path.Combine(localHpS1, "Harry Potter - S01E03.strm")).Should().Be("https://eris/e3-4k");
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void CrossSourceDeduplicator_ShouldIgnoreNestedTrackTitlesAndConflictingStrongIds()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "emby-dedup-track-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var erisMovies = Path.Combine(tmp, "emby", "profiles", "eris", "movies");
            var m1 = Path.Combine(erisMovies, "Mayday (2026) [tmdbid-1137844]");
            var m2 = Path.Combine(erisMovies, "Shang-Chi (2021) [tmdbid-566525]");
            Directory.CreateDirectory(m1);
            Directory.CreateDirectory(m2);
            File.WriteAllText(Path.Combine(m1, "m1.strm"), "https://eris/1");
            File.WriteAllText(Path.Combine(m1, "movie.nfo"), "<movie><title>Mayday</title><tmdbid>1137844</tmdbid><fileinfo><streamdetails><audio><language>en</language><title>ATSC A/52B</title></audio><subtitle><language>en</language><title>SUBRIP</title></subtitle></streamdetails></fileinfo></movie>");
            File.WriteAllText(Path.Combine(m2, "m2.strm"), "https://eris/2");
            File.WriteAllText(Path.Combine(m2, "movie.nfo"), "<movie><title>Shang-Chi</title><tmdbid>566525</tmdbid><fileinfo><streamdetails><video><height>2160</height></video><audio><language>en</language><title>ATSC A/52B</title></audio><subtitle><language>en</language><title>SUBRIP</title></subtitle></streamdetails></fileinfo></movie>");

            var keys1 = Common.CrossSourceDeduplicator.ExtractIdentityKeys(m1, isMovie: true);
            keys1.Should().NotContain(k => k.Contains("subrip", StringComparison.OrdinalIgnoreCase));
            keys1.Should().NotContain(k => k.Contains("atsc", StringComparison.OrdinalIgnoreCase));

            var cfg = new PluginConfiguration { StrmLibraryPath = Path.Combine(tmp, "emby"), StreamHubRootPath = Path.Combine(tmp, "hub"), DedupPriorityMode = "QualityLanguageFirst" };
            var profiles = new List<EmbyServerProfile> { new() { Id = "eris", Name = "Eris", Priority = 20, LibraryMode = ProfileLibraryMode.Dedicated, Enabled = true, EnableLibraryFederation = true } };
            var summary = Common.CrossSourceDeduplicator.Run(cfg, profiles, Array.Empty<string>(), Array.Empty<string>());

            summary.RemovedMovies.Should().Be(0);
            Directory.Exists(m1).Should().BeTrue();
            Directory.Exists(m2).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }
}

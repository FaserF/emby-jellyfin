using FluentAssertions;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Providers;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class EmbyMetadataProviderFixesTests
{
    private static PluginConfiguration CreateTestConfig() => new()
    {
        ServerProfiles = new List<EmbyServerProfile>
        {
            new()
            {
                Id = "primary-emby",
                Name = "Primary",
                Priority = 1,
                ServerUrl = "https://primary.example.com",
                Enabled = true,
                LibraryMode = ProfileLibraryMode.Dedicated
            },
            new()
            {
                Id = "blessed-media",
                Name = "Blessed Media",
                Priority = 2,
                ServerUrl = "https://blessed.example.com",
                Enabled = true,
                LibraryMode = ProfileLibraryMode.Dedicated
            },
            new()
            {
                Id = "disabled-srv",
                Name = "Disabled Server",
                Priority = 3,
                ServerUrl = "https://disabled.example.com",
                Enabled = false,
                LibraryMode = ProfileLibraryMode.Dedicated
            }
        }
    };

    [Fact]
    public void ResolveProfileForPath_MatchesBlessedMediaProfile()
    {
        var config = CreateTestConfig();
        var path = "/data/emby/profiles/blessed-media/tv/NIPPON SANGOKU (2026) [EmbySeries-48a5d39d]/Season 01/S01E02 - Toryumon [EmbyEpisode-bc67267b].strm";

        var profile = EmbyMetadataMapper.ResolveProfileForPath(path, out var isBlocked, config);

        isBlocked.Should().BeFalse();
        profile.Should().NotBeNull();
        profile!.Id.Should().Be("blessed-media");
    }

    [Fact]
    public void ResolveProfileForPath_BlocksDisabledProfile()
    {
        var config = CreateTestConfig();
        var path = "/data/emby/profiles/disabled-srv/tv/Some Show/Season 01/S01E01 [EmbyEpisode-123].strm";

        var profile = EmbyMetadataMapper.ResolveProfileForPath(path, out var isBlocked, config);

        isBlocked.Should().BeTrue();
        profile.Should().BeNull();
    }

    [Fact]
    public void ResolveProfileForPath_BlocksUnknownProfileSegment()
    {
        var config = CreateTestConfig();
        var path = "/data/emby/profiles/ghost-profile/tv/Some Show/Season 01/S01E01 [EmbyEpisode-123].strm";

        var profile = EmbyMetadataMapper.ResolveProfileForPath(path, out var isBlocked, config);

        isBlocked.Should().BeTrue();
        profile.Should().BeNull();
    }

    [Fact]
    public void ResolveProfileForPath_FallsBackForLegacySharedPath()
    {
        var config = CreateTestConfig();
        var path = "/data/emby/tv/Legacy Show/Season 01/S01E01 [EmbyEpisode-abc].strm";

        var profile = EmbyMetadataMapper.ResolveProfileForPath(path, out var isBlocked, config);

        isBlocked.Should().BeFalse();
        profile.Should().NotBeNull();
        profile!.Id.Should().Be("primary-emby");
    }

    [Fact]
    public async Task EmbyLocalSeriesProvider_ParsesNipponSangokuTvShowNfoWithoutLocking()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"emby-local-nfo-{Guid.NewGuid():N}");
        var showDir = Path.Combine(tempDir, "emby", "profiles", "blessed-media", "tv", "NIPPON SANGOKU (2026) [tvdbid-473228] [EmbySeries-48a5d39d]");
        Directory.CreateDirectory(showDir);
        try
        {
            var nfoPath = Path.Combine(showDir, "tvshow.nfo");
            await File.WriteAllTextAsync(nfoPath, """
                <?xml version="1.0" encoding="utf-8" standalone="yes"?>
                <tvshow>
                  <title>NIPPON SANGOKU: The Three Nations of the Crimson Sun</title>
                  <year>2026</year>
                  <plot>A revolution sparked by nuclear war leads to the Sangoku era.</plot>
                  <lockdata>true</lockdata>
                  <tvdbid>473228</tvdbid>
                  <uniqueid type="tvdb" default="true">473228</uniqueid>
                  <tmdbid>312474</tmdbid>
                  <uniqueid type="tmdb">312474</uniqueid>
                  <imdb_id>tt40548519</imdb_id>
                  <uniqueid type="imdb">tt40548519</uniqueid>
                  <uniqueid type="EmbySeries">48a5d39d3d951242b6bb2be9cce00070</uniqueid>
                </tvshow>
                """, TestContext.Current.CancellationToken);

            var provider = new EmbyLocalSeriesProvider(NullLogger<EmbyLocalSeriesProvider>.Instance);
            var result = await provider.GetMetadata(new ItemInfo(new Series { Path = showDir }), null!, TestContext.Current.CancellationToken);

            result.HasMetadata.Should().BeTrue();
            result.Item.Should().NotBeNull();
            result.Item.Name.Should().Be("NIPPON SANGOKU: The Three Nations of the Crimson Sun");
            result.Item.Overview.Should().Contain("Sangoku era");
            result.Item.ProductionYear.Should().Be(2026);
            result.Item.IsLocked.Should().BeFalse();
            result.Item.GetProviderId(MetadataProvider.Tvdb).Should().Be("473228");
            result.Item.GetProviderId(MetadataProvider.Tmdb).Should().Be("312474");
            result.Item.GetProviderId(MetadataProvider.Imdb).Should().Be("tt40548519");
            result.Item.GetProviderId(EmbyIdKeys.Series).Should().Be("48a5d39d3d951242b6bb2be9cce00070");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task EmbyLocalEpisodeProvider_ParsesNipponSangokuEpisodeNfoAndCleansTitle()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"emby-local-ep-{Guid.NewGuid():N}");
        var seasonDir = Path.Combine(tempDir, "emby", "profiles", "blessed-media", "tv", "NIPPON SANGOKU [EmbySeries-48a5d39d]", "Season 01");
        Directory.CreateDirectory(seasonDir);
        try
        {
            var strmPath = Path.Combine(seasonDir, "S01E02 - Toryumon [EmbyEpisode-bc67267b53711c110bb326eafce65296].strm");
            var nfoPath = Path.ChangeExtension(strmPath, ".nfo");
            await File.WriteAllTextAsync(strmPath, "https://stream.example.com/api/embyPlugin/stream/bc67267b/stream.mkv?profileId=blessed-media", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(nfoPath, """
                <?xml version="1.0" encoding="utf-8" standalone="yes"?>
                <episodedetails>
                  <title>S01E02 - Toryumon</title>
                  <plot>Aoteru travels to Osaka to take the exam given by Mitsuhide Ryumon.</plot>
                  <lockdata>true</lockdata>
                  <aired>2026-04-12</aired>
                  <uniqueid type="tvdb" default="true">11580610</uniqueid>
                  <uniqueid type="tmdb">6889810</uniqueid>
                  <uniqueid type="EmbyEpisode">bc67267b53711c110bb326eafce65296</uniqueid>
                </episodedetails>
                """, TestContext.Current.CancellationToken);

            var provider = new EmbyLocalEpisodeProvider(NullLogger<EmbyLocalEpisodeProvider>.Instance);
            var result = await provider.GetMetadata(new ItemInfo(new Episode { Path = strmPath }), null!, TestContext.Current.CancellationToken);

            result.HasMetadata.Should().BeTrue();
            result.Item.Should().NotBeNull();
            result.Item.Name.Should().Be("Toryumon");
            result.Item.ParentIndexNumber.Should().Be(1);
            result.Item.IndexNumber.Should().Be(2);
            result.Item.Overview.Should().Contain("Mitsuhide Ryumon");
            result.Item.ProductionYear.Should().Be(2026);
            result.Item.IsLocked.Should().BeFalse();
            result.Item.GetProviderId(MetadataProvider.Tvdb).Should().Be("11580610");
            result.Item.GetProviderId(MetadataProvider.Tmdb).Should().Be("6889810");
            result.Item.GetProviderId(EmbyIdKeys.Episode).Should().Be("bc67267b53711c110bb326eafce65296");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task EmbyLocalEpisodeProvider_IgnoresAnimeKaiGapFillAndNonEmbyPaths()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"emby-local-skip-{Guid.NewGuid():N}");
        var seasonDir = Path.Combine(tempDir, "emby", "profiles", "blessed-media", "tv", "Blue Box [EmbySeries-123]", "Season 02");
        Directory.CreateDirectory(seasonDir);
        try
        {
            var fillStrm = Path.Combine(seasonDir, "Blue Box - S02E10 [AnimeKai-Fill].strm");
            await File.WriteAllTextAsync(fillStrm, "http://127.0.0.1:8096/AnimeKai/Stream/123.mkv", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.ChangeExtension(fillStrm, ".nfo"), "<episodedetails><title>Fill</title></episodedetails>", TestContext.Current.CancellationToken);

            var dubStrm = Path.Combine(seasonDir, "Blue Box - S02E01 [AnimeKai-EN-Dub].strm");
            await File.WriteAllTextAsync(dubStrm, "http://127.0.0.1:8096/AnimeKai/Stream/456.mkv", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.ChangeExtension(dubStrm, ".nfo"), "<episodedetails><title>Dub</title></episodedetails>", TestContext.Current.CancellationToken);

            var regularMkv = Path.Combine(tempDir, "tv", "Some Show", "Season 01", "S01E01.mkv");
            Directory.CreateDirectory(Path.GetDirectoryName(regularMkv)!);
            await File.WriteAllTextAsync(regularMkv, "stub", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.ChangeExtension(regularMkv, ".nfo"), "<episodedetails><title>Local</title></episodedetails>", TestContext.Current.CancellationToken);

            var provider = new EmbyLocalEpisodeProvider(NullLogger<EmbyLocalEpisodeProvider>.Instance);

            (await provider.GetMetadata(new ItemInfo(new Episode { Path = fillStrm }), null!, TestContext.Current.CancellationToken)).HasMetadata.Should().BeFalse();
            (await provider.GetMetadata(new ItemInfo(new Episode { Path = dubStrm }), null!, TestContext.Current.CancellationToken)).HasMetadata.Should().BeFalse();
            (await provider.GetMetadata(new ItemInfo(new Episode { Path = regularMkv }), null!, TestContext.Current.CancellationToken)).HasMetadata.Should().BeFalse();
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}

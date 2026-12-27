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
}

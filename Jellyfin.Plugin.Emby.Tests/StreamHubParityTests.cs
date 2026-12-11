using FluentAssertions;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Jellyfin.Plugin.Emby.Providers;
using Jellyfin.Plugin.Emby.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class StreamHubParityTests
{
    [Fact]
    public void MapEmbyChaptersToSegments_ShouldMapIntroOutroAndRecap()
    {
        var itemId = Guid.NewGuid();
        var chapters = new List<EmbyChapterDto>
        {
            new() { StartPositionTicks = 10_000_000, MarkerType = "IntroStart" },
            new() { StartPositionTicks = 900_000_000, MarkerType = "IntroEnd" },
            new() { StartPositionTicks = 1_200_000_000, Name = "Recap" },
            new() { StartPositionTicks = 1_800_000_000, MarkerType = "CreditsStart" }
        };

        var segments = EmbyMediaSegmentProvider.MapEmbyChaptersToSegments(itemId, chapters, 2_000_000_000);
        segments.Should().HaveCount(3);
        segments.Should().Contain(s => s.Type == MediaSegmentType.Intro && s.StartTicks == 10_000_000 && s.EndTicks == 900_000_000);
        segments.Should().Contain(s => s.Type == MediaSegmentType.Recap && s.StartTicks == 1_200_000_000);
        segments.Should().Contain(s => s.Type == MediaSegmentType.Outro && s.StartTicks == 1_800_000_000 && s.EndTicks == 2_000_000_000);
    }

    [Fact]
    public void FormatEpisodeNfo_ShouldIncludeValidInlineSpecialsAndStripZeroTags()
    {
        var ep = new EmbyItemDto
        {
            Id = "ep_sp1",
            Name = "OVA Special",
            ParentIndexNumber = 0,
            IndexNumber = 1,
            AirsBeforeSeasonNumber = 2,
            AirsBeforeEpisodeNumber = 5,
            AirsAfterSeasonNumber = 0
        };

        var nfo = EmbyNfoFormatter.FormatEpisodeNfo(ep);
        nfo.Should().Contain("<airsbefore_season>2</airsbefore_season>");
        nfo.Should().Contain("<airsbefore_episode>5</airsbefore_episode>");
        nfo.Should().NotContain("<airsafter_season>");
    }

    [Fact]
    public void EmbyStoragePathResolver_ShouldDetectRemoteMountAndOffload()
    {
        var resolver = new EmbyStoragePathResolver(() => new List<EmbyMountEntry>
        {
            new("gdrive:", "/data/cloud_pool", "fuse.rclone", false)
        });

        var cfg = new PluginConfiguration { EnableSymlink = true };
        var res = resolver.Resolve(cfg, "/data/cloud_pool/emby");
        res.UseSymlink.Should().BeTrue();
        res.DetectionMode.Should().Contain("Remote/Union");
    }

    [Fact]
    public void NewznabIndexer_ShouldBuildCapsAndSyntheticNzb()
    {
        var factory = new Mock<IHttpClientFactory>();
        var coord = new EmbyMultiServerCoordinator(factory.Object, NullLoggerFactory.Instance, NullLogger<EmbyMultiServerCoordinator>.Instance);
        var indexer = new EmbyNewznabIndexerService(factory.Object, NullLoggerFactory.Instance, coord);

        indexer.BuildCapsXml().Should().Contain("<caps>").And.Contain("Emby Federation Indexer");
        indexer.BuildSyntheticNzb("srv1:item42").Should().Contain("srv1:item42").And.Contain("embyfederation");
    }

    [Fact]
    public async Task RcloneMigration_ShouldRequireConfirmDeleteBeforeDeleting()
    {
        var factory = new Mock<IHttpClientFactory>();
        var coord = new EmbyMultiServerCoordinator(factory.Object, NullLoggerFactory.Instance, NullLogger<EmbyMultiServerCoordinator>.Instance);
        var svc = new EmbyRcloneMigrationService(factory.Object, NullLoggerFactory.Instance, coord, NullLogger<EmbyRcloneMigrationService>.Instance);

        var res = await svc.ExecuteAsync(new EmbyMigrationExecuteRequest { PlanId = "p1", ConfirmDelete = false }, TestContext.Current.CancellationToken);
        res.Errors.Should().Contain(e => e.Contains("confirmDelete=true"));
    }
}

using System.Net;
using System.Text;
using FluentAssertions;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Controllers;
using Jellyfin.Plugin.Emby.Filters;
using Jellyfin.Plugin.Emby.Models;
using Jellyfin.Plugin.Emby.Providers;
using Jellyfin.Plugin.Emby.Services;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class EmbyPlaybackFixesTests
{
    [Fact]
    public void EmbyServerProfile_ProxyStreams_DefaultsToFalse()
    {
        var profile = new EmbyServerProfile();
        profile.ProxyStreams.Should().BeFalse();
    }

    [Fact]
    public void DynamicSourceId_IsDistinctFromPrimaryItemId()
    {
        var itemId = Guid.NewGuid();
        var dynamicId = EmbyMediaSourceProvider.BuildDynamicSourceId(itemId, 0);

        dynamicId.Should().NotBe(itemId.ToString("N"));
        EmbyMediaSourceProvider.IsDynamicEmbySourceId(dynamicId).Should().BeTrue();
        EmbyMediaSourceProvider.IsDynamicEmbySourceId(itemId.ToString("N")).Should().BeFalse();
    }

    [Fact]
    public void DeduplicateEmbyMediaSources_DropsStrmPlaceholderWhenDynamicPresent()
    {
        var itemId = Guid.NewGuid();
        var dynamicId = EmbyMediaSourceProvider.BuildDynamicSourceId(itemId, 0);
        var response = new PlaybackInfoResponse
        {
            MediaSources = new List<MediaSourceInfo>
            {
                new()
                {
                    Id = itemId.ToString("N"),
                    Size = 118,
                    Path = "https://stream.example.com/api/embyPlugin/stream/abc/stream.mkv?profileId=p1"
                },
                new()
                {
                    Id = dynamicId,
                    Size = 207_268_034,
                    Path = "https://stream.example.com/api/embyPlugin/stream/abc/stream.mkv?profileId=p1"
                }
            }
        };

        EmbyVirtualActionFilter.DeduplicateEmbyMediaSources(response);

        response.MediaSources.Should().ContainSingle(s => s.Id == dynamicId);
    }

    [Fact]
    public void DeduplicateEmbyMediaSources_KeepsStrmFallbackWhenNoDynamicSource()
    {
        var itemId = Guid.NewGuid();
        var response = new PlaybackInfoResponse
        {
            MediaSources = new List<MediaSourceInfo>
            {
                new()
                {
                    Id = itemId.ToString("N"),
                    Size = 118,
                    Path = "https://stream.example.com/api/embyPlugin/stream/abc/stream.mkv?profileId=p1"
                }
            }
        };

        EmbyVirtualActionFilter.DeduplicateEmbyMediaSources(response);

        response.MediaSources.Should().ContainSingle(s => s.Id == itemId.ToString("N"));
    }

    [Fact]
    public void DeduplicateEmbyMediaSources_PreservesLocalRealFile()
    {
        var itemId = Guid.NewGuid();
        var dynamicId = EmbyMediaSourceProvider.BuildDynamicSourceId(itemId, 0);
        var response = new PlaybackInfoResponse
        {
            MediaSources = new List<MediaSourceInfo>
            {
                new()
                {
                    Id = itemId.ToString("N"),
                    Size = 500_000_000,
                    Path = "/data/tv/Show/S01E01.mkv"
                },
                new()
                {
                    Id = dynamicId,
                    Size = 207_268_034,
                    Path = "https://stream.example.com/api/embyPlugin/stream/abc/stream.mkv?profileId=p1"
                }
            }
        };

        EmbyVirtualActionFilter.DeduplicateEmbyMediaSources(response);

        response.MediaSources.Should().HaveCount(2);
    }

    [Fact]
    public async Task MediaSourceProvider_ProxyStreams_HidesUpstreamKeyAndKeepsEmbeddedSubs()
    {
        var profile = new EmbyServerProfile
        {
            Id = "test-proxy",
            Name = "Proxy Test",
            Enabled = true,
            ProxyStreams = true,
            ServerType = RemoteServerType.Jellyfin,
            LibraryMode = ProfileLibraryMode.Dedicated,
            ServerUrl = "https://upstream.example.invalid",
            ApiKey = "secret-upstream-key",
            UserId = "user-1"
        };
        var cfg = new PluginConfiguration
        {
            PublicServerUrl = "https://jellyfin.example.com",
            UseDirectEmbyStreamUrls = true,
            ServerProfiles = new List<EmbyServerProfile> { profile }
        };

        var json = """
        {
          "Id": "ep12345",
          "Name": "Episode 1",
          "Type": "Episode",
          "RunTimeTicks": 14300000000,
          "MediaSources": [
            {
              "Id": "ep12345",
              "Container": "mkv",
              "Size": 207268034,
              "Bitrate": 1159484,
              "MediaStreams": [
                { "Index": 0, "Type": "Video", "Codec": "h264", "Width": 1920, "Height": 1080, "IsDefault": true },
                { "Index": 1, "Type": "Audio", "Codec": "aac", "Language": "jpn", "Channels": 2, "IsDefault": true },
                { "Index": 2, "Type": "Subtitle", "Codec": "ass", "Language": "eng", "IsDefault": true, "IsExternal": false, "IsTextSubtitleStream": true }
              ]
            }
          ]
        }
        """;

        var prevInstance = Plugin.Instance;
        try
        {
            var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
            var factory = new StubHttpClientFactory(handler);
            var coordinator = new EmbyMultiServerCoordinator(
                factory,
                NullLoggerFactory.Instance,
                NullLogger<EmbyMultiServerCoordinator>.Instance,
                () => cfg);
            var provider = new EmbyMediaSourceProvider(
                factory,
                NullLogger<EmbyMediaSourceProvider>.Instance,
                NullLoggerFactory.Instance,
                coordinator);

            // Seed configuration on Plugin if an instance exists; otherwise test uses default cfg
            // so assert via the dynamic ID and subtitle invariants when profile resolves.
            if (prevInstance != null)
            {
                prevInstance.Configuration.PublicServerUrl = cfg.PublicServerUrl;
                prevInstance.Configuration.UseDirectEmbyStreamUrls = true;
                prevInstance.Configuration.ServerProfiles = cfg.ServerProfiles;
            }

            var ep = new Episode
            {
                Id = Guid.NewGuid(),
                Name = "Ep 1",
                Path = "/data/emby/profiles/proxy-test/tv/Show/Season 01/S01E01 [EmbyEpisode-ep12345].strm"
            };

            var sources = (await provider.GetMediaSources(ep, CancellationToken.None)).ToList();
            sources.Should().ContainSingle();

            var src = sources[0];
            EmbyMediaSourceProvider.IsDynamicEmbySourceId(src.Id).Should().BeTrue();
            src.Id.Should().NotBe(ep.Id.ToString("N"));
            src.Path.Should().NotContain("upstream.example.invalid");
            src.Path.Should().NotContain("secret-upstream-key");
            src.Path.Should().Contain("/api/embyPlugin/stream/ep12345/stream.mkv?profileId=test-proxy");

            var sub = src.MediaStreams.Single(s => s.Type == MediaStreamType.Subtitle);
            sub.DeliveryMethod.Should().Be(SubtitleDeliveryMethod.Embed);
            sub.DeliveryUrl.Should().BeNull();
        }
        finally
        {
            _ = prevInstance;
        }
    }

    [Fact]
    public void ResolveProfileForItem_MatchesDisabledProfileByShortcutHost()
    {
        var primary = new EmbyServerProfile
        {
            Id = "primary",
            Name = "Primary",
            Enabled = true,
            Priority = 10,
            LibraryMode = ProfileLibraryMode.Shared,
            ServerUrl = "https://primary.example.com"
        };
        var disabled = new EmbyServerProfile
        {
            Id = "voidmedia",
            Name = "VoidMedia",
            Enabled = false,
            Priority = 30,
            LibraryMode = ProfileLibraryMode.Shared,
            ServerUrl = "https://dead.example.invalid"
        };
        var cfg = new PluginConfiguration { ServerProfiles = new List<EmbyServerProfile> { primary, disabled } };
        var coordinator = new EmbyMultiServerCoordinator(
            new StubHttpClientFactory(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))),
            NullLoggerFactory.Instance,
            NullLogger<EmbyMultiServerCoordinator>.Instance,
            () => cfg);

        var resolved = coordinator.ResolveProfileForItem(
            "/data/tv/Show/Specials/S00E25 [EmbyEpisode-abc].strm",
            shortcutPath: "https://dead.example.invalid/Videos/abc/stream?static=true");

        resolved.Should().NotBeNull();
        resolved!.Id.Should().Be("voidmedia");
        resolved.Enabled.Should().BeFalse();
    }

    [Fact]
    public void ResolveProfileForItem_MatchesProfileByProxyQueryId()
    {
        var primary = new EmbyServerProfile
        {
            Id = "primary",
            Name = "Primary",
            Enabled = true,
            Priority = 10,
            ServerUrl = "https://primary.example.com"
        };
        var disabled = new EmbyServerProfile
        {
            Id = "voidmedia",
            Name = "VoidMedia",
            Enabled = false,
            Priority = 30,
            ServerUrl = "https://dead.example.invalid"
        };
        var cfg = new PluginConfiguration { ServerProfiles = new List<EmbyServerProfile> { primary, disabled } };
        var coordinator = new EmbyMultiServerCoordinator(
            new StubHttpClientFactory(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))),
            NullLoggerFactory.Instance,
            NullLogger<EmbyMultiServerCoordinator>.Instance,
            () => cfg);

        var resolved = coordinator.ResolveProfileForItem(
            "/data/tv/Show/Specials/S00E25 [EmbyEpisode-abc].strm",
            shortcutPath: "https://stream.example.com/api/embyPlugin/stream/abc/stream.mkv?profileId=voidmedia");

        resolved.Should().NotBeNull();
        resolved!.Id.Should().Be("voidmedia");
        resolved.Enabled.Should().BeFalse();
    }

    [Fact]
    public void PruneDisabledProfileStrms_RemovesDeadHostAndSidecars_PreservesRealVideoAndEnabledHost()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"emby-prune-{Guid.NewGuid():N}");
        try
        {
            var mergedTv = Path.Combine(tempRoot, "tv");
            var showDir = Path.Combine(mergedTv, "Test Show");
            var specDir = Path.Combine(showDir, "Specials");
            var s1Dir = Path.Combine(showDir, "Season 01");
            Directory.CreateDirectory(specDir);
            Directory.CreateDirectory(s1Dir);

            var deadStrm = Path.Combine(specDir, "S00E01 [EmbyEpisode-dead1].strm");
            File.WriteAllText(deadStrm, "https://dead.example.invalid/Videos/dead1/stream?static=true");
            File.WriteAllText(Path.ChangeExtension(deadStrm, ".nfo"), "<episodedetails />");
            File.WriteAllText(Path.ChangeExtension(deadStrm, null) + "-thumb.jpg", "jpg");

            var liveStrm = Path.Combine(s1Dir, "S01E01 [EmbyEpisode-live1].strm");
            File.WriteAllText(liveStrm, "https://live.example.com/Videos/live1/stream?static=true");
            var realMkv = Path.Combine(s1Dir, "S01E02.mkv");
            File.WriteAllText(realMkv, "mkv");

            var cfg = new PluginConfiguration
            {
                StrmLibraryPath = Path.Combine(tempRoot, "emby"),
                ServerProfiles = new List<EmbyServerProfile>
                {
                    new()
                    {
                        Id = "live",
                        Name = "Live",
                        Enabled = true,
                        ServerUrl = "https://live.example.com"
                    },
                    new()
                    {
                        Id = "dead",
                        Name = "Dead",
                        Enabled = false,
                        OfflineCleanupGraceDays = 7,
                        LastOnlineUtc = DateTime.UtcNow.AddDays(-10),
                        LastError = "Connection refused",
                        ServerUrl = "https://dead.example.invalid"
                    }
                }
            };

            var removed = EmbyStreamHealthService.PruneDisabledProfileStrms(cfg, NullLogger.Instance, new[] { mergedTv });

            removed.Should().Be(1);
            File.Exists(deadStrm).Should().BeFalse();
            File.Exists(Path.ChangeExtension(deadStrm, ".nfo")).Should().BeFalse();
            File.Exists(Path.ChangeExtension(deadStrm, null) + "-thumb.jpg").Should().BeFalse();
            Directory.Exists(specDir).Should().BeFalse();
            File.Exists(liveStrm).Should().BeTrue();
            File.Exists(realMkv).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task MediaSourceProvider_NegativeCache_SkipsRepeatedUpstreamCallsOnEmptyResponse()
    {
        var calls = 0;
        var profile = new EmbyServerProfile
        {
            Id = "neg-test",
            Name = "Neg Test",
            Enabled = true,
            LibraryMode = ProfileLibraryMode.Dedicated,
            ServerUrl = "https://neg.example.invalid",
            ApiKey = "k",
            UserId = "u"
        };
        var cfg = new PluginConfiguration { ServerProfiles = new List<EmbyServerProfile> { profile } };
        var handler = new StubHttpHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var factory = new StubHttpClientFactory(handler);
        var coordinator = new EmbyMultiServerCoordinator(factory, NullLoggerFactory.Instance, NullLogger<EmbyMultiServerCoordinator>.Instance, () => cfg);
        var provider = new EmbyMediaSourceProvider(factory, NullLogger<EmbyMediaSourceProvider>.Instance, NullLoggerFactory.Instance, coordinator);

        var ep = new Episode
        {
            Id = Guid.NewGuid(),
            Name = "Missing Ep",
            Path = $"/data/emby/profiles/neg-test/tv/Show/Season 01/S01E01 [EmbyEpisode-neg-{Guid.NewGuid():N}].strm"
        };

        (await provider.GetMediaSources(ep, CancellationToken.None)).Should().BeEmpty();
        var callsAfterFirst = calls;
        callsAfterFirst.Should().BeGreaterThan(0);

        (await provider.GetMediaSources(ep, CancellationToken.None)).Should().BeEmpty();
        calls.Should().Be(callsAfterFirst);
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public StubHttpClientFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }
}

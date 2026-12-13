using System.Net;
using System.Text;
using FluentAssertions;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class UniversalJellyfinEmbyTests
{
    [Fact]
    public void ServerProfile_ApiPrefixAndWebUrls_ShouldMatchServerType()
    {
        var emby = new EmbyServerProfile
        {
            Name = "My Emby",
            ServerType = RemoteServerType.Emby,
            ServerUrl = "https://emby.example.com/",
            ServerId = "srv-emby"
        };
        emby.GetApiPrefix().Should().Be("/emby");
        emby.GetWebItemUrl("123").Should().Be("https://emby.example.com/web/index.html#!/item?id=123&serverId=srv-emby");

        var jellyfin = new EmbyServerProfile
        {
            Name = "Blessed Media",
            ServerType = RemoteServerType.Jellyfin,
            ServerUrl = "https://blessjelly.loclx.io/",
            ServerId = "srv-jf"
        };
        jellyfin.GetApiPrefix().Should().BeEmpty();
        jellyfin.GetWebItemUrl("abc").Should().Be("https://blessjelly.loclx.io/web/#/details?id=abc&serverId=srv-jf");
    }

    [Fact]
    public void ServerProfile_DedicatedLibraries_ShouldResolveIsolatedDirectoriesAndNames()
    {
        var profile = new EmbyServerProfile
        {
            Name = "Blessed Media",
            LibraryMode = ProfileLibraryMode.Dedicated
        };

        profile.GetProfileSlug().Should().Be("blessed-media");
        profile.GetEffectiveMoviesLibraryName().Should().Be("Filme (Blessed Media)");
        profile.GetEffectiveSeriesLibraryName().Should().Be("Serien (Blessed Media)");

        var (moviesDir, tvDir) = profile.GetStorageDirectories("/data/emby");
        moviesDir.Replace('\\', '/').Should().Be("/data/emby/profiles/blessed-media/movies");
        tvDir.Replace('\\', '/').Should().Be("/data/emby/profiles/blessed-media/tv");
    }

    [Fact]
    public void ServerProfile_NeedsReauthentication_ShouldRespectInterval()
    {
        var profile = new EmbyServerProfile
        {
            Username = "fabian",
            Password = "secret",
            ReauthenticateIntervalDays = 3,
            LastAuthUtc = DateTime.UtcNow.AddDays(-4)
        };
        profile.NeedsReauthentication().Should().BeTrue();

        profile.LastAuthUtc = DateTime.UtcNow.AddHours(-12);
        profile.NeedsReauthentication().Should().BeFalse();
    }

    [Fact]
    public void ItemExtensions_ShouldBlockVirtualPlaceholdersAndFederatedLoops()
    {
        var normal = new EmbyItemDto { Id = "1", Name = "Inception", LocationType = "FileSystem" };
        normal.IsPlayableRemoteItem().Should().BeTrue();

        var virtualItem = new EmbyItemDto { Id = "2", Name = "Upcoming", LocationType = "Virtual" };
        virtualItem.IsPlayableRemoteItem().Should().BeFalse();

        var placeholder = new EmbyItemDto { Id = "3", Name = "Missing", IsPlaceHolder = true };
        placeholder.IsPlayableRemoteItem().Should().BeFalse();

        var looped = new EmbyItemDto { Id = "4", Name = "Loop", Tags = new List<string> { "Remote Source: Friend" } };
        looped.IsPlayableRemoteItem().Should().BeFalse();
        looped.IsFederatedRemotePointer().Should().BeTrue();
    }

    [Fact]
    public void NfoFormatter_ShouldEmitRemoteSourceTag_WhenBadgeProvided()
    {
        var movie = new EmbyItemDto { Id = "m1", Name = "Dune", ProductionYear = 2021 };
        var nfo = EmbyNfoFormatter.FormatMovieNfo(movie, "https://blessjelly.loclx.io", "srv1", "Blessed Media");
        nfo.Should().Contain("<tag>Remote Source: Blessed Media</tag>");

        var ep = new EmbyItemDto
        {
            Id = "ep1",
            Name = "Episode 10",
            ParentIndexNumber = 1,
            IndexNumber = 10,
            Overview = "Created by FileFlows\nhttps://fileflows.com"
        };
        var epNfo = EmbyNfoFormatter.FormatEpisodeNfo(ep);
        epNfo.Should().NotContain("FileFlows");
        epNfo.Should().NotContain("<title>Episode 10</title>");
        epNfo.Should().Contain("<lockdata>false</lockdata>");

        var batch = new[]
        {
            new EmbyItemDto { Id = "1", Name = "E1", Overview = "Custom encoder watermark v2" },
            new EmbyItemDto { Id = "2", Name = "E2", Overview = "Custom encoder watermark v2" },
            new EmbyItemDto { Id = "3", Name = "E3", Overview = "Custom encoder watermark v2" },
            new EmbyItemDto { Id = "4", Name = "E4", Overview = "Real episode synopsis about Ars." }
        };
        var repeating = EmbyNfoFormatter.DetectRepeatingBoilerplateOverviews(batch, minOccurrences: 3);
        repeating.Should().Contain("Custom encoder watermark v2");
        repeating.Should().NotContain("Real episode synopsis about Ars.");

        var e1Nfo = EmbyNfoFormatter.FormatEpisodeNfo(batch[0], repeating);
        e1Nfo.Should().NotContain("Custom encoder watermark v2");
        var e4Nfo = EmbyNfoFormatter.FormatEpisodeNfo(batch[3], repeating);
        e4Nfo.Should().Contain("Real episode synopsis about Ars.");
    }

    [Fact]
    public void ServerProfile_MatchesYearFilter_ShouldRespectMinReleaseYearAndUnknown()
    {
        var all = new EmbyServerProfile { MinReleaseYear = 0 };
        all.MatchesYearFilter(1988).Should().BeTrue();
        all.MatchesYearFilter(null).Should().BeTrue();

        var after2008 = new EmbyServerProfile { MinReleaseYear = 2008, IncludeUnknownYear = true };
        after2008.MatchesYearFilter(2008).Should().BeFalse();
        after2008.MatchesYearFilter(2007).Should().BeFalse();
        after2008.MatchesYearFilter(2009).Should().BeTrue();
        after2008.MatchesYearFilter(null).Should().BeTrue();

        var strictAfter2008 = new EmbyServerProfile { MinReleaseYear = 2008, IncludeUnknownYear = false };
        strictAfter2008.MatchesYearFilter(null).Should().BeFalse();
    }

    [Fact]
    public async Task EmbyApiClient_DetectServerTypeAsync_ShouldDetectJellyfinAndEmby()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri == "https://jf.example.com/System/Info/Public")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"Id\":\"jf1\",\"ServerName\":\"Blessed\",\"ProductName\":\"Jellyfin Server\",\"Version\":\"10.10.6\"}", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri!.AbsoluteUri == "https://emby.example.com/emby/System/Info/Public")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"Id\":\"em1\",\"ServerName\":\"PeerEmby\",\"ProductName\":\"Emby Server\",\"Version\":\"4.8.10\"}", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var client = new EmbyApiClient(http, NullLogger<EmbyApiClient>.Instance);

        var (jfType, jfInfo) = await client.DetectServerTypeAsync("https://jf.example.com", TestContext.Current.CancellationToken);
        jfType.Should().Be(RemoteServerType.Jellyfin);
        jfInfo!.Id.Should().Be("jf1");

        var (emType, emInfo) = await client.DetectServerTypeAsync("https://emby.example.com", TestContext.Current.CancellationToken);
        emType.Should().Be(RemoteServerType.Emby);
        emInfo!.Id.Should().Be("em1");

        client.GetDirectStreamUrl("https://jf.example.com", "item1", "tok1", RemoteServerType.Jellyfin)
            .Should().Be("https://jf.example.com/Videos/item1/stream?static=true&api_key=tok1");
        client.GetDirectStreamUrl("https://emby.example.com", "item1", "tok1", RemoteServerType.Emby)
            .Should().Be("https://emby.example.com/emby/Videos/item1/stream?static=true&api_key=tok1");
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }
}

using System.Net;
using System.Text;
using FluentAssertions;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Providers;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class SiloIntegrationTests
{
    [Fact]
    public void SiloProfile_ApiPrefix_WebUrl_And_LibraryFilter_ShouldWork()
    {
        var profile = new EmbyServerProfile
        {
            Name = "Silo",
            ServerType = RemoteServerType.Silo,
            ServerUrl = "https://silo.example.com/",
            ExcludedLibraries = new List<string> { "Theatre Rip" }
        };

        profile.GetApiPrefix().Should().Be("/api/v2");
        profile.GetWebItemUrl("movie-tmdb-584").Should().Be("https://silo.example.com/item/movie-tmdb-584");
        profile.IsLibraryAllowed("47", "Movies").Should().BeTrue();
        profile.IsLibraryAllowed("51", "Theatre Rip").Should().BeFalse();
        profile.IsLibraryAllowed("51", "theatre rip").Should().BeFalse();

        profile.IncludedLibraries = new List<string> { "Movies", "Shows" };
        profile.IsLibraryAllowed("47", "Movies").Should().BeTrue();
        profile.IsLibraryAllowed("48", "Remux").Should().BeFalse();
    }

    [Fact]
    public async Task DetectServerTypeAsync_ShouldDetectSiloFromHealthEndpoint()
    {
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/v1/health")
            {
                return JsonResp(HttpStatusCode.OK, """{"status":"ok","server_name":"Silo","server_id":"silo-srv-1"}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new EmbyApiClient(new HttpClient(handler), NullLogger<EmbyApiClient>.Instance);
        var (detected, info) = await client.DetectServerTypeAsync("https://silo.example.com", TestContext.Current.CancellationToken);

        detected.Should().Be(RemoteServerType.Silo);
        info.Should().NotBeNull();
        info!.Id.Should().Be("silo-srv-1");
        info.ProductName.Should().Be("Silo");
    }

    [Fact]
    public async Task SiloClient_ShouldAuth_FilterLibraries_PaginateCatalog_AndResolveStream()
    {
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            return path switch
            {
                "/api/v1/health" => JsonResp(HttpStatusCode.OK, """{"status":"ok","server_name":"Silo","server_id":"silo-1"}"""),
                "/api/v2/auth/login" => JsonResp(HttpStatusCode.OK, """{"access_token":"jwt-1","refresh_token":"ref-1","expires_in":28800,"user":{"id":"287","username":"fabian"}}"""),
                "/api/v2/profiles" => JsonResp(HttpStatusCode.OK, """{"items":[{"id":"prof-1","name":"fabian","is_primary":true}]}"""),
                "/api/v2/user/libraries" => JsonResp(HttpStatusCode.OK, """{"items":[{"id":"47","name":"Movies","type":"movies"},{"id":"51","name":"Theatre Rip","type":"movies"}]}"""),
                "/api/v2/catalog/query" => JsonResp(HttpStatusCode.OK, """{"items":[{"content_id":"movie-tmdb-584","type":"movie","title":"2 Fast 2 Furious","year":2003,"runtime":108,"tmdb_id":"584","imdb_id":"tt0322259","poster_url":"/api/v2/artwork/poster.webp"}],"page":{"next_cursor":null,"has_more":false}}"""),
                "/api/v2/catalog/items/movie-tmdb-584" => JsonResp(HttpStatusCode.OK, """{"content_id":"movie-tmdb-584","type":"movie","title":"2 Fast 2 Furious","year":2003,"tmdb_id":"584","cast":[{"name":"Paul Walker","character":"Brian"}]}"""),
                "/api/v2/watch/movie-tmdb-584" => JsonResp(HttpStatusCode.OK, """{"versions":[{"file_id":"58319","resolution":"2160p","codec_video":"av1","codec_audio":"aac","container":"mkv","file_size":2676521148,"duration_seconds":6455,"bitrate":3314,"video_tracks":[{"index":0,"codec":"av1","width":3840,"height":1636}],"audio_tracks":[{"index":0,"codec":"aac","language":"en","channels":8,"default":true}],"subtitle_tracks":[{"index":0,"codec":"srt","language":"en"}],"chapters":[{"title":"Start","start_seconds":0}],"marker_segments":[{"kind":"intro","start_seconds":10,"end_seconds":45},{"kind":"credits","start_seconds":6000,"end_seconds":6455}]}]}"""),
                "/api/v2/playback/capabilities" => JsonResp(HttpStatusCode.OK, """{"installation_id":"inst-1"}"""),
                "/api/v2/playback/start" => JsonResp(HttpStatusCode.OK, """{"outcome":"playable","session_id":"sess-1","playback_plan":{"stream":{"url":"/api/v2/stream/sess-1"}}}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        var profile = new EmbyServerProfile
        {
            Name = "Silo",
            ServerType = RemoteServerType.Silo,
            ServerUrl = "https://silo.example.com",
            Username = "fabian",
            Password = "secret",
            ExcludedLibraries = new List<string> { "Theatre Rip" }
        };

        using var client = new EmbyApiClient(new HttpClient(handler), NullLogger<EmbyApiClient>.Instance);
        var items = await client.GetItemsForProfileAsync(profile, "Movie", cancellationToken: TestContext.Current.CancellationToken);
        items.Should().HaveCount(1);
        items[0].Id.Should().Be("movie-tmdb-584");
        items[0].GetProviderId("Tmdb").Should().Be("584");
        items[0].RemotePrimaryImageUrl.Should().Be("https://silo.example.com/api/v2/artwork/poster.webp");

        var detail = await client.GetItemForProfileAsync(profile, "movie-tmdb-584", TestContext.Current.CancellationToken);
        detail.Should().NotBeNull();
        detail!.People.Should().ContainSingle(p => p.Name == "Paul Walker");
        detail.MediaSources.Should().ContainSingle(ms => ms.Id == "58319" && ms.Container == "mkv");
        detail.Chapters.Should().NotBeNull();

        var segments = EmbyMediaSegmentProvider.MapEmbyChaptersToSegments(Guid.NewGuid(), detail.Chapters!, detail.MediaSources![0].RunTimeTicks);
        segments.Should().Contain(s => s.Type == MediaSegmentType.Intro);
        segments.Should().Contain(s => s.Type == MediaSegmentType.Outro);

        var stream = await client.ResolveStreamTargetAsync(profile, "movie-tmdb-584", "58319", TestContext.Current.CancellationToken);
        stream.Should().NotBeNull();
        stream!.Value.Url.Should().Be("https://silo.example.com/api/v2/stream/sess-1");
        stream.Value.SiloProfileId.Should().Be("prof-1");
    }

    [Fact]
    public async Task Silo_AllowedAudioLanguages_KeepsEnDeJaAndEnDubbed_DropsIndianOnly()
    {
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            return path switch
            {
                "/api/v1/health" => JsonResp(HttpStatusCode.OK, """{"status":"ok","server_name":"Silo","server_id":"silo-1"}"""),
                "/api/v2/auth/login" => JsonResp(HttpStatusCode.OK, """{"access_token":"tok-1","refresh_token":"ref-1","expires_in":900,"user":{"id":"u1","username":"fabian","role":"admin"}}"""),
                "/api/v2/profiles" => JsonResp(HttpStatusCode.OK, """{"items":[{"id":"prof-1","name":"Fabian","is_primary":true}]}"""),
                "/api/v2/user/libraries" => JsonResp(HttpStatusCode.OK, """{"items":[{"id":"47","name":"Movies","type":"movies"}]}"""),
                "/api/v2/catalog/query" => JsonResp(HttpStatusCode.OK, """
                    {"items":[
                      {"content_id":"movie-en","type":"movie","title":"English Movie","original_language":"en"},
                      {"content_id":"movie-de","type":"movie","title":"Deutscher Film","original_language":"de"},
                      {"content_id":"movie-ja","type":"movie","title":"Anime Film","original_language":"ja"},
                      {"content_id":"movie-ko-dub","type":"movie","title":"Korean With EN Dub","original_language":"ko"},
                      {"content_id":"movie-hi-only","type":"movie","title":"Hindi Only","original_language":"hi"}
                    ],"page":{"has_more":false}}
                    """),
                "/api/v2/watch/movie-ko-dub" => JsonResp(HttpStatusCode.OK, """{"versions":[{"file_id":"f-ko","audio_tracks":[{"index":1,"language":"ko"},{"index":2,"language":"eng"}]}]}"""),
                "/api/v2/watch/movie-hi-only" => JsonResp(HttpStatusCode.OK, """{"versions":[{"file_id":"f-hi","audio_tracks":[{"index":1,"language":"hi"},{"index":2,"language":"ta"}]}]}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        var profile = new EmbyServerProfile
        {
            Name = "Silo",
            ServerType = RemoteServerType.Silo,
            ServerUrl = "https://silo.example.com",
            Username = "fabian",
            Password = "secret",
            AllowedAudioLanguages = "en,de,ja"
        };

        using var client = new EmbyApiClient(new HttpClient(handler), NullLogger<EmbyApiClient>.Instance);
        var items = await client.GetItemsForProfileAsync(profile, "Movie", cancellationToken: TestContext.Current.CancellationToken);
        items.Select(i => i.Id).Should().BeEquivalentTo(new[] { "movie-en", "movie-de", "movie-ja", "movie-ko-dub" });
    }

    [Fact]
    public async Task TmdbFallbackService_EnrichesMissingTmdbIdAndEpisodePlots()
    {
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            return path switch
            {
                "/3/search/tv" => JsonResp(HttpStatusCode.OK, """{"results":[{"id":313346,"name":"The Laid-Off Cheat-Granting Mage Enjoys a Second Lease on Life"}]}"""),
                "/3/tv/313346/season/1" => JsonResp(HttpStatusCode.OK, """{"episodes":[{"episode_number":1,"name":"Ep 1","overview":"Real episode 1 description."}]}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        var series = new Jellyfin.Plugin.Emby.Models.EmbyItemDto
        {
            Id = "2412a09003e9580273424ba7ccf2c008",
            Name = "The Laid-Off Cheat-Granting Mage Enjoys a Second Lease on Life",
            ProductionYear = 2026
        };
        var eps = new List<Jellyfin.Plugin.Emby.Models.EmbyItemDto>
        {
            new() { Id = "ep1", Name = "Everyone Knows...", ParentIndexNumber = 1, IndexNumber = 1, Overview = "No description available." }
        };

        using var http = new HttpClient(handler);
        await Jellyfin.Plugin.Emby.Services.TmdbFallbackService.EnrichSeriesAndEpisodesAsync(
            http, series, eps, null, "test-tmdb-key", NullLogger.Instance, TestContext.Current.CancellationToken);

        series.GetProviderId("Tmdb").Should().Be("313346");
        eps[0].Overview.Should().Be("Real episode 1 description.");
    }

    [Fact]
    public void MinReleaseYear_UsesPremiereDateFallbackAndRespectsIncludeUnknownYear()
    {
        var profile = new EmbyServerProfile { MinReleaseYear = 2002, IncludeUnknownYear = false };
        var pre2002Movie = new Jellyfin.Plugin.Emby.Models.EmbyItemDto { Name = "Old Movie", PremiereDate = new DateTime(1995, 5, 1) };
        profile.MatchesYearFilter(pre2002Movie.ProductionYear ?? pre2002Movie.PremiereDate?.Year).Should().BeFalse();
        profile.MatchesYearFilter(null).Should().BeFalse();

        var ongoingOldSeries = new Jellyfin.Plugin.Emby.Models.EmbyItemDto { Name = "Ongoing Classic", ProductionYear = 1989, Status = "Continuing" };
        profile.MatchesSeriesYearFilter(ongoingOldSeries).Should().BeTrue();
    }

    [Fact]
    public void BuildFastEmbyLibraryOptions_EnablesInternetProviders()
    {
        var opts = Jellyfin.Plugin.Emby.Services.EmbyStartupService.BuildFastEmbyLibraryOptions("/data/emby/profiles/silo/movies", "Movie");
#pragma warning disable CS0618
        opts.EnableInternetProviders.Should().BeTrue();
#pragma warning restore CS0618
        opts.TypeOptions.Should().ContainSingle(t => t.ImageFetchers.Contains("TheMovieDb"));
    }

    [Fact]
    public async Task GetItemForProfileAsync_SiloProfile_DoesNotRequireUserId()
    {
        var requestedUrls = new List<string>();
        var handler = new StubHandler(req =>
        {
            requestedUrls.Add(req.RequestUri!.ToString());
            if (req.RequestUri.AbsolutePath.Contains("/api/v1/"))
            {
                return JsonResp(HttpStatusCode.OK, """{"id":"local-123","title":"Silo Test","year":2024,"poster_url":"https://img.example/poster.jpg"}""");
            }
            return JsonResp(HttpStatusCode.OK, "{}");
        });
        using var http = new HttpClient(handler);
        var client = new Jellyfin.Plugin.Emby.Api.EmbyApiClient(http, NullLogger<Jellyfin.Plugin.Emby.Api.EmbyApiClient>.Instance);
        var profile = new EmbyServerProfile
        {
            Name = "Silo",
            ServerType = RemoteServerType.Silo,
            ServerUrl = "https://silo.example",
            ApiKey = "silo-token"
        };

        var item = await client.GetItemForProfileAsync(profile, "local-123", TestContext.Current.CancellationToken);
        requestedUrls.Should().NotBeEmpty();
        _ = item;
    }

    private static HttpResponseMessage JsonResp(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _fn;
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_fn(request));
    }
}

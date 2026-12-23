using System.Net;
using System.Text;
using FluentAssertions;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class SeerrClientHelperTests
{
    private sealed class DelegatingHandlerStub(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    [Fact]
    public void ResolveCandidateBaseUrls_AddsLocalFallbackForJellyseerrAlias()
    {
        SeerrClientHelper.ResolveCandidateBaseUrls("http://jellyseerr:5055/")
            .Should().Equal("http://jellyseerr:5055", "http://127.0.0.1:5055");
        SeerrClientHelper.ResolveCandidateBaseUrls("http://127.0.0.1:5055")
            .Should().Equal("http://127.0.0.1:5055");
    }

    [Fact]
    public async Task TestConnectionAsync_DetectsInvalidApiKeyOnSettingsEndpoint()
    {
        var http = new HttpClient(new DelegatingHandlerStub(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/v1/status")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"version":"2.5.0"}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath == "/api/v1/settings/main")
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var result = await SeerrClientHelper.TestConnectionAsync(http, "http://jellyseerr:5055", "bad-key", TestContext.Current.CancellationToken);
        result.Ok.Should().BeFalse();
        result.Authenticated.Should().BeFalse();
        result.Details.Should().Contain("Unauthorized");
    }

    [Fact]
    public async Task TestConnectionAsync_WarnsWhenJellyfinUsesPort80WithoutSsl()
    {
        var http = new HttpClient(new DelegatingHandlerStub(req => req.RequestUri!.AbsolutePath switch
        {
            "/api/v1/status" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"version":"2.5.0"}""", Encoding.UTF8, "application/json")
            },
            "/api/v1/settings/main" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            },
            "/api/v1/settings/jellyfin" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ip":"jellyfin","port":80,"useSsl":false}""", Encoding.UTF8, "application/json")
            },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        }));

        var result = await SeerrClientHelper.TestConnectionAsync(http, "http://jellyseerr:5055", "good-key", TestContext.Current.CancellationToken);
        result.Ok.Should().BeTrue();
        result.Authenticated.Should().BeTrue();
        result.JellyfinTarget.Should().Be("http://jellyfin:80");
        result.Warning.Should().Contain("8096");
    }

    [Fact]
    public void CollectLibraryIdsToEnable_SelectsOnlyDisabledDesiredLibraries()
    {
        const string json = """
        [
          {"id":"1","name":"Filme","enabled":true},
          {"id":"2","name":"Filme (Emby)","enabled":false},
          {"id":"3","name":"AnimeKai","enabled":false},
          {"id":"4","name":"Random Other","enabled":false}
        ]
        """;

        var ids = SeerrClientHelper.CollectLibraryIdsToEnable(json, new PluginConfiguration());
        ids.Should().Equal("2", "3");
    }
}

using FluentAssertions;
using Jellyfin.Plugin.Emby.Common;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyfin.Plugin.Emby.Tests;

public class RequestOriginRewriterTests
{
    private static IHttpContextAccessor CreateAccessor(string scheme, string host, string? forwardedProto = null, string? forwardedHost = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Scheme = scheme;
        ctx.Request.Host = new HostString(host);
        if (!string.IsNullOrWhiteSpace(forwardedProto))
        {
            ctx.Request.Headers["X-Forwarded-Proto"] = forwardedProto;
        }

        if (!string.IsNullOrWhiteSpace(forwardedHost))
        {
            ctx.Request.Headers["X-Forwarded-Host"] = forwardedHost;
        }

        return new HttpContextAccessor { HttpContext = ctx };
    }

    [Fact]
    public void RewriteSelfHostedUrl_RewritesEmbyProxyStreamToForwardedPublicOrigin()
    {
        var accessor = CreateAccessor("http", "127.0.0.1:8096", "https", "stream.example.com");
        const string url = "http://127.0.0.1:8096/api/embyPlugin/stream/abc123/stream.mkv?profileId=silo";

        var rewritten = RequestOriginRewriter.RewriteSelfHostedUrl(url, accessor, "https://fallback.example.com");
        rewritten.Should().Be("https://stream.example.com/api/embyPlugin/stream/abc123/stream.mkv?profileId=silo");
        RequestOriginRewriter.IsLoopbackUrl(rewritten).Should().BeFalse();
    }

    [Fact]
    public void RewriteSelfHostedUrl_RewritesInternalToPublicAndViceVersa()
    {
        var internalAccessor = CreateAccessor("https", "stream.internal.example.com");
        const string publicUrl = "https://stream.example.com/api/embyPlugin/stream/xyz/stream.mp4";
        RequestOriginRewriter.RewriteSelfHostedUrl(publicUrl, internalAccessor)
            .Should().Be("https://stream.internal.example.com/api/embyPlugin/stream/xyz/stream.mp4");
    }

    [Fact]
    public void RewriteSelfHostedUrl_LeavesDirectExternalEmbyUrlUntouched()
    {
        var accessor = CreateAccessor("https", "stream.example.com");
        const string directUrl = "https://peer-emby.example.org/emby/Videos/42/stream?static=true";

        RequestOriginRewriter.RewriteSelfHostedUrl(directUrl, accessor, "https://stream.example.com")
            .Should().Be(directUrl);
    }
}

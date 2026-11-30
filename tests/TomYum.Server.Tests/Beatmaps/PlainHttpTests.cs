using System.Net;
using Microsoft.AspNetCore.Http;
using TomYum.Server.Beatmaps;
using Xunit;

namespace TomYum.Server.Tests.Beatmaps;

/// <summary>Telling an old client (plain HTTP) from today's (HTTPS) behind the proxies (docs/old-clients.md).</summary>
public class PlainHttpTests
{
    [Theory]
    // Behind Cloudflare (it sets Cf-Connecting-Ip too): the scheme the client used, whatever the proxies after it say.
    [InlineData("{\"scheme\":\"http\"}", "http", true)]
    [InlineData("{\"scheme\":\"https\"}", "http", false)]
    // Behind Caddy alone (local testing).
    [InlineData(null, "http", true)]
    [InlineData(null, "https", false)]
    [InlineData(null, "http, https", true)]
    // No proxy header: today's client.
    [InlineData(null, null, false)]
    public void ThePlainHttpClient_IsTheOldOne(string? cfVisitor, string? forwardedProto, bool expected)
    {
        var request = FromProxy();
        if (cfVisitor is not null)
        {
            request.Headers["Cf-Visitor"] = cfVisitor;
            request.Headers["Cf-Connecting-Ip"] = "203.0.113.7";
        }
        if (forwardedProto is not null)
            request.Headers["X-Forwarded-Proto"] = forwardedProto;

        Assert.Equal(expected, DirectEndpoints.CameOverPlainHttp(request));
    }

    [Fact]
    public void ACfVisitorTheClientSentItself_IsNotBelieved()
    {
        // Without Cloudflare's Cf-Connecting-Ip (our edges remove it from anyone else), Cf-Visitor is the client's own.
        var request = FromProxy();
        request.Headers["Cf-Visitor"] = "{\"scheme\":\"http\"}";
        request.Headers["X-Forwarded-Proto"] = "https";
        Assert.False(DirectEndpoints.CameOverPlainHttp(request));
    }

    [Fact]
    public void ProxyHeaders_FromAPublicPeer_AreNotBelieved()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");
        context.Request.Headers["Cf-Visitor"] = "{\"scheme\":\"http\"}";
        context.Request.Headers["Cf-Connecting-Ip"] = "203.0.113.7";
        context.Request.Headers["X-Forwarded-Proto"] = "http";
        Assert.False(DirectEndpoints.CameOverPlainHttp(context.Request));
    }

    [Fact]
    public async Task AFetchedAsset_IsCapped()
    {
        using var small = new ByteArrayContent(new byte[100]);
        Assert.Equal(100, (await DirectEndpoints.ReadCappedAsync(small, 1000, CancellationToken.None))!.Length);
        using var declaredBig = new ByteArrayContent(new byte[2000]);
        Assert.Null(await DirectEndpoints.ReadCappedAsync(declaredBig, 1000, CancellationToken.None));
        using var undeclaredBig = new StreamContent(new MemoryStream(new byte[5000])); // counted while read, whatever the length says
        Assert.Null(await DirectEndpoints.ReadCappedAsync(undeclaredBig, 1000, CancellationToken.None));
    }

    private static HttpRequest FromProxy()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("172.18.0.5"); // the stack's Caddy
        return context.Request;
    }
}

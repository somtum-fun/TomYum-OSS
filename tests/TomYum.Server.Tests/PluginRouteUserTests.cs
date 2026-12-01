using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using TomYum.Server.Plugins;
using Xunit;

namespace TomYum.Server.Tests;

/// <summary>Who a plugin route's request comes from (PluginHttpMiddleware).</summary>
public sealed class PluginRouteUserTests
{
    [Fact]
    public async Task TheHostsUser_ComesFirst()
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        context.Items["tomyum.plugin.userid"] = 42L;
        context.Request.Headers.Authorization = "Bearer whatever";
        Assert.Equal(42L, await PluginHttpMiddleware.ResolveUserIdAsync(context));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Basic abc")]
    [InlineData("Bearer not-a-token")]
    public async Task NoValidLazerLogin_IsNobody(string? authorization)
    {
        var services = new ServiceCollection().AddLogging()
            .AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build())
            .AddSingleton<TomYum.Server.Beatmaps.LazerTokens>().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        if (authorization is not null)
            context.Request.Headers.Authorization = authorization;
        Assert.Null(await PluginHttpMiddleware.ResolveUserIdAsync(context));
    }
}

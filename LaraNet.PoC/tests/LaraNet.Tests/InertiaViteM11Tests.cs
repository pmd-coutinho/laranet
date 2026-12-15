using LaraNet.Core.Http;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests;

/// <summary>M11 review NIT-2: <c>AddVite</c> called twice (the app's provider, then a host or test).</summary>
public sealed class InertiaViteM11Tests
{
    [Fact]
    public async Task AddViteTwice_RegistersOneProxy_ThatUsesTheLastSettings()
    {
        var first = new ViteOptions { PublicPath = Path.GetTempPath(), DevServerUrl = "http://127.0.0.1:1" };
        var last = new ViteOptions
        {
            PublicPath = Path.GetTempPath(),
            DevServerUrl = "http://127.0.0.1:1",
            ProxyAllowRemoteClients = true,
            ProxyAllowedHosts = ["dev.test"],
        };
        var services = new ServiceCollection();
        services.AddVite(first);
        services.AddVite(last);
        using var provider = services.BuildServiceProvider();

        // Before the fix the first Vite was kept (TryAdd) and each call added a proxy with its own options, so the
        // first proxy refused what the last settings allow, and an unmatched request went through two proxies.
        Assert.Same(last, provider.GetRequiredService<Vite>().Options);
        var proxy = Assert.Single(provider.GetServices<IUnmatchedRequestHandler>().OfType<ViteDevProxy>());

        // The last settings: a remote client asking for the dev.test host is proxied (the dev server is unreachable,
        // so 502); Host: localhost is no longer an allowed host.
        Assert.Equal(502, (await proxy.TryHandleAsync(ViteRequest("dev.test")))?.StatusCode);
        Assert.Null(await proxy.TryHandleAsync(ViteRequest("localhost")));
    }

    private static Request ViteRequest(string host)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/@vite/client";
        context.Request.Host = new Microsoft.AspNetCore.Http.HostString(host);
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("192.168.50.213");
        return new Request(context.Request);
    }
}

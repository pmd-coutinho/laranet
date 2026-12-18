using System.Net;
using LaraNet.Core.Http.Client;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Outbound;

/// <summary>
/// M24: the HTTP client's safety defaults: redirects limited and credentials kept from other origins, TLS verified unless
/// <c>WithoutVerifying</c>, a response size limit, and (opt-in) no connections to private networks, checked at connect
/// time so DNS cannot rebind around it.
/// </summary>
public sealed class HttpSecurityM24Tests
{
    private static HttpFactory Factory() => new ServiceCollection().AddHttp().BuildServiceProvider().GetRequiredService<HttpFactory>();

    [Fact]
    public async Task Redirects_are_followed_up_to_five()
    {
        await using var server = await M24TestServer.StartAsync(context =>
        {
            var hop = int.Parse(context.Request.Path.Value!.TrimStart('/'), System.Globalization.CultureInfo.InvariantCulture);
            if (hop > 0)
            {
                context.Response.StatusCode = 302;
                context.Response.Headers.Location = "/" + (hop - 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Task.CompletedTask;
            }
            return context.Response.WriteAsync("arrived");
        });
        var http = Factory();
        var five = await http.GetAsync(server.Url("/5"));
        Assert.Equal("arrived", five.Body());
        Assert.Equal(server.Url("/0"), five.EffectiveUri!.ToString());
        await Assert.ThrowsAsync<ConnectionException>(() => http.GetAsync(server.Url("/6")));
        Assert.Equal("arrived", (await http.Request().MaxRedirects(6).GetAsync(server.Url("/6"))).Body());
        var unfollowed = await http.Request().WithoutRedirecting().GetAsync(server.Url("/1"));
        Assert.Equal(302, unfollowed.Status);
        Assert.True(unfollowed.Redirect());
    }

    [Fact]
    public async Task Credentials_never_follow_a_redirect_to_another_origin()
    {
        await using var other = await M24TestServer.StartAsync(context => context.Response.WriteAsync(
            $"auth=[{context.Request.Headers.Authorization}] cookie=[{context.Request.Headers.Cookie}] proxy=[{context.Request.Headers.ProxyAuthorization}] x=[{context.Request.Headers["X-Custom"]}]"));
        await using var origin = await M24TestServer.StartAsync(context =>
        {
            if (context.Request.Path == "/same")
                return context.Response.WriteAsync($"auth=[{context.Request.Headers.Authorization}]");
            context.Response.StatusCode = 302;
            context.Response.Headers.Location = context.Request.Path == "/away" ? other.Url("/landing") : "/same";
            return Task.CompletedTask;
        });
        var http = Factory();
        var request = http.Request().WithToken("secret").WithHeaders([new("Cookie", "session=abc"), new("Proxy-Authorization", "Basic x"), new("X-Custom", "kept")]);
        // Another port is another origin (Guzzle's UriComparator).
        var away = await request.GetAsync(origin.Url("/away"));
        Assert.Equal("auth=[] cookie=[] proxy=[] x=[kept]", away.Body());
        var same = await http.Request().WithToken("secret").GetAsync(origin.Url("/here"));
        Assert.Equal("auth=[Bearer secret]", same.Body());
    }

    [Fact]
    public async Task A_post_redirected_with_303_becomes_a_get_without_its_body()
    {
        await using var server = await M24TestServer.StartAsync(context =>
        {
            if (context.Request.Path == "/form")
            {
                context.Response.StatusCode = 303;
                context.Response.Headers.Location = "/done";
                return Task.CompletedTask;
            }
            return context.Response.WriteAsync($"{context.Request.Method} {context.Request.ContentLength ?? 0}");
        });
        Assert.Equal("GET 0", (await Factory().PostAsync(server.Url("/form"), new Dictionary<string, object?> { ["a"] = 1 })).Body());
    }

    [Fact]
    public async Task Tls_is_verified_unless_turned_off()
    {
        await using var server = await M24TestServer.StartAsync(context => context.Response.WriteAsync("secure"), tls: true);
        var http = Factory();
        var error = await Assert.ThrowsAsync<ConnectionException>(() => http.GetAsync(server.Url("/")));
        Assert.Contains("SSL", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("secure", (await http.Request().WithoutVerifying().GetAsync(server.Url("/"))).Body());
        // Turning verification off for one request does not turn it off for the next.
        await Assert.ThrowsAsync<ConnectionException>(() => http.GetAsync(server.Url("/")));
    }

    [Fact]
    public async Task Private_networks_can_be_refused()
    {
        await using var server = await M24TestServer.StartAsync(context => context.Response.WriteAsync("internal"));
        var http = Factory();
        Assert.Equal("internal", (await http.GetAsync(server.Url("/"))).Body());
        var error = await Assert.ThrowsAsync<ConnectionException>(() => http.Request().DenyPrivateNetworks().GetAsync(server.Url("/")));
        Assert.Contains("private", error.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ConnectionException>(() => http.Request().DenyPrivateNetworks().GetAsync($"http://localhost:{server.Port}/"));
    }

    [Fact]
    public async Task Ipv4_mapped_ipv6_addresses_are_refused()
    {
        // The guard checks the address connected to (every connection, redirects included), not the URL's text.
        await using var target = await M24TestServer.StartAsync(context => context.Response.WriteAsync("internal"));
        var http = Factory();
        await Assert.ThrowsAsync<ConnectionException>(() => http.Request().DenyPrivateNetworks().GetAsync($"http://[::ffff:127.0.0.1]:{target.Port}/"));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.1", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd00::1", true)]
    [InlineData("::ffff:10.0.0.1", true)]
    [InlineData("::127.0.0.1", true)]          // ::/96 IPv4-compatible
    [InlineData("::10.0.0.1", true)]
    [InlineData("::8.8.8.8", false)]
    [InlineData("::ffff:0:127.0.0.1", true)]   // ::ffff:0:0/96 IPv4-translated
    [InlineData("::ffff:0:169.254.169.254", true)]
    [InlineData("::ffff:0:8.8.8.8", false)]
    [InlineData("100::1", true)]               // 100::/64 discard-only
    [InlineData("100:0:0:1::1", false)]
    [InlineData("64:ff9b::10.0.0.1", true)]
    [InlineData("2002:a00:1::", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("2606:4700:4700::1111", false)]
    public void Private_ranges(string address, bool isPrivate)
        => Assert.Equal(isPrivate, PrivateNetworkGuard.IsPrivate(IPAddress.Parse(address)));

    [Fact]
    public async Task Response_size_can_be_limited()
    {
        await using var server = await M24TestServer.StartAsync(async context =>
        {
            if (context.Request.Path == "/chunked")
            {
                for (var i = 0; i < 10; i++)
                {
                    await context.Response.WriteAsync(new string('x', 1000));
                    await context.Response.Body.FlushAsync();
                }
                return;
            }
            context.Response.ContentLength = 5000;
            await context.Response.WriteAsync(new string('y', 5000));
        });
        var http = Factory();
        await Assert.ThrowsAsync<ResponseTooLargeException>(() => http.Request().MaxResponseSize(1000).GetAsync(server.Url("/declared")));
        await Assert.ThrowsAsync<ResponseTooLargeException>(() => http.Request().MaxResponseSize(1000).GetAsync(server.Url("/chunked")));
        Assert.Equal(10_000, (await http.Request().MaxResponseSize(20_000).GetAsync(server.Url("/chunked"))).BodyBytes.Length);
    }
}

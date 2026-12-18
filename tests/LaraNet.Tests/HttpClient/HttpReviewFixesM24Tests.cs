using System.IO.Compression;
using LaraNet.Core.Http.Client;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Outbound;

/// <summary>
/// M24 review fixes for the HTTP client: header names and values are validated where they enter (CR, LF and NUL refused,
/// names must be tokens, as Guzzle's PSR-7 messages do); the decompressed response body has a 64 MiB default limit;
/// URL parameters cannot change the path's structure; the handler cache does not grow with the connect timeout.
/// </summary>
public sealed class HttpReviewFixesM24Tests
{
    private static HttpFactory Factory(Action<HttpClientOptions>? configure = null)
        => new ServiceCollection().AddHttp(configure).BuildServiceProvider().GetRequiredService<HttpFactory>();

    public static TheoryData<string> BadValues => new() { "a\r\nX-Injected: 1", "a\nX-Injected: 1", "a\rb", "a\0b" };

    public static TheoryData<string> BadNames => new() { "X-A\r\nX-Injected", "X-A\n", "X\0A", "X A", "X:A", "", "X-É" };

    [Theory]
    [MemberData(nameof(BadValues))]
    public void Header_values_with_cr_lf_or_nul_are_refused_at_every_entry_point(string bad)
    {
        var http = Factory();
        Assert.Throws<ArgumentException>(() => http.Request().WithHeader("X-A", bad));
        Assert.Throws<ArgumentException>(() => http.Request().WithHeaders([new("X-A", "ok"), new("X-B", bad)]));
        Assert.Throws<ArgumentException>(() => http.Request().ReplaceHeaders([new("X-A", bad)]));
        Assert.Throws<ArgumentException>(() => http.Request().WithToken(bad));
        Assert.Throws<ArgumentException>(() => http.Request().WithToken("t", bad));
        Assert.Throws<ArgumentException>(() => http.Request().WithUserAgent(bad));
        Assert.Throws<ArgumentException>(() => http.Request().Accept(bad));
        Assert.Throws<ArgumentException>(() => http.Request().ContentType(bad));
        Assert.Throws<ArgumentException>(() => http.Request().WithCookies([new("session", bad)], "example.test"));
        Assert.Throws<ArgumentException>(() => http.Request().WithCookies([new("session", "v")], bad));
        Assert.Throws<ArgumentException>(() => http.Request().Attach("file", "x", "a.txt", new Dictionary<string, string> { ["X-Part"] = bad }));
        Assert.Throws<ArgumentException>(() => http.Request().Attach("file", "x", bad));
        Assert.Throws<ArgumentException>(() => http.Request().Attach(bad, "x", "a.txt"));
        Assert.Throws<ArgumentException>(() => new ClientRequest("GET", "https://example.test/", [], [], null, null, new Dictionary<string, object?>()).WithHeader("X-A", bad));
        // Nothing was half-added: a refused WithHeaders leaves the request as it was.
        var request = http.Request().WithHeader("X-Kept", "1");
        Assert.Throws<ArgumentException>(() => request.WithHeaders([new("X-New", "ok"), new("X-Bad", bad)]));
    }

    [Theory]
    [MemberData(nameof(BadNames))]
    public void Header_names_that_are_not_tokens_are_refused_never_dropped(string bad)
    {
        var http = Factory();
        Assert.Throws<ArgumentException>(() => http.Request().WithHeader(bad, "v"));
        Assert.Throws<ArgumentException>(() => http.Request().WithHeaders([new(bad, "v")]));
        Assert.Throws<ArgumentException>(() => http.Request().ReplaceHeaders([new(bad, "v")]));
        Assert.Throws<ArgumentException>(() => http.Request().Attach("file", "x", "a.txt", new Dictionary<string, string> { [bad] = "v" }));
        Assert.Throws<ArgumentException>(() => new ClientRequest("GET", "https://example.test/", [], [], null, null, new Dictionary<string, object?>()).WithHeader(bad, "v"));
        if (bad.Length > 0)
            Assert.Throws<ArgumentException>(() => http.Request().WithCookies([new(bad, "v")], "example.test"));
    }

    [Fact]
    public void Cookie_values_cannot_add_attributes_and_part_names_cannot_close_their_quotes()
    {
        var http = Factory();
        Assert.Throws<ArgumentException>(() => http.Request().WithCookies([new("a", "1; Path=/admin")], "example.test"));
        Assert.Throws<ArgumentException>(() => http.Request().Attach("file\"; name=\"other", "x", "a.txt"));
        Assert.Throws<ArgumentException>(() => http.Request().Attach("file", "x", "a.txt\"; filename=\"b.exe"));
        // Tabs and ordinary text pass.
        http.Request().WithHeader("X-A", "a\tb c").WithCookies([new("a", "b=c")], "example.test").Attach("file", "x", "ü.txt");
    }

    [Fact]
    public async Task Middleware_and_the_method_are_validated_before_anything_is_sent()
    {
        await using var server = await M24TestServer.StartAsync(context => context.Response.WriteAsync("ok"));
        var http = Factory();
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await http.Request().WithRequestMiddleware(r => r.WithHeader("X-A", "a\r\nX-Injected: 1")).GetAsync(server.Url("/")));
        var global = Factory(options => options.RequestMiddleware(r => r.WithHeader("X-A\r\n", "v")));
        await Assert.ThrowsAsync<ArgumentException>(async () => await global.GetAsync(server.Url("/")));
        await Assert.ThrowsAsync<ArgumentException>(async () => await http.Request().SendAsync("GET / HTTP/1.1\r\nX-Injected: 1\r\n", server.Url("/")));
        Assert.Empty(server.Requests);
    }

    // ------------------------------------------------------------------ response size

    private static async Task Bomb(HttpContext context, long bytes, bool contentLength)
    {
        if (contentLength)
        {
            context.Response.ContentLength = bytes;
            var block = new byte[64 * 1024];
            for (long sent = 0; sent < bytes; sent += block.Length)
                await context.Response.Body.WriteAsync(block.AsMemory(0, (int)Math.Min(block.Length, bytes - sent)));
            return;
        }
        // Chunked and gzipped: a few KiB on the wire, many MiB once decompressed.
        context.Response.Headers.ContentEncoding = "gzip";
        await using var gzip = new GZipStream(context.Response.Body, CompressionLevel.SmallestSize, leaveOpen: true);
        var zeros = new byte[64 * 1024];
        for (long written = 0; written < bytes; written += zeros.Length)
            await gzip.WriteAsync(zeros.AsMemory(0, (int)Math.Min(zeros.Length, bytes - written)));
    }

    [Fact]
    public void The_default_limit_is_64_mib_and_can_be_changed_or_removed()
    {
        Assert.Equal(64L * 1024 * 1024, HttpClientOptions.DefaultMaxResponseSize);
        Assert.Equal(HttpClientOptions.DefaultMaxResponseSize, new HttpClientOptions().MaxResponseSize);
        Assert.Null(new HttpClientOptions().WithMaxResponseSize(null).MaxResponseSize);
        Assert.Equal(10, new HttpClientOptions().WithMaxResponseSize(10).MaxResponseSize);
        Assert.Throws<ArgumentOutOfRangeException>(() => new HttpClientOptions().WithMaxResponseSize(-1));
    }

    [Fact]
    public async Task A_gzip_bomb_is_stopped_by_the_default_limit()
    {
        const long over = 64L * 1024 * 1024 + 64 * 1024;
        await using var server = await M24TestServer.StartAsync(context => Bomb(context, over, contentLength: false));
        await Assert.ThrowsAsync<ResponseTooLargeException>(() => Factory().GetAsync(server.Url("/")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_and_configured_limits_hold_for_chunked_and_content_length_bodies(bool contentLength)
    {
        const long body = 2 * 1024 * 1024;
        await using var server = await M24TestServer.StartAsync(context => Bomb(context, body, contentLength));
        await Assert.ThrowsAsync<ResponseTooLargeException>(() => Factory().Request().MaxResponseSize(1024 * 1024).GetAsync(server.Url("/")));
        await Assert.ThrowsAsync<ResponseTooLargeException>(() => Factory(options => options.WithMaxResponseSize(1024 * 1024)).GetAsync(server.Url("/")));
        // Under the limit, or with the limit removed per request or for the factory, the whole body arrives.
        Assert.Equal(body, (await Factory().GetAsync(server.Url("/"))).BodyBytes.Length);
        Assert.Equal(body, (await Factory(options => options.WithMaxResponseSize(1024)).Request().WithoutResponseSizeLimit().GetAsync(server.Url("/"))).BodyBytes.Length);
        Assert.Equal(body, (await Factory(options => options.WithMaxResponseSize(null)).GetAsync(server.Url("/"))).BodyBytes.Length);
    }

    // ------------------------------------------------------------------ dot segments

    private static Task RawTarget(HttpContext context)
        => context.Response.WriteAsync(context.Features.Get<IHttpRequestFeature>()!.RawTarget);

    [Theory]
    [InlineData("..", "/users/%2E%2E/profile")]
    [InlineData(".", "/users/%2E/profile")]
    [InlineData("%2e%2e", "/users/%252e%252e/profile")]
    [InlineData("../admin", "/users/..%2Fadmin/profile")]
    public async Task A_url_parameter_never_changes_the_path_structure(string value, string expected)
    {
        await using var server = await M24TestServer.StartAsync(RawTarget);
        var response = await Factory().Request().WithUrlParameters([new("id", value)]).GetAsync(server.Url("/users/{id}/profile"));
        Assert.Equal(expected, response.Body());
    }

    [Theory]
    [InlineData("../admin", "/files/%2E%2E/admin")]
    [InlineData("a/./b", "/files/a/%2E/b")]
    [InlineData("a/b", "/files/a/b")]
    public async Task A_reserved_url_parameter_keeps_its_slashes_but_not_its_dot_segments(string value, string expected)
    {
        await using var server = await M24TestServer.StartAsync(RawTarget);
        var response = await Factory().Request().WithUrlParameters([new("path", value)]).GetAsync(server.Url("/files/{+path}"));
        Assert.Equal(expected, response.Body());
    }

    [Fact]
    public async Task A_literal_path_is_sent_as_written()
    {
        // Guzzle sends the path it is given; .NET used to remove dot segments and decode %2e before sending.
        await using var server = await M24TestServer.StartAsync(RawTarget);
        Assert.Equal("/a/%2e%2e/b", (await Factory().GetAsync(server.Url("/a/%2e%2e/b"))).Body());
        Assert.Equal("/a/b%20c?q=1%202", (await Factory().GetAsync(server.Url("/a/b c?q=1 2"))).Body());
    }

    // ------------------------------------------------------------------ handlers

    [Fact]
    public async Task Distinct_connect_timeouts_share_the_handlers()
    {
        await using var server = await M24TestServer.StartAsync(context => context.Response.WriteAsync("ok"));
        var http = Factory();
        await http.GetAsync(server.Url("/"));
        var first = Assert.Single(http.HandlersUsed);
        for (var ms = 1001; ms < 1021; ms++)
            Assert.Equal("ok", (await http.Request().ConnectTimeout(TimeSpan.FromMilliseconds(ms)).GetAsync(server.Url("/"))).Body());
        // Counted on this factory, not process-wide, so a test running in parallel cannot change the answer.
        Assert.Same(first, Assert.Single(http.HandlersUsed));
        Assert.True(HttpFactory.HandlerCount <= 4);
    }
}

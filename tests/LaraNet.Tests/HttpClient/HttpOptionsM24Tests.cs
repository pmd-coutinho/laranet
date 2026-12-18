using System.Text;
using LaraNet.Core.Http.Client;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using FakeHttp = LaraNet.Testing.Fakes.Http;

namespace LaraNet.Tests.Outbound;

/// <summary>
/// M24: the request options the other client tests do not reach: cookies for one domain, a sink, the before-sending
/// and after-response callbacks, global options, attributes, the response's headers, cookies and effective URI, and
/// data the client refuses to encode by reflection.
/// </summary>
public sealed class HttpOptionsM24Tests
{
    private static HttpFactory Factory(Action<HttpClientOptions>? configure = null)
        => new ServiceCollection().AddHttp(configure).BuildServiceProvider().GetRequiredService<HttpFactory>();

    private static Task CookieEcho(HttpContext context)
    {
        context.Response.Headers.Append("Set-Cookie", "session=abc; Path=/; HttpOnly");
        context.Response.Headers.Append("X-Twice", "one");
        context.Response.Headers.Append("X-Twice", "two");
        return context.Response.WriteAsync(context.Request.Headers.Cookie.ToString());
    }

    [Fact]
    public async Task Cookies_are_sent_only_to_their_domain()
    {
        await using var server = await M24TestServer.StartAsync(CookieEcho);
        var http = Factory();
        var host = new Uri(server.BaseUrl).Host;

        var sent = await http.Request().WithCookies([new("theme", "dark")], host).GetAsync(server.Url("/"));
        Assert.Equal("theme=dark", sent.Body());
        var elsewhere = await http.Request().WithCookies([new("theme", "dark")], "other.test").GetAsync(server.Url("/"));
        Assert.Equal("", elsewhere.Body());
    }

    [Fact]
    public async Task Responses_expose_headers_cookies_and_the_effective_uri()
    {
        await using var server = await M24TestServer.StartAsync(CookieEcho);
        var response = await Factory().GetAsync(server.Url("/where?x=1"));
        Assert.Equal("abc", response.Cookies()["session"]);
        Assert.Equal(["one", "two"], response.Headers()["X-Twice"]);
        Assert.Equal("one", response.Header("X-Twice"));
        Assert.Equal(server.Url("/where?x=1"), response.EffectiveUri!.ToString());
    }

    [Fact]
    public async Task A_sink_receives_the_body()
    {
        await using var server = await M24TestServer.StartAsync(context => context.Response.WriteAsync("streamed body"));
        using var sink = new MemoryStream();
        var response = await Factory().Request().Sink(sink).GetAsync(server.Url("/"));
        Assert.Equal("streamed body", Encoding.UTF8.GetString(sink.ToArray()));
        Assert.Equal("streamed body", response.Body());
    }

    [Fact]
    public async Task Before_sending_and_after_response_see_every_exchange()
    {
        await using var server = await M24TestServer.StartAsync(context => context.Response.WriteAsync(context.Request.Headers["X-Added"].ToString()));
        var seen = new List<string>();
        var response = await Factory().Request()
            .BeforeSending(request => seen.Add(request.Method + " " + request.Url))
            .BeforeSending((request, _) => request.WithHeader("X-Added", "by callback"))
            .AfterResponse(r => new ClientResponse(299, r.BodyBytes, []))
            .GetAsync(server.Url("/b"));
        Assert.Equal([$"GET {server.Url("/b")}"], seen);
        Assert.Equal("by callback", response.Body());
        Assert.Equal(299, response.Status);
    }

    [Fact]
    public async Task Global_options_apply_to_every_request_unless_left_out()
    {
        await using var server = await M24TestServer.StartAsync(context => context.Response.WriteAsync(context.Request.Headers.UserAgent.ToString()));
        var http = Factory(options => options.Global(r => r.WithUserAgent("global-agent")));
        Assert.Equal("global-agent", (await http.GetAsync(server.Url("/"))).Body());
        Assert.NotEqual("global-agent", (await http.WithoutGlobalConfiguration().GetAsync(server.Url("/"))).Body());
    }

    [Fact]
    public async Task Attributes_reach_the_recorded_request()
    {
        var services = new ServiceCollection().AddHttp().BuildServiceProvider();
        using var _ = services;
        using var fake = FakeHttp.Fake(services);
        await services.GetRequiredService<HttpFactory>().Request().WithAttributes([new("tenant", 7)]).GetAsync("https://api.test/a");
        fake.AssertSent(request => Equals(request.Attributes()["tenant"], 7));
    }

    [Fact]
    public async Task Objects_are_refused_without_a_source_generated_type()
    {
        var http = Factory();
        var error = await Assert.ThrowsAsync<ArgumentException>(() => http.PostAsync("https://api.test/a", new { Name = "x" }));
        Assert.Contains("without reflection", error.Message, StringComparison.Ordinal);
        Assert.Contains("JsonTypeInfo", error.Message, StringComparison.Ordinal);
    }
    [Fact]
    public async Task File_and_response_pushes_and_on_error()
    {
        var services = new ServiceCollection().AddHttp().BuildServiceProvider();
        using var _ = services;
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "from a file");
            // An empty stub list: Fake() without stubs would answer every request first, as Laravel's Http::fake() does.
            using var fake = FakeHttp.Fake(services, []);
            var sequence = fake.FakeSequence("files.test/*").PushFile(path).PushResponse(FakeHttp.Response("boom", 500));
            var http = services.GetRequiredService<HttpFactory>();

            Assert.Equal("from a file", (await http.GetAsync("https://files.test/1")).Body());
            Assert.False(sequence.IsEmpty());
            var failed = await http.GetAsync("https://files.test/2");
            Assert.True(sequence.IsEmpty());

            var errors = 0;
            failed.OnError(_ => errors++);
            Assert.Equal(1, errors);
            Assert.Equal(500, failed.Status);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

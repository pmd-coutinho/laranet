using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LaraNet.Core.Events;
using LaraNet.Core.Http.Client;
using LaraNet.Core.Http.Client.Events;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Outbound;

public sealed record M24Repo(string Name, int Stars);

[JsonSerializable(typeof(M24Repo))]
internal sealed partial class M24RepoJson : JsonSerializerContext;

/// <summary>
/// M24: the HTTP client over a real socket (a local Kestrel server): verbs and bodies, headers and tokens, JSON reading,
/// attachments, named clients with a base URL, timeouts, retries, pools, events and handler reuse.
/// </summary>
public sealed class HttpClientM24Tests
{
    private static HttpFactory Factory(Action<HttpClientOptions>? configure = null, Action<IServiceCollection>? services = null)
    {
        var collection = new ServiceCollection().AddHttp(configure);
        services?.Invoke(collection);
        return collection.BuildServiceProvider().GetRequiredService<HttpFactory>();
    }

    private static Task Echo(HttpContext context)
    {
        var request = context.Request;
        var body = new StreamReader(request.Body).ReadToEnd();
        var json = new JsonObject
        {
            ["method"] = request.Method,
            ["path"] = request.Path.Value,
            ["query"] = request.QueryString.Value,
            ["content_type"] = request.ContentType,
            ["authorization"] = request.Headers.Authorization.ToString(),
            ["user_agent"] = request.Headers.UserAgent.ToString(),
            ["x_a"] = request.Headers["X-A"].ToString(),
            ["body"] = body,
        };
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(json.ToJsonString());
    }

    [Fact]
    public async Task Verbs_bodies_and_headers_reach_the_server()
    {
        await using var server = await M24TestServer.StartAsync(Echo);
        var http = Factory();

        var get = await http.WithHeaders([new("X-A", "1")]).WithToken("secret-token").GetAsync(server.Url("/items"), new Dictionary<string, object?> { ["page"] = 2 });
        Assert.True(get.Successful());
        Assert.Equal("GET", get["method"]!.GetValue<string>());
        Assert.Equal("?page=2", get["query"]!.GetValue<string>());
        Assert.Equal("Bearer secret-token", get["authorization"]!.GetValue<string>());
        Assert.Equal("1", get["x_a"]!.GetValue<string>());
        Assert.Null(get["content_type"]);
        Assert.Equal("application/json", get.Header("Content-Type"));

        var json = await http.PostAsync(server.Url("/items"), new Dictionary<string, object?> { ["name"] = "x", ["path"] = "/a" });
        Assert.Equal("application/json", json["content_type"]!.GetValue<string>());
        Assert.Equal("{\"name\":\"x\",\"path\":\"\\/a\"}", json["body"]!.GetValue<string>());

        var form = await http.AsForm().PutAsync(server.Url("/items/1"), new Dictionary<string, object?> { ["name"] = "a b", ["tags"] = new object[] { "x" } });
        Assert.Equal("PUT", form["method"]!.GetValue<string>());
        Assert.Equal("application/x-www-form-urlencoded", form["content_type"]!.GetValue<string>());
        Assert.Equal("name=a+b&tags%5B0%5D=x", form["body"]!.GetValue<string>());

        var patch = await http.Request().WithUserAgent("LaraNet-Test").PatchAsync(server.Url("/items/1"), new Dictionary<string, object?> { ["n"] = 1 });
        Assert.Equal("LaraNet-Test", patch["user_agent"]!.GetValue<string>());

        var delete = await http.DeleteAsync(server.Url("/items/1"));
        Assert.Equal("DELETE", delete["method"]!.GetValue<string>());
        Assert.Equal("", delete["body"]!.GetValue<string>());

        var head = await http.HeadAsync(server.Url("/items"));
        Assert.Equal(200, head.Status);
        Assert.Empty(head.BodyBytes);

        var basic = await http.Request().WithBasicAuth("user", "p@ss").GetAsync(server.Url("/basic"));
        Assert.Equal("Basic dXNlcjpwQHNz", basic["authorization"]!.GetValue<string>());
    }

    [Fact]
    public async Task Json_and_collect_read_the_response()
    {
        await using var server = await M24TestServer.StartAsync(context =>
        {
            context.Response.ContentType = "application/json";
            return context.Response.WriteAsync(context.Request.Path == "/repo"
                ? "{\"Name\":\"laranet\",\"Stars\":5,\"owner\":{\"login\":\"x\"}}"
                : "{\"data\":[{\"id\":1},{\"id\":2}]}");
        });
        var http = Factory();
        var repo = await http.GetAsync(server.Url("/repo"));
        Assert.Equal("x", repo.Json("owner.login")!.GetValue<string>());
        Assert.Equal("fallback", repo.Json("owner.missing", "fallback")!.GetValue<string>());
        Assert.Equal(new M24Repo("laranet", 5), repo.Json(M24RepoJson.Default.M24Repo));
        var list = await http.GetAsync(server.Url("/list"));
        Assert.Equal([1, 2], list.Collect("data").Select(item => item!["id"]!.GetValue<int>()));
        Assert.False(list.Failed());
    }

    [Fact]
    public async Task Attachments_are_sent_as_multipart()
    {
        await using var server = await M24TestServer.StartAsync(async context =>
        {
            var form = await context.Request.ReadFormAsync();
            var file = form.Files["photo"]!;
            using var reader = new StreamReader(file.OpenReadStream());
            await context.Response.WriteAsync($"{form["title"]}|{file.FileName}|{await reader.ReadToEndAsync()}");
        });
        var http = Factory();
        var response = await http.Request().Attach("photo", "image-bytes", "photo.jpg").PostAsync(server.Url("/upload"), new Dictionary<string, object?> { ["title"] = "Hi" });
        Assert.Equal("Hi|photo.jpg|image-bytes", response.Body());
        Assert.StartsWith("multipart/form-data; boundary=", server.Requests[^1].Headers.ContentType.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Named_clients_have_a_base_url_and_headers()
    {
        await using var server = await M24TestServer.StartAsync(Echo);
        var http = Factory(options => options.Client("github", request => request.BaseUrl(server.BaseUrl + "/api/").WithToken("named").AcceptJson()));
        var response = await http.Client("github").GetAsync("repos/laranet");
        Assert.Equal("/api/repos/laranet", response["path"]!.GetValue<string>());
        Assert.Equal("Bearer named", response["authorization"]!.GetValue<string>());
        Assert.Throws<InvalidOperationException>(() => http.Client("missing"));
    }

    [Fact]
    public async Task Timeouts_end_slow_requests()
    {
        var release = new TaskCompletionSource();
        await using var server = await M24TestServer.StartAsync(async context =>
        {
            await Task.WhenAny(release.Task, Task.Delay(TimeSpan.FromSeconds(20)));
            await context.Response.WriteAsync("late");
        });
        var http = Factory();
        var started = System.Diagnostics.Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<ConnectionException>(() => http.Timeout(TimeSpan.FromMilliseconds(300)).GetAsync(server.Url("/slow")));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), started.Elapsed.ToString());
        Assert.Contains("timed out", error.Message, StringComparison.Ordinal);
        release.SetResult();
    }

    [Fact]
    public async Task Connection_failures_are_connection_exceptions()
    {
        var port = TestPorts.Free(); // nothing listens there
        var http = Factory();
        await Assert.ThrowsAsync<ConnectionException>(() => http.Timeout(TimeSpan.FromSeconds(5)).GetAsync($"http://127.0.0.1:{port}/"));
        await Assert.ThrowsAsync<ConnectionException>(() => http.GetAsync("ftp://127.0.0.1/file"));
    }

    [Fact]
    public async Task Retries_wait_and_try_again()
    {
        var attempts = 0;
        await using var server = await M24TestServer.StartAsync(context =>
        {
            context.Response.StatusCode = Interlocked.Increment(ref attempts) < 3 ? 503 : 200;
            return context.Response.WriteAsync("attempt " + attempts);
        });
        var http = Factory();
        var started = System.Diagnostics.Stopwatch.StartNew();
        var response = await http.Request().Retry(3, 50).GetAsync(server.Url("/flaky"));
        Assert.Equal(200, response.Status);
        Assert.Equal(3, attempts);
        Assert.True(started.ElapsedMilliseconds >= 100, started.ElapsedMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture));

        attempts = 0;
        var error = await Assert.ThrowsAsync<RequestException>(() => http.Request().Retry(2, 0).GetAsync(server.Url("/flaky")));
        Assert.Equal(503, error.Response.Status);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task Pools_send_concurrently_and_keep_their_order()
    {
        var inFlight = 0;
        var peakInFlight = 0;
        var bothInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await M24TestServer.StartAsync(async context =>
        {
            if (context.Request.Path == "/slow")
            {
                var current = Interlocked.Increment(ref inFlight);
                int prev;
                while (current > (prev = Volatile.Read(ref peakInFlight)))
                    Interlocked.CompareExchange(ref peakInFlight, current, prev);
                if (current >= 2)
                    bothInFlight.TrySetResult();
                try
                {
                    await bothInFlight.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            }
            await context.Response.WriteAsync(context.Request.Path.Value!);
        });
        var http = Factory();
        var results = await http.PoolAsync(pool =>
        {
            pool.As("slow").Get(server.Url("/slow"));
            pool.As("slow2").Get(server.Url("/slow"));
            pool.As("fast").Get(server.Url("/fast"));
        });
        Assert.True(bothInFlight.Task.IsCompletedSuccessfully, "Expected both /slow requests to be in flight concurrently.");
        Assert.True(peakInFlight >= 2, $"Expected at least 2 concurrent /slow requests, saw {peakInFlight}.");
        Assert.Equal(["slow", "slow2", "fast"], results.Keys);
        Assert.Equal("/fast", results["fast"].Body());
        Assert.Throws<InvalidOperationException>(() => http.PoolAsync(pool =>
        {
            pool.As("x").Get(server.Url("/a"));
            pool.As("x").Get(server.Url("/b"));
        }).GetAwaiter().GetResult());
    }

    [Fact]
    public async Task Events_are_dispatched()
    {
        await using var server = await M24TestServer.StartAsync(context => context.Response.WriteAsync("ok"));
        var seen = new List<string>();
        var http = Factory(services: s => s.AddEvents(events => events
            .Listen<RequestSending>(e => { lock (seen) seen.Add("sending " + e.Request.Method); })
            .Listen<ResponseReceived>(e => { lock (seen) seen.Add("received " + e.Response.Status); })
            .Listen<ConnectionFailed>(e => { lock (seen) seen.Add("failed"); })));
        await http.GetAsync(server.Url("/"));
        await Assert.ThrowsAsync<ConnectionException>(() => http.Timeout(TimeSpan.FromSeconds(5)).GetAsync($"http://127.0.0.1:{TestPorts.Free()}/"));
        Assert.Equal(["sending GET", "received 200", "sending GET", "failed"], seen);
    }

    [Fact]
    public async Task Before_sending_and_middleware_shape_the_request()
    {
        await using var server = await M24TestServer.StartAsync(Echo);
        var http = Factory(options => options.RequestMiddleware(request => request.WithHeader("X-A", "global")));
        var response = await http.Request()
            .WithResponseMiddleware(r => new ClientResponse(r.Status, r.BodyBytes, [.. r.Headers().Select(h => new KeyValuePair<string, string>(h.Key, h.Value[0])), new("X-Seen", "yes")]))
            .GetAsync(server.Url("/mw"));
        Assert.Equal("global", response["x_a"]!.GetValue<string>());
        Assert.Equal("yes", response.Header("X-Seen"));
        var plain = await http.WithoutGlobalConfiguration().GetAsync(server.Url("/mw"));
        Assert.Equal("", plain["x_a"]!.GetValue<string>());
    }

    [Fact]
    public async Task Handlers_are_reused()
    {
        await using var server = await M24TestServer.StartAsync(context => context.Response.WriteAsync("ok"));
        var http = Factory();
        await http.GetAsync(server.Url("/"));
        var shared = Assert.Single(http.HandlersUsed);
        for (var i = 0; i < 20; i++)
        {
            var other = Factory();
            await other.Timeout(TimeSpan.FromSeconds(5)).GetAsync(server.Url("/"));
            // Same TLS, connect-timeout and private-network settings: the same handler, whatever the factory or timeout.
            // Counted per factory, so handlers other tests create in parallel do not count.
            Assert.Same(shared, Assert.Single(other.HandlersUsed));
        }
    }
}

using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LaraNet.Core.Events;
using LaraNet.Core.Http.Client;
using LaraNet.Core.Http.Client.Events;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using FakeHttp = LaraNet.Testing.Fakes.Http;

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

    [Fact]
    public async Task Direct_get_and_typed_post_fast_paths_preserve_bodies_headers_and_large_payloads()
    {
        var large = new string('L', 40_000);
        await using var server = await M24TestServer.StartAsync(async context =>
        {
            if (context.Request.Path == "/large")
            {
                context.Response.Headers["X-Size"] = "40000";
                await context.Response.WriteAsync(large);
                return;
            }
            await Echo(context);
        });

        var http = Factory();
        var get = await http.GetAsync(server.Url("/ping?ok=1"));
        Assert.Equal(200, get.Status);
        Assert.Equal("GET", get["method"]!.GetValue<string>());
        Assert.Equal("/ping", get["path"]!.GetValue<string>());
        Assert.Equal("?ok=1", get["query"]!.GetValue<string>());

        var posted = await http.PostAsync(server.Url("/items"), new Dictionary<string, object?> { ["id"] = 7, ["name"] = "Ada" });
        Assert.Equal(200, posted.Status);
        Assert.Equal("POST", posted["method"]!.GetValue<string>());
        Assert.Contains("application/json", posted["content_type"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"name\":\"Ada\"", posted["body"]!.GetValue<string>(), StringComparison.Ordinal);

        var big = await http.GetAsync(server.Url("/large"));
        Assert.Equal(200, big.Status);
        Assert.Equal("40000", big.Header("X-Size"));
        Assert.Equal(large, big.Body());
    }

    [Fact]
    public async Task Reused_pending_request_never_leaks_cookies_or_content_type_across_sends()
    {
        var seen = new List<(string Method, string Url, IReadOnlyList<string> Cookies, IReadOnlyList<string> ContentTypes)>();
        var services = new ServiceCollection().AddHttp().BuildServiceProvider();
        using var fake = FakeHttp.Fake(services, [new("*", (Func<ClientRequest, object?>)(request =>
        {
            var cookies = request.Headers().TryGetValue("Cookie", out var c) ? c : [];
            var contentTypes = request.Headers().TryGetValue("Content-Type", out var ct) ? ct : [];
            seen.Add((request.Method, request.Url, cookies, contentTypes));
            return FakeHttp.Response("ok", 200);
        }))]);
        var http = services.GetRequiredService<HttpFactory>();

        var pending = http.Request().WithHeader("X-Trace", "1")
            .WithCookies(new Dictionary<string, string> { ["session"] = "secret" }, "a.example");

        await pending.GetAsync("http://a.example/one");
        await pending.GetAsync("http://a.example/two");
        await pending.GetAsync("http://b.example/other");

        Assert.Equal(["session=secret"], seen[0].Cookies);
        Assert.Equal(["session=secret"], seen[1].Cookies);
        Assert.Empty(seen[2].Cookies);

        seen.Clear();
        var postThenGet = http.Request().WithHeader("X-Trace", "1");
        await postThenGet.PostAsync("http://a.example/items", new Dictionary<string, object?> { ["name"] = "Ada" });
        await postThenGet.GetAsync("http://a.example/items");

        Assert.Equal(["application/json"], seen[0].ContentTypes);
        Assert.Empty(seen[1].ContentTypes);

        // Also verify the real-socket direct path (no fake, copyHeaders: false in SendDirectAsync).
        await using var server = await M24TestServer.StartAsync(Echo);
        var realHttp = Factory();
        var direct = realHttp.Request().WithHeader("X-Trace", "1");
        var postRes = await direct.PostAsync(server.Url("/items"), new Dictionary<string, object?> { ["name"] = "Ada" });
        var getRes = await direct.GetAsync(server.Url("/items"));
        Assert.Contains("application/json", postRes["content_type"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.True(string.IsNullOrEmpty(getRes["content_type"]?.GetValue<string>()));
    }

    [Fact]
    public async Task Head_204_and_304_with_content_length_return_empty_body_without_reading()
    {
        await using var server = await M24TestServer.StartAsync(context =>
        {
            if (context.Request.Method == "HEAD")
            {
                context.Response.StatusCode = 200;
                context.Response.ContentLength = 12_345;
                return Task.CompletedTask;
            }
            return context.Response.WriteAsync("ok");
        });

        var http = Factory();
        var head = await http.HeadAsync(server.Url("/file"));
        Assert.Equal(200, head.Status);
        Assert.Empty(head.BodyBytes);

        // Kestrel forbids setting Content-Length on 204/304, so test raw HTTP/1.1 servers sending them.
        foreach (var (status, reason) in new[] { (204, "No Content"), (304, "Not Modified") })
        {
            using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var serverTask = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                var reqBuf = new byte[1024];
                _ = await stream.ReadAsync(reqBuf);
                var raw = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {reason}\r\nContent-Length: 12345\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(raw);
                await stream.FlushAsync();
            });

            var response = await http.GetAsync($"http://127.0.0.1:{port}/{status}");
            Assert.Equal(status, response.Status);
            Assert.Empty(response.BodyBytes);
            await serverTask;
        }
    }

    [Fact]
    public async Task Hostile_two_gigabyte_content_length_does_not_allocate_up_front()
    {
        static async Task<(int Port, Task ServerTask)> StartHostileServerAsync()
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var serverTask = Task.Run(async () =>
            {
                using (listener)
                using (var client = await listener.AcceptTcpClientAsync())
                await using (var stream = client.GetStream())
                {
                    var reqBuf = new byte[1024];
                    _ = await stream.ReadAsync(reqBuf);
                    var raw = "HTTP/1.1 200 OK\r\nContent-Length: 2147483647\r\nConnection: close\r\n\r\nhi"u8.ToArray();
                    await stream.WriteAsync(raw);
                    await stream.FlushAsync();
                    client.Client.Shutdown(System.Net.Sockets.SocketShutdown.Both);
                }
            });
            return (port, serverTask);
        }

        // Default 64 MiB limit rejects early without reading or allocating 2 GB.
        var (port1, server1) = await StartHostileServerAsync();
        var http = Factory();
        await Assert.ThrowsAsync<ResponseTooLargeException>(() => http.GetAsync($"http://127.0.0.1:{port1}/hostile"));
        await server1;

        // With MaxResponseSize disabled (null), streaming must never allocate 2 GB up front from Content-Length.
        var (port2, server2) = await StartHostileServerAsync();
        var unCapped = Factory(o => o.MaxResponseSize = null);
        try
        {
            var response = await unCapped.GetAsync($"http://127.0.0.1:{port2}/hostile");
            Assert.Equal("hi", response.Body());
        }
        catch (ConnectionException)
        {
            // SocketsHttpHandler may raise IOException/HttpRequestException on premature EOF; wrapped as ConnectionException.
        }
        await server2;
    }

    [Fact]
    public async Task Typed_post_with_custom_non_json_content_type_still_exposes_request_data()
    {
        ClientRequest? captured = null;
        var services = new ServiceCollection().AddHttp().BuildServiceProvider();
        using var fake = FakeHttp.Fake(services, [new("*", (Func<ClientRequest, object?>)(request =>
        {
            captured = request;
            return FakeHttp.Response("ok", 200);
        }))]);
        var http = services.GetRequiredService<HttpFactory>();

        await http.Request().ContentType("application/vnd.acme+custom")
            .PostAsync("http://a.example/repos", new M24Repo("laranet", 42), M24RepoJson.Default.M24Repo);

        Assert.NotNull(captured);
        Assert.Equal("laranet", captured!.Data()["Name"]);
        Assert.Equal(42L, captured.Data()["Stars"]);
    }

    [Fact]
    public async Task Mutating_pending_request_after_send_does_not_mutate_prior_request_snapshots_or_recorded_history()
    {
        // 1. Direct real-socket path (SendDirectAsync): ClientResponse.Request must stay immutable.
        await using var server = await M24TestServer.StartAsync(Echo);
        var realHttp = Factory();
        var direct = realHttp.Request()
            .WithToken("token-one")
            .WithHeader("X-First", "1")
            .WithQueryParameters(new Dictionary<string, object?> { ["page"] = 1 })
            .WithAttributes(new Dictionary<string, object?> { ["trace"] = "first" })
            .WithCookies(new Dictionary<string, string> { ["sid"] = "s1" }, "127.0.0.1");

        var r1 = await direct.GetAsync(server.Url("/one"));

        direct.WithToken("token-two")
            .WithHeader("X-After", "yes")
            .WithHeaders([new("X-Batch", "yes")])
            .ReplaceHeaders([new("X-First", "2")])
            .WithQueryParameters(new Dictionary<string, object?> { ["page"] = 2 })
            .WithAttributes(new Dictionary<string, object?> { ["trace"] = "second" })
            .WithCookies(new Dictionary<string, string> { ["sid"] = "s2" }, "127.0.0.1")
            .WithBody("{\"changed\":true}", "application/json");

        Assert.Equal("Bearer token-one", r1.Request!.Header("Authorization")[0]);
        Assert.Equal("1", r1.Request.Header("X-First")[0]);
        Assert.False(r1.Request.HasHeader("X-After"));
        Assert.False(r1.Request.HasHeader("X-Batch"));
        Assert.Equal("first", r1.Request.Attributes()["trace"]);
        Assert.Contains("page=1", r1.Request.Url, StringComparison.Ordinal);
        Assert.Equal("sid=s1", r1.Request.Header("Cookie")[0]);
        Assert.Empty(r1.Request.BodyBytes);

        // 2. Http.Fake Recorded() path + BeforeSending + attachments/body/query/options.
        var services = new ServiceCollection().AddHttp().BuildServiceProvider();
        using var fake = FakeHttp.Fake(services, [new("*", FakeHttp.Response("ok", 200))]);
        var http = services.GetRequiredService<HttpFactory>();

        string? middlewareSawAddedOnPending = null;
        var pending = http.Request()
            .WithToken("token-one")
            .WithHeader("X-Initial", "a")
            .WithQueryParameters(new Dictionary<string, object?> { ["q"] = "one" })
            .WithAttributes(new Dictionary<string, object?> { ["k"] = "v1" })
            .BeforeSending((_, req) =>
            {
                req.WithHeader("X-Added-On-Pending", "yes");
                return null;
            })
            .WithRequestMiddleware(req =>
            {
                middlewareSawAddedOnPending = req.HasHeader("X-Added-On-Pending") ? req.Header("X-Added-On-Pending")[0] : null;
                return req;
            });

        await pending.GetAsync("http://a.example/first");
        Assert.Null(middlewareSawAddedOnPending);

        pending.WithToken("token-two")
            .WithHeader("X-Second", "b")
            .WithQueryParameters(new Dictionary<string, object?> { ["q"] = "two" })
            .WithAttributes(new Dictionary<string, object?> { ["k"] = "v2" })
            .Attach("file", "hello", "a.txt");

        await pending.PostAsync("http://a.example/second");

        pending.Attach("file2", "world", "b.txt")
            .WithBody("raw-third", "text/plain");

        var recorded = fake.Recorded();
        Assert.Equal(2, recorded.Count);

        var first = recorded[0].Request;
        Assert.Equal("Bearer token-one", first.Header("Authorization")[0]);
        Assert.Equal("a", first.Header("X-Initial")[0]);
        Assert.False(first.HasHeader("X-Added-On-Pending"));
        Assert.False(first.HasHeader("X-Second"));
        Assert.Contains("q=one", first.Url, StringComparison.Ordinal);
        Assert.Equal("v1", first.Attributes()["k"]);
        Assert.Null(first.Parts);

        var second = recorded[1].Request;
        Assert.Equal("Bearer token-two", second.Header("Authorization")[0]);
        Assert.True(second.HasHeader("X-Second"));
        Assert.Equal("v2", second.Attributes()["k"]);
        Assert.NotNull(second.Parts);
        Assert.Single(second.Parts!);
        Assert.Equal("file", second.Parts![0].Name);
    }
}

using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LaraNet.Core.Events;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Client;
using LaraNet.Core.Http.Client.Events;
using LaraNet.Tests.Performance;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;
using FakeHttp = LaraNet.Testing.Fakes.Http;

namespace LaraNet.Tests.Outbound;

public sealed record M24PerfEcho(int Id, string Title, string Status, long Timestamp);

[JsonSerializable(typeof(M24PerfEcho))]
internal sealed partial class M24PerfEchoJson : JsonSerializerContext;

/// <summary>
/// M24 perf-revise-2 regression tests: lazy decompression parity and limits, pooled/bucketed timeout semantics,
/// lazy response headers and request snapshots, fast-path header interactions, fakes and events.
/// </summary>
public sealed class HttpPerfRevise2M24Tests
{
    private static HttpFactory Factory(Action<HttpClientOptions>? configure = null, Action<IServiceCollection>? services = null)
    {
        var collection = new ServiceCollection().AddHttp(configure);
        services?.Invoke(collection);
        return collection.BuildServiceProvider().GetRequiredService<HttpFactory>();
    }

    private static byte[] CompressGzip(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(raw);
        return ms.ToArray();
    }

    private static byte[] CompressBrotli(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var br = new BrotliStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            br.Write(raw);
        return ms.ToArray();
    }

    private static byte[] CompressZlib(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(raw);
        return ms.ToArray();
    }

    private static byte[] CompressRawDeflate(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var def = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            def.Write(raw);
        return ms.ToArray();
    }

    [Fact]
    public async Task Decompression_handles_gzip_xgzip_deflate_zlib_brotli_and_chained_encodings()
    {
        var payload = "Hello LaraNet decompression parity! " + new string('x', 2048);
        var raw = Encoding.UTF8.GetBytes(payload);
        var gzipped = CompressGzip(raw);
        var brotlied = CompressBrotli(raw);
        var zlibbed = CompressZlib(raw);
        var rawDeflated = CompressRawDeflate(raw);
        var chained = CompressGzip(CompressZlib(raw));

        await using var server = await M24TestServer.StartAsync(async ctx =>
        {
            switch (ctx.Request.Path.Value)
            {
                case "/gzip":
                    ctx.Response.Headers.ContentEncoding = "gzip";
                    ctx.Response.ContentLength = gzipped.Length;
                    await ctx.Response.Body.WriteAsync(gzipped);
                    break;
                case "/x-gzip":
                    ctx.Response.Headers.ContentEncoding = "x-gzip";
                    ctx.Response.ContentLength = gzipped.Length;
                    await ctx.Response.Body.WriteAsync(gzipped);
                    break;
                case "/br":
                    ctx.Response.Headers.ContentEncoding = "br";
                    ctx.Response.ContentLength = brotlied.Length;
                    await ctx.Response.Body.WriteAsync(brotlied);
                    break;
                case "/deflate-zlib":
                    ctx.Response.Headers.ContentEncoding = "deflate";
                    ctx.Response.ContentLength = zlibbed.Length;
                    await ctx.Response.Body.WriteAsync(zlibbed);
                    break;
                case "/deflate-raw":
                    ctx.Response.Headers.ContentEncoding = "deflate";
                    ctx.Response.ContentLength = rawDeflated.Length;
                    await ctx.Response.Body.WriteAsync(rawDeflated);
                    break;
                case "/chained":
                    ctx.Response.Headers.ContentEncoding = "deflate, gzip";
                    ctx.Response.ContentLength = chained.Length;
                    await ctx.Response.Body.WriteAsync(chained);
                    break;
            }
        });

        var http = Factory();
        foreach (var path in new[] { "/gzip", "/x-gzip", "/br", "/deflate-zlib", "/deflate-raw", "/chained" })
        {
            var res = await http.GetAsync(server.Url(path));
            Assert.Equal(200, res.Status);
            Assert.Equal(payload, res.Body());
            Assert.Equal(string.Empty, res.Header("Content-Encoding"));
            Assert.Equal(string.Empty, res.Header("Content-Length"));
            Assert.False(res.Headers().ContainsKey("Content-Encoding"));
            Assert.False(res.Headers().ContainsKey("Content-Length"));
        }
    }

    [Fact]
    public async Task Decompression_handles_unknown_encoding_empty_body_head_204_304_and_size_limits()
    {
        var tinyRaw = "hi"u8.ToArray();
        var tinyGzip = CompressGzip(tinyRaw); // wire length > 2 bytes (22 bytes)
        var rawUnknown = "raw-unknown-bytes"u8.ToArray();

        await using var server = await M24TestServer.StartAsync(async ctx =>
        {
            switch (ctx.Request.Path.Value)
            {
                case "/unknown":
                    ctx.Response.Headers.ContentEncoding = "x-custom-codec";
                    ctx.Response.ContentLength = rawUnknown.Length;
                    await ctx.Response.Body.WriteAsync(rawUnknown);
                    break;
                case "/empty-gzip":
                    ctx.Response.Headers.ContentEncoding = "gzip";
                    ctx.Response.ContentLength = 0;
                    break;
                case "/head-gzip":
                    ctx.Response.Headers.ContentEncoding = "gzip";
                    ctx.Response.ContentLength = 9999;
                    break;
                case "/no-content":
                    ctx.Response.StatusCode = 204;
                    ctx.Response.Headers.ContentEncoding = "gzip";
                    break;
                case "/not-modified":
                    ctx.Response.StatusCode = 304;
                    ctx.Response.Headers.ContentEncoding = "gzip";
                    break;
                case "/tiny-gzip":
                    ctx.Response.Headers.ContentEncoding = "gzip";
                    ctx.Response.ContentLength = tinyGzip.Length;
                    await ctx.Response.Body.WriteAsync(tinyGzip);
                    break;
                case "/accept-echo":
                    await ctx.Response.WriteAsync(ctx.Request.Headers.AcceptEncoding.ToString());
                    break;
            }
        });

        var http = Factory();

        var unknown = await http.GetAsync(server.Url("/unknown"));
        Assert.Equal("raw-unknown-bytes", unknown.Body());
        Assert.Equal("x-custom-codec", unknown.Header("Content-Encoding"));
        Assert.Equal(rawUnknown.Length.ToString(), unknown.Header("Content-Length"));

        var emptyGzip = await http.GetAsync(server.Url("/empty-gzip"));
        Assert.Equal(200, emptyGzip.Status);
        Assert.Empty(emptyGzip.BodyBytes);

        var headGzip = await http.HeadAsync(server.Url("/head-gzip"));
        Assert.Equal(200, headGzip.Status);
        Assert.Empty(headGzip.BodyBytes);

        var noContent = await http.GetAsync(server.Url("/no-content"));
        Assert.Equal(204, noContent.Status);
        Assert.Empty(noContent.BodyBytes);

        var notModified = await http.GetAsync(server.Url("/not-modified"));
        Assert.Equal(304, notModified.Status);
        Assert.Empty(notModified.BodyBytes);

        // Compressed Content-Length (22 B) > MaxResponseSize (5 B), but decompressed body (2 B) <= 5 B: must succeed.
        var tiny = await http.Request().MaxResponseSize(5).GetAsync(server.Url("/tiny-gzip"));
        Assert.Equal("hi", tiny.Body());

        // Decompressed body (2 B) > MaxResponseSize (1 B): must throw ResponseTooLargeException.
        await Assert.ThrowsAsync<ResponseTooLargeException>(() => http.Request().MaxResponseSize(1).GetAsync(server.Url("/tiny-gzip")));

        // Default Accept-Encoding advertises gzip, deflate, br; custom Accept-Encoding is preserved.
        var defaultAccept = await http.GetAsync(server.Url("/accept-echo"));
        Assert.Contains("gzip", defaultAccept.Body(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("deflate", defaultAccept.Body(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("br", defaultAccept.Body(), StringComparison.OrdinalIgnoreCase);

        var customAccept = await http.Request().WithHeader("Accept-Encoding", "identity").GetAsync(server.Url("/accept-echo"));
        Assert.Equal("identity", customAccept.Body());
    }

    [Fact]
    public async Task Timeouts_preserve_semantics_for_default_custom_pooled_zero_and_caller_cancellation()
    {
        await using var server = await M24TestServer.StartAsync(async ctx =>
        {
            switch (ctx.Request.Path.Value)
            {
                case "/fast":
                    await ctx.Response.WriteAsync("ok");
                    break;
                case "/slow":
                    await Task.Delay(TimeSpan.FromSeconds(5), ctx.RequestAborted);
                    await ctx.Response.WriteAsync("late");
                    break;
            }
        });

        var http = Factory();

        // Timeout(0) waits without timing out.
        Assert.Equal("ok", (await http.Timeout(TimeSpan.Zero).GetAsync(server.Url("/fast"))).Body());

        // Pooled custom CTS: multiple fast calls, a timeout, then more fast calls reuse cleanly.
        for (var i = 0; i < 5; i++)
            Assert.Equal("ok", (await http.Timeout(TimeSpan.FromSeconds(2)).GetAsync(server.Url("/fast"))).Body());

        var timedOut = await Assert.ThrowsAsync<ConnectionException>(() =>
            http.Timeout(TimeSpan.FromMilliseconds(200)).GetAsync(server.Url("/slow")));
        Assert.Contains("timed out", timedOut.Message, StringComparison.Ordinal);

        for (var i = 0; i < 5; i++)
            Assert.Equal("ok", (await http.Timeout(TimeSpan.FromSeconds(2)).GetAsync(server.Url("/fast"))).Body());

        // Cancelable caller token: caller cancellation propagates as OperationCanceledException, not ConnectionException.
        using var callerCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            http.Timeout(TimeSpan.FromSeconds(10)).GetAsync(server.Url("/slow"), ct: callerCts.Token));
    }

    [Fact]
    public async Task Lazy_headers_lazy_request_and_fast_path_header_builders_preserve_full_parity()
    {
        await using var server = await M24TestServer.StartAsync(async ctx =>
        {
            ctx.Response.Headers["X-Multi"] = new[] { "a", "b" };
            ctx.Response.Headers.Append("Set-Cookie", "sid=abc123; Path=/; HttpOnly");
            ctx.Response.ContentType = "application/json";
            var auth = ctx.Request.Headers.Authorization.ToString();
            var accept = ctx.Request.Headers.Accept.ToString();
            var ct = ctx.Request.ContentType ?? string.Empty;
            await ctx.Response.WriteAsync(JsonSerializer.Serialize(
                new M24PerfEcho(42, $"{auth}|{accept}|{ct}", "ok", 1),
                M24PerfEchoJson.Default.M24PerfEcho));
        });

        var http = Factory();

        // Simple GET fast path: lazy response headers & lazy ClientRequest (with query string Data()).
        var get = await http.GetAsync(server.Url("/items?page=3&sort=asc"));
        Assert.Equal("a", get.Header("X-Multi"));
        Assert.Equal(["a", "b"], get.Headers()["X-Multi"]);
        Assert.Equal("abc123", get.Cookies()["sid"]);
        Assert.NotNull(get.Request);
        Assert.Equal("GET", get.Request!.Method);
        Assert.Equal("3", get.Request["page"]);
        Assert.Equal("asc", get.Request["sort"]);

        // POST + Bearer + AcceptJson fast path: server sees exact headers AND response.Request exposes them.
        var payload = new M24PerfEcho(42, "hello", "draft", 99);
        var post = await http.WithToken("tok-123").AcceptJson().PostAsync(server.Url("/items"), payload, M24PerfEchoJson.Default.M24PerfEcho);
        var echoed = post.Json(M24PerfEchoJson.Default.M24PerfEcho)!;
        Assert.Equal("Bearer tok-123|application/json|application/json", echoed.Title);
        Assert.NotNull(post.Request);
        Assert.True(post.Request!.HasHeader("Authorization", "Bearer tok-123"));
        Assert.True(post.Request.HasHeader("Accept", "application/json"));
        Assert.True(post.Request.HasHeader("Content-Type", "application/json"));
        Assert.True(post.Request.IsJson());
        Assert.Equal(42L, post.Request["Id"]);

        // WithToken + WithHeader("Authorization", ...) appends; ReplaceHeaders / WithBasicAuth replaces.
        var appended = await http.WithToken("t1").WithHeader("Authorization", "Custom t2").GetAsync(server.Url("/a"));
        Assert.Equal(["Bearer t1", "Custom t2"], appended.Request!.Header("Authorization"));

        var replaced = await http.WithToken("t1").WithBasicAuth("u", "p").GetAsync(server.Url("/b"));
        Assert.Equal(["Basic dTpw"], replaced.Request!.Header("Authorization"));

        // AcceptJson + Accept("text/plain") appends; ReplaceHeaders replaces.
        var acceptAppended = await http.AcceptJson().Accept("text/plain").GetAsync(server.Url("/c"));
        Assert.Equal(["application/json", "text/plain"], acceptAppended.Request!.Header("Accept"));

        var acceptReplaced = await http.AcceptJson().ReplaceHeaders([new("Accept", "text/html")]).GetAsync(server.Url("/d"));
        Assert.Equal(["text/html"], acceptReplaced.Request!.Header("Accept"));
    }

    [Fact]
    public async Task Fast_path_token_is_stripped_on_cross_origin_redirect_and_visible_to_fakes_and_events()
    {
        string? secondAuth = null;
        await using var target = await M24TestServer.StartAsync(async ctx =>
        {
            secondAuth = ctx.Request.Headers.Authorization.ToString();
            await ctx.Response.WriteAsync("arrived");
        });
        await using var origin = await M24TestServer.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 302;
            ctx.Response.Headers.Location = target.Url("/dest");
            return Task.CompletedTask;
        });

        var http = Factory();
        var redirected = await http.WithToken("secret-token").AcceptJson().GetAsync(origin.Url("/start"));
        Assert.Equal("arrived", redirected.Body());
        Assert.Equal(string.Empty, secondAuth);

        // Events & Fake see full Authorization, Accept, and Content-Type headers.
        var seenSending = new List<ClientRequest>();
        var seenReceived = new List<ClientResponse>();
        var services = new ServiceCollection();
        services.AddEvents(events => events
            .Listen<RequestSending>(e => seenSending.Add(e.Request))
            .Listen<ResponseReceived>(e => seenReceived.Add(e.Response)));
        services.AddHttp();
        await using var sp = services.BuildServiceProvider();
        var eventFactory = sp.GetRequiredService<HttpFactory>();

        using var fake = FakeHttp.Fake(sp, [new("*", FakeHttp.Response("{\"ok\":true}", 200))]);
        var pending = eventFactory.WithToken("fake-tok").AcceptJson();
        var res = await pending.PostAsync("https://api.example.test/items", new M24PerfEcho(7, "t", "s", 1), M24PerfEchoJson.Default.M24PerfEcho);
        // Mutating pending after send must not affect recorded snapshot.
        pending.WithToken("mutated-tok").WithHeader("X-Later", "1");

        Assert.Equal(200, res.Status);
        var recorded = Assert.Single(seenSending);
        Assert.True(recorded.HasHeader("Authorization", "Bearer fake-tok"));
        Assert.True(recorded.HasHeader("Accept", "application/json"));
        Assert.True(recorded.HasHeader("Content-Type", "application/json"));
        Assert.False(recorded.HasHeader("X-Later"));
        Assert.Single(seenReceived);
        fake.AssertSent(r => r.HasHeader("Authorization", "Bearer fake-tok") && r.HasHeader("Accept", "application/json") && r.IsJson());
    }

    [Fact]
    public async Task Stacked_content_encoding_matches_sockets_http_handler_for_full_partial_and_no_decode()
    {
        var innerBytes = "inner-custom-encoded-payload"u8.ToArray();
        var gzipped = CompressGzip(innerBytes);
        var brThenGzip = CompressGzip(CompressBrotli(innerBytes));

        await using var server = await M24TestServer.StartAsync(async ctx =>
        {
            var (encoding, wire) = ctx.Request.Path.Value switch
            {
                "/full-gzip" => ("gzip", gzipped),
                "/partial-custom" => ("custom, gzip", gzipped),
                "/partial-identity" => ("identity, gzip", gzipped),
                "/partial-multi-outer" => ("custom1, custom2, gzip", gzipped),
                "/none-outer-unknown" => ("gzip, custom", innerBytes),
                "/none-unknown" => ("custom", innerBytes),
                "/full-chained" => ("br, gzip", brThenGzip),
                "/partial-chained" => ("custom1, custom2, br, gzip", brThenGzip),
                _ => throw new InvalidOperationException("Unexpected path: " + ctx.Request.Path),
            };
            ctx.Response.Headers["Content-Encoding"] = encoding;
            ctx.Response.ContentLength = wire.Length;
            await ctx.Response.Body.WriteAsync(wire);
        });

        using var baselineHandler = new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All };
        using var baselineClient = new System.Net.Http.HttpClient(baselineHandler);
        var http = Factory();

        foreach (var path in new[] { "/full-gzip", "/partial-custom", "/partial-identity", "/partial-multi-outer", "/none-outer-unknown", "/none-unknown" })
        {
            using var baselineMsg = await baselineClient.GetAsync(server.Url(path));
            var baselineBody = await baselineMsg.Content.ReadAsByteArrayAsync();
            var baselineCe = baselineMsg.Content.Headers.NonValidated.TryGetValues("Content-Encoding", out var bce)
                ? string.Join(", ", bce) : string.Empty;
            var baselineCl = baselineMsg.Content.Headers.ContentLength?.ToString() ?? string.Empty;

            // Check Header() before Headers() materialization and Headers() after.
            var res = await http.GetAsync(server.Url(path));
            Assert.Equal(baselineBody, res.BodyBytes);
            Assert.Equal(baselineCe, res.Header("Content-Encoding"));
            Assert.Equal(baselineCl, res.Header("Content-Length"));

            var headers = res.Headers();
            if (baselineCe.Length == 0)
                Assert.False(headers.ContainsKey("Content-Encoding"), $"Unexpected Content-Encoding on {path}");
            else
                Assert.Equal([baselineCe], headers["Content-Encoding"]);

            if (baselineCl.Length == 0)
                Assert.False(headers.ContainsKey("Content-Length"), $"Unexpected Content-Length on {path}");
            else
                Assert.Equal([baselineCl], headers["Content-Length"]);
        }

        // Stacked multi-layer supported encodings decode all contiguous outer layers and expose only undecoded layers.
        var fullChained = await http.GetAsync(server.Url("/full-chained"));
        Assert.Equal(innerBytes, fullChained.BodyBytes);
        Assert.Equal(string.Empty, fullChained.Header("Content-Encoding"));
        Assert.Equal(string.Empty, fullChained.Header("Content-Length"));
        Assert.False(fullChained.Headers().ContainsKey("Content-Encoding"));
        Assert.False(fullChained.Headers().ContainsKey("Content-Length"));

        var partialChained = await http.GetAsync(server.Url("/partial-chained"));
        Assert.Equal(innerBytes, partialChained.BodyBytes);
        Assert.Equal("custom1, custom2", partialChained.Header("Content-Encoding"));
        Assert.Equal(string.Empty, partialChained.Header("Content-Length"));
        Assert.Equal(["custom1, custom2"], partialChained.Headers()["Content-Encoding"]);
        Assert.False(partialChained.Headers().ContainsKey("Content-Length"));
    }

    [Fact]
    public async Task Invalid_with_token_on_fallback_path_leaves_previous_token_intact()
    {
        string? seenAuth = null;
        await using var server = await M24TestServer.StartAsync(async ctx =>
        {
            seenAuth = ctx.Request.Headers.Authorization.ToString();
            await ctx.Response.WriteAsync("ok");
        });

        var pending = Factory().WithToken("good-token");
        Assert.Throws<ArgumentException>(() => pending.WithToken(" bad\r\nvalue"));
        var response = await pending.GetAsync(server.Url("/"));
        Assert.Equal("ok", response.Body());
        Assert.Equal("Bearer good-token", seenAuth);
    }

    [Fact]
    public async Task Lazy_client_response_request_is_thread_safe_and_publishes_one_instance()
    {
        await using var server = await M24TestServer.StartAsync(async ctx =>
        {
            ctx.Response.ContentLength = 2;
            await ctx.Response.WriteAsync("ok");
        });

        var http = Factory();
        var response = await http.GetAsync(server.Url("/lazy-req"));

        const int threads = 32;
        using var gate = new ManualResetEventSlim(false);
        var results = new ClientRequest?[threads];
        var tasks = new Task[threads];
        for (var i = 0; i < threads; i++)
        {
            var idx = i;
            tasks[i] = Task.Run(() =>
            {
                gate.Wait();
                results[idx] = response.Request;
            });
        }
        gate.Set();
        await Task.WhenAll(tasks);

        var first = Assert.IsType<ClientRequest>(results[0]);
        Assert.Equal("GET", first.Method);
        Assert.All(results, r => Assert.Same(first, r));
    }
}

[Collection(P1AllocationCollection.Name)]
public sealed class HttpClientAllocationM24Tests(ITestOutputHelper output)
{
    private const int WarmupIterations = 32;
    private const int MeasureIterations = 256;
    private const int Rounds = 3;
    private const string BearerToken = "m24-benchmark-bearer-token-0123456789abcdef";
    private static readonly M24PerfEcho Payload = new(42, "LaraNet M24 Benchmark Payload", "published", 1766240000);

    [ReleaseOnlyFact]
    public async Task Warm_Get_And_Post_Bearer_Allocation_Delta_Against_Plain_HttpClient_Is_Within_512_Bytes()
    {
        var hooks = TestingHooks.Active;
        TestingHooks.Active = false;
        try
        {
            await using var server = await M24TestServer.StartAsync(async ctx =>
            {
                ctx.Response.ContentType = "application/json";
                var bytes = JsonSerializer.SerializeToUtf8Bytes(Payload, M24PerfEchoJson.Default.M24PerfEcho);
                ctx.Response.ContentLength = bytes.Length;
                await ctx.Response.Body.WriteAsync(bytes);
            });

            using var plainHandler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) };
            using var plainClient = new HttpClient(plainHandler) { Timeout = TimeSpan.FromSeconds(30) };

            var services = new ServiceCollection().AddHttp();
            await using var sp = services.BuildServiceProvider();
            var laraFactory = sp.GetRequiredService<HttpFactory>();
            var url = server.Url("/echo");

            async Task PlainGet()
            {
                using var resp = await plainClient.GetAsync(url, HttpCompletionOption.ResponseContentRead);
                resp.EnsureSuccessStatusCode();
                var bytes = await resp.Content.ReadAsByteArrayAsync();
                _ = JsonSerializer.Deserialize(bytes, M24PerfEchoJson.Default.M24PerfEcho);
            }

            async Task LaraGet()
            {
                var resp = await laraFactory.GetAsync(url);
                _ = resp.Json(M24PerfEchoJson.Default.M24PerfEcho);
            }

            async Task PlainPost()
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", BearerToken);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                req.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(Payload, M24PerfEchoJson.Default.M24PerfEcho));
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using var resp = await plainClient.SendAsync(req, HttpCompletionOption.ResponseContentRead);
                resp.EnsureSuccessStatusCode();
                var bytes = await resp.Content.ReadAsByteArrayAsync();
                _ = JsonSerializer.Deserialize(bytes, M24PerfEchoJson.Default.M24PerfEcho);
            }

            async Task LaraPost()
            {
                var resp = await laraFactory.WithToken(BearerToken).AcceptJson()
                    .PostAsync(url, Payload, M24PerfEchoJson.Default.M24PerfEcho);
                _ = resp.Json(M24PerfEchoJson.Default.M24PerfEcho);
            }

            static async Task<long> MeasureBestAsync(Func<Task> op)
            {
                for (var i = 0; i < WarmupIterations; i++)
                    await op();
                var best = long.MaxValue;
                for (var r = 0; r < Rounds; r++)
                {
                    var before = GC.GetTotalAllocatedBytes(precise: true);
                    for (var i = 0; i < MeasureIterations; i++)
                        await op();
                    var perOp = (GC.GetTotalAllocatedBytes(precise: true) - before) / MeasureIterations;
                    if (perOp < best)
                        best = perOp;
                }
                return best;
            }

            var plainGetBytes = await MeasureBestAsync(PlainGet);
            var laraGetBytes = await MeasureBestAsync(LaraGet);
            var getDelta = laraGetBytes - plainGetBytes;

            var plainPostBytes = await MeasureBestAsync(PlainPost);
            var laraPostBytes = await MeasureBestAsync(LaraPost);
            var postDelta = laraPostBytes - plainPostBytes;

            output.WriteLine($"GET:  plain={plainGetBytes} B, lara={laraGetBytes} B, delta={getDelta:+#;-#;0} B/req");
            output.WriteLine($"POST: plain={plainPostBytes} B, lara={laraPostBytes} B, delta={postDelta:+#;-#;0} B/req");

            Assert.True(getDelta <= 512, $"GET allocation delta {getDelta} B/req exceeded 512 B budget (plain={plainGetBytes}, lara={laraGetBytes}).");
            Assert.True(postDelta <= 512, $"POST+Bearer allocation delta {postDelta} B/req exceeded 512 B budget (plain={plainPostBytes}, lara={laraPostBytes}).");
        }
        finally
        {
            TestingHooks.Active = hooks;
        }
    }
}

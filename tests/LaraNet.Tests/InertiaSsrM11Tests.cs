using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LaraNet.Tests;

/// <summary>A stand-in for the Inertia Node SSR server: answers POST /render (or /__inertia_ssr) and GET /health.</summary>
public sealed class FakeSsrServer : IAsyncDisposable
{
    private readonly HttpListener _listener;
    private readonly Task _loop;

    /// <summary>
    /// Starts on a free port (<see cref="TestPorts.Free"/>), and on a new one if another test run took it first, so
    /// overlapping runs never collide.
    /// </summary>
    public FakeSsrServer()
    {
        // A listener whose Start() failed is disposed and cannot be started again, so each attempt gets a new one.
        for (var attempt = 1; ; attempt++)
        {
            Port = TestPorts.Free();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            try
            {
                listener.Start();
                _listener = listener;
                break;
            }
            catch (HttpListenerException e) when (attempt < 5 && TestPorts.IsAddressInUse(e))
            {
                listener.Close();
            }
        }
        _loop = Task.Run(LoopAsync);
    }

    public FakeSsrServer(int port)
    {
        Port = port;
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
        _loop = Task.Run(LoopAsync);
    }

    public int Port { get; }
    public string Url => $"http://127.0.0.1:{Port}";
    public ConcurrentQueue<(string Path, string Body)> Requests { get; } = new();
    public int Status { get; set; } = 200;
    public string Response { get; set; } = """{"head":["<title data-inertia>SSR title</title>","<meta name=\"ssr\" content=\"yes\">"],"body":"<div data-server-rendered=\"true\" id=\"app\"><h1>Server rendered</h1></div>"}""";
    public TimeSpan Delay { get; set; }

    private async Task LoopAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (Exception) { return; }
            _ = Task.Run(async () =>
            {
                using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                Requests.Enqueue((context.Request.Url!.AbsolutePath, await reader.ReadToEndAsync()));
                if (Delay > TimeSpan.Zero)
                    await Task.Delay(Delay);
                try
                {
                    context.Response.StatusCode = context.Request.Url.AbsolutePath == "/health" ? 200 : Status;
                    context.Response.ContentType = "application/json";
                    var bytes = Encoding.UTF8.GetBytes(context.Request.Url.AbsolutePath == "/health" ? "{\"status\":\"OK\"}" : Response);
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                }
                catch (Exception) { }
            });
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Close alone: Stop then Close makes the managed HttpListener look the endpoint up again while it removes
        // the prefixes, which binds the port anew and can fail with "address already in use" under a full-suite run.
        _listener.Close();
        try { await _loop; } catch (Exception) { }
    }
}

/// <summary>
/// M11: server-side rendering through the Node SSR server (Laravel's HttpGateway): the rendered head and body replace
/// the client markup on first visits, and any failure (server down, an error answer, a timeout) falls back to client
/// rendering unless ThrowOnError is set. Inertia (JSON) visits never call the server.
/// </summary>
public sealed class InertiaSsrM11Tests
{
    private static async Task<T> WithHostAsync<T>(int port, Action<InertiaOptions> configure, Func<Browser, Task<T>> test,
        Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? services = null)
    {
        var host = new M11InertiaHost(port, o =>
        {
            o.Ssr.Enabled = true;
            o.Ssr.EnsureBundleExists = false;
            o.Ssr.Timeout = TimeSpan.FromSeconds(2);
            configure(o);
        }, services);
        await host.InitializeAsync();
        try
        {
            return await test(host.NewBrowser());
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task FirstVisit_UsesTheRenderedHeadAndBody()
    {
        await using var ssr = new FakeSsrServer();
        var html = await WithHostAsync(TestPorts.Free(), o => o.Ssr.Url = ssr.Url, async browser =>
        {
            using var response = await browser.GetAsync("/m11/basic");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return browser.LastBody!;
        });
        Assert.Contains("<title data-inertia>SSR title</title>\n<meta name=\"ssr\" content=\"yes\">", html);
        Assert.Contains("<div data-server-rendered=\"true\" id=\"app\"><h1>Server rendered</h1></div>", html);
        Assert.DoesNotContain("<div id=\"app\"></div>", html);
        var (path, body) = Assert.Single(ssr.Requests);
        Assert.Equal("/render", path);
        var page = JsonNode.Parse(body)!;
        Assert.Equal("Basic", (string?)page["component"]);
        Assert.Equal("/m11/basic", (string?)page["url"]);
    }

    [Fact]
    public async Task InertiaVisits_DoNotCallTheServer()
    {
        await using var ssr = new FakeSsrServer();
        await WithHostAsync(TestPorts.Free(), o => o.Ssr.Url = ssr.Url, async browser =>
        {
            using var response = await browser.GetAsync("/m11/basic", m =>
            {
                m.Headers.TryAddWithoutValidation("X-Inertia", "true");
                m.Headers.TryAddWithoutValidation("X-Inertia-Version", M11InertiaMiddleware.AssetVersion);
            });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return 0;
        });
        Assert.Empty(ssr.Requests);
    }

    [Theory]
    [InlineData("down")]
    [InlineData("error")]
    [InlineData("timeout")]
    [InlineData("empty")]
    public async Task AFailedRender_FallsBackToClientRendering(string failure)
    {
        await using var ssr = new FakeSsrServer();
        ssr.Status = failure == "error" ? 500 : 200;
        ssr.Response = failure switch
        {
            "error" => """{"error":"window is not defined","type":"browser-api"}""",
            "empty" => "",
            _ => ssr.Response,
        };
        if (failure == "timeout")
            ssr.Delay = TimeSpan.FromSeconds(3);
        var started = DateTime.UtcNow;
        var html = await WithHostAsync(TestPorts.Free(), o =>
        {
            o.Ssr.Url = failure == "down" ? "http://127.0.0.1:19139" : ssr.Url;
            o.Ssr.Timeout = TimeSpan.FromMilliseconds(300);
        }, async browser =>
        {
            using var response = await browser.GetAsync("/m11/basic");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return browser.LastBody!;
        });
        Assert.Contains("<script data-page=\"app\" type=\"application/json\">", html);
        Assert.Contains("<div id=\"app\"></div>", html);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ThrowOnError_TurnsAFailedRenderInto500()
    {
        await using var ssr = new FakeSsrServer() { Status = 500, Response = """{"error":"boom","type":"render"}""" };
        var status = await WithHostAsync(TestPorts.Free(), o =>
        {
            o.Ssr.Url = ssr.Url;
            o.Ssr.ThrowOnError = true;
        }, async browser =>
        {
            using var response = await browser.GetAsync("/m11/basic");
            return response.StatusCode;
        });
        Assert.Equal(HttpStatusCode.InternalServerError, status);
    }

    [Theory]
    [InlineData("m11/basic")]
    [InlineData("m11/*")]
    [InlineData("*/basic")]
    public async Task ExceptPaths_AreRenderedOnTheClient(string pattern)
    {
        await using var ssr = new FakeSsrServer();
        var html = await WithHostAsync(TestPorts.Free(), o =>
        {
            o.Ssr.Url = ssr.Url;
            o.Ssr.Except.Add(pattern);
        }, async browser =>
        {
            await browser.GetAsync("/m11/basic");
            return browser.LastBody!;
        });
        Assert.Contains("<div id=\"app\"></div>", html);
        Assert.Empty(ssr.Requests);
    }

    [Fact]
    public async Task WithoutTheBundle_TheServerIsNotCalled()
    {
        await using var ssr = new FakeSsrServer();
        await WithHostAsync(TestPorts.Free(), o =>
        {
            o.Ssr.Url = ssr.Url;
            o.Ssr.EnsureBundleExists = true;
            o.Ssr.BundlePath = Path.Combine(Path.GetTempPath(), "laranet-no-such-bundle", "ssr.mjs");
        }, async browser =>
        {
            await browser.GetAsync("/m11/basic");
            return 0;
        });
        Assert.Empty(ssr.Requests);
    }

    [Fact]
    public async Task WhileViteRunsHot_TheDevServerRenders()
    {
        await using var ssr = new FakeSsrServer();
        var publicDir = Directory.CreateTempSubdirectory("laranet-ssr-hot-").FullName;
        try
        {
            await WithHostAsync(TestPorts.Free(), o => o.Ssr.Url = "http://127.0.0.1:19139", async browser =>
            {
                await browser.GetAsync("/m11/basic");
                return 0;
            }, services => services.AddVite(new ViteOptions { PublicPath = publicDir, DevServerUrl = ssr.Url }));
            var (path, _) = Assert.Single(ssr.Requests);
            Assert.Equal("/__inertia_ssr", path);
        }
        finally
        {
            Directory.Delete(publicDir, recursive: true);
        }
    }

    [Fact]
    public async Task Health_AsksTheServer()
    {
        await using var ssr = new FakeSsrServer();
        var options = new InertiaOptions();
        options.Ssr.Url = ssr.Url;
        using var client = new HttpClient();
        Assert.True(await new HttpInertiaSsrGateway(options, client).IsHealthyAsync(CancellationToken.None));
        options.Ssr.Url = "http://127.0.0.1:19139";
        options.Ssr.Timeout = TimeSpan.FromMilliseconds(500);
        Assert.False(await new HttpInertiaSsrGateway(options, client).IsHealthyAsync(CancellationToken.None));
    }

    // ------------------------------------------------------------------------------------- review fixes (MIN-1, NIT-3)

    [Theory]
    [InlineData("""{"head":[1],"body":"<div id=\"app\">x</div>"}""")]
    [InlineData("""{"head":[],"body":5}""")]
    [InlineData("""[1,2]""")]
    [InlineData("""{"head":"<title>x</title>","body":"x"}""")]
    [InlineData("""{"head":[null],"body":"x"}""")]
    [InlineData("""{"head":[],"body":{"html":"x"}}""")]
    public async Task AMalformedAnswer_FallsBackToClientRendering(string answer)
    {
        // Laravel's HttpGateway::dispatch catches every exception while reading the answer and renders on the
        // client; a buggy or upgraded SSR bundle must not turn every first visit into a 500.
        await using var ssr = new FakeSsrServer() { Response = answer };
        var (status, html) = await WithHostAsync(TestPorts.Free(), o => o.Ssr.Url = ssr.Url, async browser =>
        {
            using var response = await browser.GetAsync("/m11/basic");
            return (response.StatusCode, browser.LastBody!);
        });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("<div id=\"app\"></div>", html);
        Assert.Single(ssr.Requests);
    }

    [Fact]
    public async Task AnAnswerOverTheSizeLimit_FallsBackToClientRendering()
    {
        await using var ssr = new FakeSsrServer()
        {
            Response = "{\"head\":[],\"body\":\"<div data-server-rendered=\\\"true\\\" id=\\\"app\\\">" + new string('x', 64 * 1024) + "</div>\"}",
        };
        var html = await WithHostAsync(TestPorts.Free(), o =>
        {
            o.Ssr.Url = ssr.Url;
            o.Ssr.MaxResponseBytes = 16 * 1024;
        }, async browser =>
        {
            using var response = await browser.GetAsync("/m11/basic");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return browser.LastBody!;
        });
        Assert.Contains("<div id=\"app\"></div>", html);
        Assert.DoesNotContain("data-server-rendered", html);
    }

    // ------------------------------------------------------------------------------- review fixes (MAJ-1, MIN-2)

    [Fact]
    public async Task ErrorPages_AndPagesRenderedWithAnErrorStatus_AreServerRendered_OnFirstVisitsOnly()
    {
        await using var ssr = new FakeSsrServer();
        await WithHostAsync(TestPorts.Free(), o => o.Ssr.Url = ssr.Url, async browser =>
        {
            // The Inertia error page (AddInertiaErrorPages, 403) on a first visit: rendered by the SSR server.
            using (var response = await browser.GetAsync("/m11/forbidden"))
            {
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                Assert.Contains("<h1>Server rendered</h1>", browser.LastBody!);
            }
            Assert.True(ssr.Requests.TryDequeue(out var request));
            Assert.Equal("Error", (string?)JsonNode.Parse(request.Body)!["component"]);

            // An action's Inertia.Render(..., 404) on a first visit: its own page, server-rendered, status kept.
            using (var response = await browser.GetAsync("/m11/render-404"))
            {
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                Assert.Contains("<h1>Server rendered</h1>", browser.LastBody!);
            }
            Assert.True(ssr.Requests.TryDequeue(out request));
            Assert.Equal("Missing", (string?)JsonNode.Parse(request.Body)!["component"]);

            // The same two as Inertia visits: JSON pages with their status, and no SSR call.
            foreach (var (path, status, component) in new[] { ("/m11/forbidden", 403, "Error"), ("/m11/render-404", 404, "Missing") })
            {
                using var response = await browser.GetAsync(path, m =>
                {
                    m.Headers.TryAddWithoutValidation("X-Inertia", "true");
                    m.Headers.TryAddWithoutValidation("X-Inertia-Version", M11InertiaMiddleware.AssetVersion);
                });
                Assert.Equal(status, (int)response.StatusCode);
                Assert.Equal("true", Assert.Single(response.Headers.GetValues("X-Inertia")));
                Assert.Equal(component, (string?)JsonNode.Parse(browser.LastBody!)!["component"]);
            }
            Assert.Empty(ssr.Requests);
            return 0;
        });
    }

    /// <summary>An SSR gateway that answers only when the test lets it (or after a few seconds).</summary>
    private sealed class GatedSsrGateway : IInertiaSsrGateway
    {
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> Components { get; } = new();

        public async ValueTask<InertiaSsrResponse?> DispatchAsync(InertiaPage page, Request request, CancellationToken cancellationToken)
        {
            Components.Enqueue(page.Component);
            await Task.WhenAny(Gate.Task, Task.Delay(TimeSpan.FromSeconds(30), cancellationToken)).ConfigureAwait(false);
            return new InertiaSsrResponse("<title data-inertia>Gated</title>", "<div data-server-rendered=\"true\" id=\"app\">gated " + page.Component + "</div>");
        }

        public ValueTask<bool> IsHealthyAsync(CancellationToken cancellationToken) => new(true);
    }

    [Fact]
    public async Task AnErrorPage_WaitsForTheSsrServer_WithoutBlockingTheThread()
    {
        // Before the fix the error page read the SSR task with GetResult(): HandleAsync returned only after the
        // gateway answered (30 seconds here), holding a thread-pool thread for the whole round trip.
        var gateway = new GatedSsrGateway();
        await using var app = M11InertiaHost.Build(configure: o => o.Ssr.Enabled = true,
            services: s => s.Replace(ServiceDescriptor.Singleton<IInertiaSsrGateway>(gateway)));
        var started = System.Diagnostics.Stopwatch.StartNew();
        var pending = app.Kernel.HandleAsync(Request.Create("GET", "/m11/forbidden", headers: new() { ["Accept"] = "text/html" }), default);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), "HandleAsync blocked while the SSR server rendered the error page.");
        Assert.False(pending.IsCompleted);

        gateway.Gate.SetResult();
        var response = await pending;
        Assert.Equal(403, response.StatusCode);
        Assert.Equal("Error", Assert.Single(gateway.Components));
    }
}

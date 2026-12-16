using System.Text;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using LaraNet.Testing;
using LaraNet.Testing.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Testing;

/// <summary>
/// M19 review, finding 5: what Kestrel refuses, the in-process client refuses the same way, so a test cannot pass in
/// process and fail in production. Each route breaks one of Kestrel's rules and answers with what happened (the
/// exception's type and message, or "allowed"); the same request goes to Kestrel over a socket and through the
/// in-process transport, and both answers must be the same. Finding 7: <c>WithoutMiddleware&lt;T&gt;()</c> skips a
/// generated controller's <c>[Middleware&lt;T&gt;]</c>, and only for the test client's own requests.
/// </summary>
public sealed class KestrelRulesM19Tests
{
    public static TheoryData<BrowserHostKind> Hosts => new()
    {
        BrowserHostKind.RawKestrel,
        BrowserHostKind.AspNetCore,
    };

    /// <summary>What the routes that cannot answer with it saw; xunit runs a class's tests one at a time.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> Writes = new();

    private static ValueTask<Response> Outcome(Action action)
    {
        try
        {
            action();
            return ValueTask.FromResult(Response.Text("allowed"));
        }
        catch (Exception e)
        {
            return ValueTask.FromResult(Response.Text($"{e.GetType().Name}: {e.Message}"));
        }
    }

    private static async ValueTask<Response> OutcomeAsync(Func<Task> action) => Response.Text(await TryAsync(action));

    private static async Task<string> TryAsync(Func<Task> action)
    {
        try
        {
            await action();
            return "allowed";
        }
        catch (Exception e)
        {
            return $"{e.GetType().Name}: {e.Message}";
        }
    }

    private static void Routes(IRouter router)
    {
        router.Post("/k/sync-read", static (_, request) => Outcome(() => request.Raw!.Body.ReadExactly(new byte[3])));
        router.Get("/k/sync-write", static (_, request) => Outcome(() => request.Raw!.HttpContext.Response.Body.Write("x"u8)));
        router.Get("/k/sync-flush", static (_, request) => Outcome(() => request.Raw!.HttpContext.Response.Body.Flush()));
        router.Get("/k/stream-writer", static (_, request) => Outcome(() =>
        {
            // The usual way to write synchronously by accident: StreamWriter's Dispose flushes synchronously.
            using var writer = new StreamWriter(request.Raw!.HttpContext.Response.Body, leaveOpen: true);
            writer.Write("x");
        }));
        router.Post("/k/sync-read-allowed", static (_, request) =>
        {
            request.Raw!.HttpContext.Features.Get<IHttpBodyControlFeature>()!.AllowSynchronousIO = true;
            var buffer = new byte[3];
            request.Raw.Body.ReadExactly(buffer);
            return ValueTask.FromResult(Response.Text(Encoding.ASCII.GetString(buffer)));
        });
        router.Get("/k/header-non-ascii", static (_, request) => Outcome(() => request.Raw!.HttpContext.Response.Headers["X-Name"] = "Café"));
        router.Get("/k/header-control", static (_, request) => Outcome(() => request.Raw!.HttpContext.Response.Headers["X-Name"] = "a\nb"));
        router.Get("/k/header-name", static (_, request) => Outcome(() => request.Raw!.HttpContext.Response.Headers["X Name"] = "a"));
        router.Get("/k/header-append", static (_, request) => Outcome(() => request.Raw!.HttpContext.Response.Headers.Append("X-Name", "naïve")));
        router.Get("/k/laranet-header-non-ascii", static (_, _) => ValueTask.FromResult(Response.Text("body").WithHeader("X-Name", "Café")));
        router.Get("/k/body-on-204", static async (_, request) =>
        {
            // Kestrel starts the response, then refuses the body; the route's own 204 can no longer be applied.
            var response = request.Raw!.HttpContext.Response;
            response.StatusCode = 204;
            Writes.Enqueue($"{await TryAsync(() => response.Body.WriteAsync("x"u8.ToArray()).AsTask())} (started: {response.HasStarted})");
            return Response.Empty(204);
        });
        router.Get("/k/content-length-on-204", static async (_, request) =>
        {
            // Kestrel refuses to start a 204 with a Content-Length, at the first write and again when the route returns.
            var response = request.Raw!.HttpContext.Response;
            response.StatusCode = 204;
            response.ContentLength = 1;
            Writes.Enqueue($"{await TryAsync(() => response.Body.WriteAsync("x"u8.ToArray()).AsTask())} (started: {response.HasStarted})");
            return Response.Empty(204);
        });
        router.Get("/k/too-many-bytes", static async (_, request) =>
        {
            var response = request.Raw!.HttpContext.Response;
            response.ContentLength = 2;
            var outcome = await OutcomeAsync(() => response.Body.WriteAsync("abc"u8.ToArray()).AsTask());
            response.ContentLength = null;
            return outcome;
        });
        router.Get("/k/laranet-text-204", static (_, _) => ValueTask.FromResult(Response.Text("body", 204)));
        router.Get("/k/echo-header", static (_, request) => ValueTask.FromResult(Response.Text(
            string.Join(" ", (request.Header("X-Name") ?? "<none>").Select(static c => ((int)c).ToString("X4", System.Globalization.CultureInfo.InvariantCulture))))));
        router.Get("/k/throws", static (_, _) => throw new InvalidOperationException("boom"));
        // Verification 1, N2: an empty response header name.
        router.Get("/k/header-empty-name", static (_, request) => Outcome(() => request.Raw!.HttpContext.Response.Headers[""] = "a"));
        router.Get("/k/header-append-empty-name", static (_, request) => Outcome(() => request.Raw!.HttpContext.Response.Headers.Append("", "a")));
        // N3: a Content-Length the route does not fill, then a LaraNet response that can no longer be applied.
        router.Get("/k/short-body", static async (_, request) =>
        {
            var response = request.Raw!.HttpContext.Response;
            response.ContentLength = 10;
            await response.Body.WriteAsync("abc"u8.ToArray());
            return Response.Text("x");
        });
        // N1: what the application gets for a target and for its query.
        router.Get("/k/echo-target", static (_, request) => ValueTask.FromResult(Response.Text(
            $"{request.Raw!.HttpContext.Features.Get<IHttpRequestFeature>()!.RawTarget} q=[{request.Query("q")}]")));
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task InProcess_RefusesWhatKestrelRefuses(BrowserHostKind kind)
    {
        var port = TestPorts.Free();
        await using var app = M19Apps.InMemory(routes: Routes);
        await using var host = await BrowserHost.StartAsync(app.Application, port, kind);

        var cases = new List<(string Name, string Method, string Target, byte[] Body, string Expected)>
        {
            ("sync read", "POST", "/k/sync-read", "abc"u8.ToArray(), "InvalidOperationException: Synchronous operations are disallowed. Call ReadAsync or set AllowSynchronousIO to true instead."),
            ("sync write", "GET", "/k/sync-write", [], "InvalidOperationException: Synchronous operations are disallowed. Call WriteAsync or set AllowSynchronousIO to true instead."),
            ("sync flush", "GET", "/k/sync-flush", [], "InvalidOperationException: Synchronous operations are disallowed. Call WriteAsync or set AllowSynchronousIO to true instead."),
            ("StreamWriter dispose", "GET", "/k/stream-writer", [], "InvalidOperationException: Synchronous operations are disallowed. Call WriteAsync or set AllowSynchronousIO to true instead."),
            ("sync read, allowed per request", "POST", "/k/sync-read-allowed", "abc"u8.ToArray(), "abc"),
            ("non-ASCII header value", "GET", "/k/header-non-ascii", [], "InvalidOperationException: Invalid non-ASCII or control character in header: 0x00E9"),
            ("control character in a header value", "GET", "/k/header-control", [], "InvalidOperationException: Invalid non-ASCII or control character in header: 0x000A"),
            ("space in a header name", "GET", "/k/header-name", [], "InvalidOperationException: Invalid non-ASCII or control character in header: 0x0020"),
            ("non-ASCII header value appended", "GET", "/k/header-append", [], "InvalidOperationException: Invalid non-ASCII or control character in header: 0x00EF"),
            ("too many bytes for Content-Length", "GET", "/k/too-many-bytes", [], "InvalidOperationException: Response Content-Length mismatch: too many bytes written (3 of 2)."),
            ("dot segments", "GET", "/k/../health", [], "OK"),
            ("encoded dot segments", "GET", "/k/%2E%2E/health", [], "OK"),
            ("empty header name", "GET", "/k/header-empty-name", [], "InvalidOperationException: Header name cannot be a null or empty string."),
            ("empty header name appended", "GET", "/k/header-append-empty-name", [], "ArgumentException: The value cannot be an empty string. (Parameter 'key')"),
        };

        var failures = new List<string>();
        foreach (var (name, method, target, body, expected) in cases)
        {
            List<KeyValuePair<string, string>> headers = [new("Host", "localhost")];
            var wire = await RawHttp.SendAsync(port, method, target, headers, body);
            var kestrel = $"{wire.StatusLine.Split(' ')[1]} {Encoding.UTF8.GetString(wire.Body)}";
            string inProcess;
            try
            {
                var memory = await InProcessTransport.SendAsync(app.Application.Kernel, new InProcessTransport.Outgoing(method, target, headers, body), static _ => { }, default);
                inProcess = $"{memory.StatusCode} {Encoding.UTF8.GetString(memory.Body)}";
            }
            catch (Exception e)
            {
                inProcess = $"threw {e.GetType().Name}: {e.Message}";
            }
            if (kestrel != $"200 {expected}" || inProcess != kestrel)
                failures.Add($"{name} ({method} {target})\n  expected:   200 {expected}\n  Kestrel:    {kestrel}\n  in process: {inProcess}");
        }
        Assert.True(failures.Count == 0, $"{failures.Count} of {cases.Count} cases differ on {kind}:\n" + string.Join("\n", failures));

        // A body on a 204: Kestrel starts the response and refuses the write; the route's own response then fails, and
        // the client gets the bare 204 while Kestrel logs the error. In process, the same write fails the same way, and
        // the exchange fails rather than hide the logged error.
        List<KeyValuePair<string, string>> justHost = [new("Host", "localhost")];
        Writes.Clear();
        var on204 = await RawHttp.SendAsync(port, "GET", "/k/body-on-204", justHost, []);
        Assert.Equal("HTTP/1.1 204 No Content", on204.StatusLine);
        var afterStart = await Assert.ThrowsAsync<InvalidOperationException>(() => app.GetAsync("/k/body-on-204"));
        Assert.StartsWith("The application threw after the response started (status 204, 0 body bytes written).", afterStart.Message);
        Assert.Equal("StatusCode cannot be set because the response has already started.", afterStart.InnerException!.Message);
        const string refused204 = "InvalidOperationException: Writing to the response body is invalid for responses with status code 204. (started: True)";
        Assert.Equal([refused204, refused204], Writes);

        // A 204 with a Content-Length cannot start at all: Kestrel closes the connection without a response.
        Writes.Clear();
        await Assert.ThrowsAnyAsync<IOException>(() => RawHttp.SendAsync(port, "GET", "/k/content-length-on-204", justHost, []));
        var unsent = await Assert.ThrowsAsync<InvalidOperationException>(() => app.GetAsync("/k/content-length-on-204"));
        Assert.Equal("The response cannot be sent, so Kestrel would close the connection without answering: Setting the header Content-Length is not allowed on responses with status code 204.", unsent.Message);
        const string refusedLength = "InvalidOperationException: Setting the header Content-Length is not allowed on responses with status code 204. (started: False)";
        Assert.Equal([refusedLength, refusedLength], Writes);

        // What fails the whole response, rather than one call the route can catch.
        await SameStatusAndBody(app, port, "/k/throws", 500);
        await SameStatusAndBody(app, port, "/k/laranet-header-non-ascii", 500);
        // LaraNet's own Response.Text(body, 204): the write is refused before the response starts, so Kestrel answers
        // its bare 500, and so does the in-process client, with the exception on the test response.
        await SameStatusAndBody(app, port, "/k/laranet-text-204", 500);
        var text204 = await app.GetAsync("/k/laranet-text-204");
        Assert.Contains("status code 204", text204.Exception!.Message);

        // Request headers: what Kestrel answers with 400, the in-process client refuses to send; what Kestrel accepts,
        // the application gets as Kestrel gives it (UTF-8, other control characters kept, surrounding spaces trimmed).
        var headerCases = new (string Name, string Value, string Kestrel)[]
        {
            ("X-Name", "Café", "0043 0061 0066 00E9"),
            ("X-Name", "a\u0001b", "0061 0001 0062"),
            ("X-Name", "a\u007Fb", "0061 007F 0062"),
            ("X-Name", "a\tb", "0061 0009 0062"),
            ("X-Name", "  padded\t", "0070 0061 0064 0064 0065 0064"),
            ("X-Name", "\ud800", "FFFD"),
            ("X-Name", "a\u0000b", "400"),
            ("X-Né", "a", "400"),
            ("X Name", "a", "400"),
        };
        foreach (var (name, value, kestrelAnswer) in headerCases)
        {
            var reply = await RawHttp.SendAsync(port, "GET", "/k/echo-header", [new("Host", "localhost"), new(name, value)], [], Encoding.UTF8);
            var status = reply.StatusLine.Split(' ')[1];
            Assert.Equal(kestrelAnswer, status == "200" ? Encoding.UTF8.GetString(reply.Body) : status);
            if (status == "200")
            {
                (await app.WithHeader(name, value).GetAsync("/k/echo-header")).AssertOk().AssertContent(kestrelAnswer);
            }
            else
            {
                var refused = await Assert.ThrowsAsync<ArgumentException>(() => app.WithHeader(name, value).GetAsync("/k/echo-header"));
                Assert.StartsWith("Kestrel answers 400 Bad Request (\"Malformed request: invalid headers.\") to the request header [", refused.Message);
            }
            app.WithoutHeader(name);
        }

        // N3: a body shorter than its Content-Length, after the response started. Kestrel sends the three bytes and
        // closes the connection, so the client cannot read the ten it was promised; the in-process message says so first.
        await Assert.ThrowsAsync<EndOfStreamException>(() => RawHttp.SendAsync(port, "GET", "/k/short-body", justHost, []));
        var shortBody = await Assert.ThrowsAsync<InvalidOperationException>(() => app.GetAsync("/k/short-body"));
        Assert.StartsWith("Response Content-Length mismatch: too few bytes written (3 of 10). The response started with status 200 and Content-Length 10, and the application wrote only 3 bytes. The application wrote to the raw response, which started it, and then returned a response", shortBody.Message);
        Assert.EndsWith("Then: InvalidOperationException: StatusCode cannot be set because the response has already started.", shortBody.Message);

        await RequestLimits(app, port);
    }

    /// <summary>
    /// Verification 1, N1: what Kestrel 10 refuses before the application runs (measured on both hosts), the in-process
    /// transport refuses with the same status in its message; one byte under each limit, both answer 200.
    /// </summary>
    private static async Task RequestLimits(TestApplication app, int port)
    {
        List<KeyValuePair<string, string>> Host(params (string Name, string Value)[] more) =>
            [new("Host", "localhost"), .. more.Select(static h => new KeyValuePair<string, string>(h.Name, h.Value))];
        // "GET " + target + " HTTP/1.1\r\n" is 15 bytes more than the target; "Host: localhost\r\n" is 17 bytes, and
        // "X-Big: " + value + "\r\n" is 9 more than the value.
        var lineAtLimit = "/k/echo-target?q=" + new string('a', 8192 - 15 - "/k/echo-target?q=".Length);
        var cases = new (string Name, string Target, List<KeyValuePair<string, string>> Headers, int Status)[]
        {
            ("request line of 8192 bytes", lineAtLimit, Host(), 200),
            ("request line of 8193 bytes", lineAtLimit + "a", Host(), 414),
            ("header lines of 32768 bytes", "/k/echo-target", Host(("X-Big", new string('a', 32768 - 17 - 9))), 200),
            ("header lines of 32769 bytes", "/k/echo-target", Host(("X-Big", new string('a', 32768 - 17 - 9 + 1))), 431),
            ("header lines of 32769 bytes in UTF-8", "/k/echo-target", Host(("X-Big", new string('é', (32768 - 17 - 9) / 2) + "a")), 431),
            ("100 headers", "/k/echo-target", Host([.. Enumerable.Range(0, 99).Select(static i => ($"X-{i}", "a"))]), 200),
            ("101 headers", "/k/echo-target", Host([.. Enumerable.Range(0, 100).Select(static i => ($"X-{i}", "a"))]), 431),
            ("a fragment", "/k/echo-target#top", Host(), 400),
            ("a fragment after a query", "/k/echo-target?q=a#top", Host(), 400),
            ("a raw space", "/k/echo-target?q=a b", Host(), 400),
            ("non-ASCII text", "/k/echo-target?q=é", Host(), 400),
            ("no leading slash", "k/echo-target", Host(), 400),
            ("characters Kestrel accepts", "/k/echo-target?q=\"<>{|}\\^`\u0001\u007F", Host(), 200),
        };
        var failures = new List<string>();
        foreach (var (name, target, headers, status) in cases)
        {
            var wire = await RawHttp.SendAsync(port, "GET", target, headers, [], Encoding.UTF8);
            var kestrel = int.Parse(wire.StatusLine.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
            string inProcess;
            try
            {
                var memory = await InProcessTransport.SendAsync(app.Application.Kernel, new InProcessTransport.Outgoing("GET", target, headers, []), static _ => { }, default);
                inProcess = $"{memory.StatusCode} {Encoding.UTF8.GetString(memory.Body)}";
                if (kestrel == 200 && inProcess != $"200 {Encoding.UTF8.GetString(wire.Body)}")
                    failures.Add($"{name}: Kestrel answered [{Encoding.UTF8.GetString(wire.Body)}], in process [{inProcess}]");
            }
            catch (ArgumentException e)
            {
                inProcess = e.Message;
            }
            if (kestrel != status)
                failures.Add($"{name}: Kestrel answered {kestrel}, expected {status}");
            if (status != 200 && !inProcess.StartsWith($"Kestrel answers {status} ", StringComparison.Ordinal))
                failures.Add($"{name}: in process gave [{inProcess}], expected a refusal with {status}");
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));

        // The test client sends what a browser or HttpClient sends: no fragment, and spaces and non-ASCII text
        // percent-encoded, so the application gets the same decoded query as Laravel's test client gives.
        (await app.GetAsync("/k/echo-target?q=a b é#top")).AssertOk().AssertContent("/k/echo-target?q=a%20b%20%C3%A9 q=[a b é]");
        var sameOnKestrel = await RawHttp.SendAsync(port, "GET", "/k/echo-target?q=a%20b%20%C3%A9", Host(), []);
        Assert.Equal("/k/echo-target?q=a%20b%20%C3%A9 q=[a b é]", Encoding.UTF8.GetString(sameOnKestrel.Body));
        Assert.Equal("/k/echo-target?q=%22%3C%3E%7B%7C%7D%5C%5E%60", TestApplication.Target("/k/echo-target?q=\"<>{|}\\^`"));
        Assert.Equal("/b", TestApplication.Target("/a/../b"));
        // The test client's own headers count: a cookie over the limit is refused, as Kestrel would refuse it.
        var tooLong = await Assert.ThrowsAsync<ArgumentException>(() => app.GetAsync("/k/echo-target?q=" + new string('a', 8200)));
        Assert.StartsWith("Kestrel answers 414 URI Too Long to this request: its request line is ", tooLong.Message);
        app.WithUnencryptedCookie("big", new string('a', 33_000));
        var bigCookie = await Assert.ThrowsAsync<ArgumentException>(() => app.GetAsync("/k/echo-target"));
        Assert.StartsWith("Kestrel answers 431 Request Header Fields Too Large to this request: its header lines are ", bigCookie.Message);
        Assert.EndsWith("The largest is [Cookie], 33004 bytes. (Parameter 'headers')", bigCookie.Message);
        app.WithoutCookies();
    }

    private static async Task SameStatusAndBody(TestApplication app, int port, string target, int status)
    {
        List<KeyValuePair<string, string>> headers = [new("Host", "localhost"), new("Accept", "application/json")];
        var wire = await RawHttp.SendAsync(port, "GET", target, headers, []);
        var memory = await InProcessTransport.SendAsync(app.Application.Kernel, new InProcessTransport.Outgoing("GET", target, headers, []), static _ => { }, default);
        Assert.Equal($"HTTP/1.1 {status} {ReasonPhrases.GetReasonPhrase(status)}", wire.StatusLine);
        Assert.Equal(status, memory.StatusCode);
        Assert.Equal(Encoding.UTF8.GetString(wire.Body), Encoding.UTF8.GetString(memory.Body));
    }

    // ------------------------------------------------------------------ finding 7: the middleware seam

    private static ApplicationBuilder GeneratedControllers() => Application.Configure()
        .WithServices(static s =>
        {
            GeneratedRouteRegistry.RegisterControllers(s);
            s.AddScoped<ITestRepo, InMemoryTestRepo>();
            s.AddRouteModelBinder<TestPost, string, InMemoryTestPostBinder>();
            s.AddRouteModelBinder<TestPost, int, InMemoryTestPostBinder>();
            UnusedRouteServices.Register(s);
        })
        .WithRoutes(static r => r.Map(GeneratedRouteRegistry.MapRoutes));

    [Fact]
    public async Task WithoutMiddleware_SkipsAGeneratedControllersAttributeMiddleware_OnlyForTheTestClient()
    {
        // SampleGeneratedController's POST /items has [Middleware<TestAuthMiddleware>], which answers 401 to
        // X-Api-Key: deny and adds X-Auth: ok otherwise.
        await using var app = TestApplication.Create(GeneratedControllers());
        var body = new System.Text.Json.Nodes.JsonObject { ["title"] = "LaraNet" };
        app.WithHeader("X-Api-Key", "deny");
        (await app.PostJsonAsync("/items", body)).AssertUnauthorized();

        app.WithoutMiddleware<TestAuthMiddleware>();
        (await app.PostJsonAsync("/items", body)).AssertCreated().AssertHeaderMissing("X-Auth").AssertJsonPath("title", "LaraNet");

        // The same application on Kestrel, in the same process, while the test client skips the middleware: a request
        // from the network still goes through it. The skip is a request item that only the in-process client sets, and
        // a client cannot set a request item, not even with a header of the same name.
        var port = TestPorts.Free();
        await using var host = await BrowserHost.StartAsync(app.Application, port);
        var json = "{\"title\":\"LaraNet\"}"u8.ToArray();
        List<KeyValuePair<string, string>> headers =
        [
            new("Host", "localhost"), new("Content-Type", "application/json"), new("X-Api-Key", "deny"),
            new("laranet.testing.middleware-filter", "skip"),
        ];
        var denied = await RawHttp.SendAsync(port, "POST", "/items", headers, json);
        Assert.StartsWith("HTTP/1.1 401", denied.StatusLine);
        var allowed = await RawHttp.SendAsync(port, "POST", "/items", [new("Host", "localhost"), new("Content-Type", "application/json")], json);
        Assert.StartsWith("HTTP/1.1 201", allowed.StatusLine);
        Assert.Contains(allowed.Headers, h => h.Key == "X-Auth" && h.Value == "ok");

        // And the test client itself, once WithMiddleware() is back on.
        (await app.WithMiddleware().PostJsonAsync("/items", body)).AssertUnauthorized();
    }

    [Fact]
    public void TheSkipSeam_IsNotPublic()
    {
        // The hook is internal to LaraNet.Core, visible only to LaraNet.Testing (and this test assembly); the only
        // public addition is MiddlewareChain.Factory<T>(), which returns the cached factory and skips nothing.
        // M18's LaraNet.Mail also sees Core's internals (slot capture and HtmlContent for Markdown mail); it is a
        // first-party package and does not touch TestingHooks. M20's LaraNet.Storage sees them for SecureRoot (the
        // handle-relative containment primitive shared with static files); it does not touch TestingHooks either.
        var hooks = typeof(MiddlewareChain).Assembly.GetType("LaraNet.Core.Http.TestingHooks", throwOnError: true)!;
        Assert.False(hooks.IsPublic);
        var visibleTo = typeof(MiddlewareChain).Assembly
            .GetCustomAttributes(typeof(System.Runtime.CompilerServices.InternalsVisibleToAttribute), false)
            .Cast<System.Runtime.CompilerServices.InternalsVisibleToAttribute>()
            .Select(static a => a.AssemblyName)
            .Order(StringComparer.Ordinal);
        Assert.Equal(["LaraNet.Mail", "LaraNet.Storage", "LaraNet.Testing", "LaraNet.Tests"], visibleTo);
        Assert.Same(MiddlewareChain.Factory<TestAuthMiddleware>(), MiddlewareChain.Factory<TestAuthMiddleware>());
    }
}

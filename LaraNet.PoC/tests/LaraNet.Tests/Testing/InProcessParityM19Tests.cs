using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using LaraNet.Core.Web;
using LaraNet.Core.Hosting;
using LaraNet.Testing;
using LaraNet.Testing.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Testing;

/// <summary>
/// M19: the in-process client and Kestrel answer the same request with the same bytes. One application serves both: on
/// a port (raw Kestrel, then the ASP.NET Core adapter) and through <c>InProcessTransport</c>. Each request is sent with
/// the same headers and body both ways, over a raw socket to Kestrel so nothing in between rewrites the response. The
/// clock is frozen, and requests that need a session replay one session cookie, so the application's own output is
/// deterministic.
/// </summary>
/// <remarks>
/// Compared: the status line, every header line (as a multiset: Kestrel writes its known headers in its own fixed
/// order), and the body bytes (de-chunked; chunked framing itself is compared through <c>Transfer-Encoding</c>). Not
/// compared: <c>Date</c> and <c>Server</c>, which Kestrel adds on the wire. Encrypted cookie values are compared after
/// decryption, because each encryption uses a fresh nonce; a cookie's <c>expires</c>, which comes from the machine's
/// clock; the sample's <c>X-Response-Time-Us</c>, compared by name since it measures each request; the connection part
/// of the trace identifier; and, in the two responses that start a session (a first visit, a login), the random session ID and CSRF token
/// (placeholders on both sides, with the bodies still compared character for character and by length).
/// </remarks>
public sealed partial class InProcessParityM19Tests
{
    private const string Html = "text/html,application/xhtml+xml";

    public static TheoryData<BrowserHostKind> Hosts => new()
    {
        BrowserHostKind.RawKestrel,
        BrowserHostKind.AspNetCore,
    };

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task InProcessAndKestrel_GiveTheSameResponses(BrowserHostKind kind)
    {
        var port = TestPorts.Free();
        // Vite points at a dev server, so the Inertia root view needs no built manifest (as in InertiaPagesM11Tests).
        await using var app = M19Apps.InMemory(services: s => s.AddVite(new ViteOptions { PublicPath = Path.GetTempPath(), DevServerUrl = "http://127.0.0.1:5173" }));
        app.Clock.TravelTo(new DateTimeOffset(2026, 12, 15, 9, 30, 0, TimeSpan.Zero));
        await using var host = await BrowserHost.StartAsync(app.Application, port, kind);

        // A session for the requests that need one: its cookie and CSRF token are replayed both ways.
        var login = await app.GetAsync("/login");
        var session = $"laranet_session={app.Cookies["laranet_session"]}; XSRF-TOKEN={app.Cookies["XSRF-TOKEN"]}";
        var token = login.Session!.Data["_token"];

        var cases = new List<(string Name, string Method, string Target, List<KeyValuePair<string, string>> Headers, byte[] Body)>
        {
            ("health", "GET", "/health", [], []),
            ("HEAD (no HEAD route) 404", "HEAD", "/health", [], []),
            ("API 404", "GET", "/api/v1/nothing-here", [new("Accept", "application/json")], []),
            ("web 404", "GET", "/nothing-here", [new("Accept", Html)], []),
            ("wrong method 404", "DELETE", "/health", [], []),
            ("user JSON", "GET", "/api/v1/users/1", [new("Accept", "application/json")], []),
            ("route model binding JSON", "GET", "/api/v1/posts/hello-laranet", [new("Accept", "application/json")], []),
            ("escaped path and query", "GET", "/api/v1/posts/hello%2Dlaranet?x=%2F&y=a+b", [new("Accept", "application/json")], []),
            ("invalid JSON 400", "POST", "/api/v1/users", [new("Content-Type", "application/json"), new("Accept", "application/json")], "{\"name\":"u8.ToArray()),
            ("wrong media type 415", "POST", "/api/v1/users", [new("Content-Type", "text/plain"), new("Accept", "application/json")], "name=x"u8.ToArray()),
            ("validation 422", "POST", "/api/v1/posts", [new("Content-Type", "application/json"), new("Accept", "application/json")], "{\"slug\":\"\",\"title\":\"\",\"body\":\"\"}"u8.ToArray()),
            ("unknown model 404", "GET", "/api/v1/posts/no-such-post", [new("Accept", "application/json")], []),
            ("new session (login page)", "GET", "/login", [new("Accept", Html)], []),
            ("login page", "GET", "/login", [new("Accept", Html), new("Cookie", session)], []),
            ("home page", "GET", "/", [new("Accept", Html), new("Cookie", session)], []),
            ("CSRF 419", "POST", "/login", [new("Accept", Html), new("Cookie", session), new("Content-Type", "application/x-www-form-urlencoded")], "email=ada%40laranet.dev&password=x"u8.ToArray()),
            ("failed login redirects back", "POST", "/login",
                [new("Accept", Html), new("Cookie", session), new("Referer", "http://localhost/login"), new("Content-Type", "application/x-www-form-urlencoded")],
                Encoding.UTF8.GetBytes($"_token={Uri.EscapeDataString(token)}&email=ada%40laranet.dev&password=wrong")),
            ("login redirects home", "POST", "/login",
                [new("Accept", Html), new("Cookie", session), new("Content-Type", "application/x-www-form-urlencoded")],
                Encoding.UTF8.GetBytes($"_token={Uri.EscapeDataString(token)}&email=ada%40laranet.dev&password=password")),
            ("validation redirect (web)", "POST", "/login",
                [new("Accept", Html), new("Cookie", session), new("Referer", "http://localhost/login"), new("Content-Type", "application/x-www-form-urlencoded")],
                Encoding.UTF8.GetBytes($"_token={Uri.EscapeDataString(token)}&email=&password=")),
            ("upload (multipart)", "POST", "/uploads",
                [new("Accept", Html), new("Cookie", session), new("X-CSRF-TOKEN", token), new("Content-Type", "multipart/form-data; boundary=XyZ")],
                Encoding.UTF8.GetBytes("--XyZ\r\nContent-Disposition: form-data; name=\"note\"\r\n\r\nhi\r\n--XyZ\r\nContent-Disposition: form-data; name=\"attachment\"; filename=\"a.txt\"\r\nContent-Type: text/plain\r\n\r\nhello\r\n--XyZ--\r\n")),
            ("Inertia first visit", "GET", "/inertia", [new("Accept", Html), new("Cookie", session)], []),
            ("Inertia visit", "GET", "/inertia", [new("Accept", "text/html, application/xhtml+xml"), new("Cookie", session), new("X-Inertia", "true"), new("X-Requested-With", "XMLHttpRequest")], []),
        };

        var protector = app.Services.GetRequiredService<CookieProtector>();
        var failures = new List<string>();
        var statuses = new List<string>();
        var regenerated = 0;
        foreach (var (name, method, target, headers, body) in cases)
        {
            var all = new List<KeyValuePair<string, string>> { new("Host", "localhost") };
            all.AddRange(headers);

            var wire = await RawHttp.SendAsync(port, method, target, all, body);
            var memory = await InProcessTransport.SendAsync(app.Application.Kernel, new InProcessTransport.Outgoing(method, target, all, body), static _ => { }, default);

            var expected = Describe(wire.StatusLine, wire.Headers, protector);
            var actual = Describe($"HTTP/1.1 {memory.StatusCode} {memory.ReasonPhrase ?? ReasonPhrases.GetReasonPhrase(memory.StatusCode)}", memory.Headers, protector);
            statuses.Add($"{name}: {memory.StatusCode}");
            var expectedBody = Encoding.UTF8.GetString(wire.Body);
            var actualBody = Encoding.UTF8.GetString(memory.Body);
            var exactBytes = true;

            // A response that starts or regenerates a session has a random session ID and CSRF token, different on
            // each side by design: those two values (and only those) become placeholders on both sides.
            var expectedSecrets = SessionSecrets(expected);
            var actualSecrets = SessionSecrets(actual);
            if (!expectedSecrets.SequenceEqual(actualSecrets))
            {
                (expected, expectedBody) = Hide(expected, expectedBody, expectedSecrets);
                (actual, actualBody) = Hide(actual, actualBody, actualSecrets);
                exactBytes = false;
                regenerated++;
            }

            if (expected != actual)
                failures.Add($"{name} ({method} {target}): headers differ\n--- Kestrel\n{expected}\n--- in process\n{actual}");
            var bodiesMatch = exactBytes ? wire.Body.AsSpan().SequenceEqual(memory.Body) : expectedBody == actualBody && wire.Body.Length == memory.Body.Length;
            if (!bodiesMatch)
                failures.Add($"{name} ({method} {target}): bodies differ\n--- Kestrel ({wire.Body.Length} bytes)\n{expectedBody}\n--- in process ({memory.Body.Length} bytes)\n{actualBody}");
        }
        Assert.True(failures.Count == 0, $"{failures.Count} of {cases.Count} responses differ on {kind}:\n\n" + string.Join("\n\n", failures));
        // Every other response was compared byte for byte; these are the ones that start a session.
        Assert.Equal(2, regenerated);
        Assert.Equal(
            "health: 200|HEAD (no HEAD route) 404: 404|API 404: 404|web 404: 404|wrong method 404: 404|user JSON: 200|" +
            "route model binding JSON: 200|escaped path and query: 200|invalid JSON 400: 400|wrong media type 415: 415|" +
            "validation 422: 422|unknown model 404: 404|new session (login page): 200|login page: 200|home page: 200|" +
            "CSRF 419: 419|failed login redirects back: 302|login redirects home: 302|validation redirect (web): 302|" +
            "upload (multipart): 200|Inertia first visit: 200|Inertia visit: 200",
            string.Join("|", statuses));
    }

    /// <summary>
    /// Finding 18: the same comparison through the test client, with what it adds to a request (the browser
    /// <c>Accept</c> and <c>User-Agent</c>, the cookie header from its jar, the automatic <c>X-CSRF-TOKEN</c>). Each
    /// request goes through <see cref="TestApplication"/> first; what it sent is then replayed to Kestrel byte for byte.
    /// Only requests that can be replayed are used: a successful login regenerates the session, so its replay would
    /// differ by design.
    /// </summary>
    [Theory]
    [MemberData(nameof(ClientHosts))]
    public async Task TheTestClient_GetsWhatKestrelSends(BrowserHostKind kind)
    {
        var port = TestPorts.Free();
        await using var app = M19Apps.InMemory(services: s => s.AddVite(new ViteOptions { PublicPath = Path.GetTempPath(), DevServerUrl = "http://127.0.0.1:5173" }));
        app.Clock.TravelTo(new DateTimeOffset(2026, 12, 15, 9, 30, 0, TimeSpan.Zero));
        await using var host = await BrowserHost.StartAsync(app.Application, port, kind);
        var protector = app.Services.GetRequiredService<CookieProtector>();

        var steps = new List<(string Name, Func<Task<TestResponse>> Send, int Status)>
        {
            ("first visit", () => app.GetAsync("/login"), 200),
            ("page with the session cookie", () => app.GetAsync("/"), 200),
            ("failed login, automatic CSRF header", () => app.PostAsync("/login", [new("email", "ada@laranet.dev"), new("password", "wrong")]), 302),
            ("validation redirect", () => app.PostAsync("/login", [new("email", ""), new("password", "")]), 302),
            ("JSON", () => app.GetJsonAsync("/api/v1/users/1"), 200),
            ("JSON 422", () => app.PostJsonAsync("/api/v1/posts", new System.Text.Json.Nodes.JsonObject { ["slug"] = "" }), 422),
            ("web 404", () => app.GetAsync("/nothing-here"), 404),
            ("Inertia first visit", () => app.GetAsync("/inertia"), 200),
        };
        var failures = new List<string>();
        foreach (var (name, send, status) in steps)
        {
            var response = await send();
            var sent = app.LastSent!;
            var wire = await RawHttp.SendAsync(port, sent.Method, sent.Target, sent.Headers, sent.Body);
            var expected = Describe(wire.StatusLine, wire.Headers, protector);
            var actual = Describe($"HTTP/1.1 {response.StatusCode} {ReasonPhrases.GetReasonPhrase(response.StatusCode)}", response.Headers, protector);
            var expectedBody = Encoding.UTF8.GetString(wire.Body);
            var actualBody = response.Content;
            var expectedSecrets = SessionSecrets(expected);
            var actualSecrets = SessionSecrets(actual);
            if (!expectedSecrets.SequenceEqual(actualSecrets))
            {
                (expected, expectedBody) = Hide(expected, expectedBody, expectedSecrets);
                (actual, actualBody) = Hide(actual, actualBody, actualSecrets);
            }
            if (response.StatusCode != status)
                failures.Add($"{name}: status {response.StatusCode}, expected {status}");
            if (expected != actual)
                failures.Add($"{name}: headers differ\n--- Kestrel\n{expected}\n--- test client\n{actual}");
            if (expectedBody != actualBody)
                failures.Add($"{name}: bodies differ\n--- Kestrel\n{expectedBody}\n--- test client\n{actualBody}");
        }
        Assert.True(failures.Count == 0, string.Join("\n\n", failures));
    }

    public static TheoryData<BrowserHostKind> ClientHosts => new()
    {
        BrowserHostKind.RawKestrel,
        BrowserHostKind.AspNetCore,
    };

    private static string Describe(string statusLine, IEnumerable<KeyValuePair<string, string>> headers, CookieProtector protector)
    {
        var lines = headers
            .Where(static h => !h.Key.Equals("Date", StringComparison.OrdinalIgnoreCase) && !h.Key.Equals("Server", StringComparison.OrdinalIgnoreCase))
            .Select(h => $"{h.Key.ToLowerInvariant()}: {Normalized(h.Key, h.Value, protector)}")
            .Order(StringComparer.Ordinal);
        return statusLine + "\n" + string.Join("\n", lines);
    }

    private static string Normalized(string name, string value, CookieProtector protector) => name.ToLowerInvariant() switch
    {
        // The cookie's expires is computed from the machine's clock (not the application's TimeProvider), so it can
        // tick over between the two requests; max-age is compared.
        "set-cookie" => Expires().Replace(Decrypted(value, protector), "expires=<now + max-age>"),
        // The sample's timing middleware measures each request: the header is compared, its microseconds are not.
        "x-response-time-us" => "<elapsed>",
        // Kestrel's trace identifier is the connection ID and the request number; the in-process one has the same
        // format, and the connection IDs differ.
        "x-correlation-id" => TraceId().Replace(value, "<connection>:$1"),
        _ => value,
    };

    private static string[] SessionSecrets(string description)
        => [.. SessionId().Matches(description).Select(static m => m.Groups[1].Value), .. CsrfToken().Matches(description).Select(static m => m.Groups[1].Value)];

    private static (string Headers, string Body) Hide(string headers, string body, string[] secrets)
    {
        foreach (var secret in secrets.Distinct())
        {
            headers = headers.Replace(secret, "<random>", StringComparison.Ordinal);
            body = body.Replace(secret, "<random>", StringComparison.Ordinal);
        }
        return (headers, body);
    }

    [GeneratedRegex("expires=[^;]+")]
    private static partial Regex Expires();

    [GeneratedRegex("^[0-9A-V]{13}:([0-9A-F]{8})$")]
    private static partial Regex TraceId();

    [GeneratedRegex("\"Id\":\"([^\"]+)\"")]
    private static partial Regex SessionId();

    [GeneratedRegex("\"_token\":\"([^\"]+)\"")]
    private static partial Regex CsrfToken();

    private static string Decrypted(string setCookie, CookieProtector protector)
    {
        var semicolon = setCookie.IndexOf(';');
        var pair = semicolon < 0 ? setCookie : setCookie[..semicolon];
        var eq = pair.IndexOf('=');
        var name = pair[..eq];
        var value = Uri.UnescapeDataString(pair[(eq + 1)..]);
        return protector.TryDecrypt(name, value, out var plain)
            ? $"{name}=<decrypted:{plain}>{(semicolon < 0 ? "" : setCookie[semicolon..])}"
            : setCookie;
    }
}

/// <summary>A minimal HTTP/1.1 client over a socket, so the test sees exactly what Kestrel wrote.</summary>
internal static class RawHttp
{
    public sealed record Reply(string StatusLine, List<KeyValuePair<string, string>> Headers, byte[] Body);

    public static async Task<Reply> SendAsync(int port, string method, string target, IEnumerable<KeyValuePair<string, string>> headers, byte[] body, Encoding? headerEncoding = null)
    {
        using var socket = new TcpClient();
        await socket.ConnectAsync("127.0.0.1", port);
        var stream = socket.GetStream();
        var head = new StringBuilder($"{method} {target} HTTP/1.1\r\n");
        foreach (var (name, value) in headers)
            head.Append(name).Append(": ").Append(value).Append("\r\n");
        if (body.Length > 0 || method is not ("GET" or "HEAD" or "DELETE" or "OPTIONS"))
            head.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        head.Append("\r\n");
        await stream.WriteAsync((headerEncoding ?? Encoding.ASCII).GetBytes(head.ToString()));
        await stream.WriteAsync(body);

        var reader = new Reader(stream);
        var statusLine = await reader.LineAsync();
        var replyHeaders = new List<KeyValuePair<string, string>>();
        for (var line = await reader.LineAsync(); line.Length > 0; line = await reader.LineAsync())
        {
            var colon = line.IndexOf(':');
            replyHeaders.Add(new(line[..colon], line[(colon + 1)..].Trim()));
        }

        string? Get(string name) => replyHeaders.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
        var status = int.Parse(statusLine.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
        byte[] replyBody;
        if (method == "HEAD" || status is 204 or 304)
            replyBody = [];
        else if (Get("Transfer-Encoding") is "chunked")
        {
            using var all = new MemoryStream();
            while (true)
            {
                var size = Convert.ToInt32((await reader.LineAsync()).Split(';')[0], 16);
                if (size == 0)
                {
                    await reader.LineAsync();
                    break;
                }
                all.Write(await reader.BytesAsync(size));
                await reader.LineAsync();
            }
            replyBody = all.ToArray();
        }
        else
            replyBody = await reader.BytesAsync(int.Parse(Get("Content-Length") ?? "0", System.Globalization.CultureInfo.InvariantCulture));
        return new Reply(statusLine, replyHeaders, replyBody);
    }

    private sealed class Reader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[16384];
        private int _start;
        private int _end;

        private async Task FillAsync()
        {
            if (_start == _end)
                _start = _end = 0;
            var read = await stream.ReadAsync(_buffer.AsMemory(_end));
            if (read == 0)
                throw new EndOfStreamException();
            _end += read;
        }

        public async Task<string> LineAsync()
        {
            var line = new List<byte>();
            while (true)
            {
                if (_start == _end)
                    await FillAsync();
                var b = _buffer[_start++];
                if (b == '\n')
                    return Encoding.ASCII.GetString(line.ToArray()).TrimEnd('\r');
                line.Add(b);
            }
        }

        public async Task<byte[]> BytesAsync(int count)
        {
            var result = new byte[count];
            var filled = 0;
            while (filled < count)
            {
                if (_start == _end)
                    await FillAsync();
                var take = Math.Min(count - filled, _end - _start);
                Buffer.BlockCopy(_buffer, _start, result, filled, take);
                _start += take;
                filled += take;
            }
            return result;
        }
    }
}

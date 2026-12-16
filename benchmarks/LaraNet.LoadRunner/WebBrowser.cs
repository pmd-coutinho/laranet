using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Npgsql;
using Publishing.Data;

/// <summary>
/// M9 browser page cycle for <c>--suite web</c>. Each worker is one signed-in browser with its own cookies and its
/// own draft. A cycle is the full form round trip through the M10 pages: GET the edit form and read the session's
/// CSRF token, PUT it (POST + <c>_method</c>) with the token and the cookies, follow the 302 and check that the
/// page renders the "Draft saved." flash. The next cycle's GET checks that the flash is gone. Cookies and redirects
/// are handled here, so the <see cref="HttpClient"/> must not keep cookies or follow redirects.
/// </summary>
sealed class WebBrowser
{
    private const string FlashSaved = "<p class=\"flash\" role=\"status\">Draft saved.</p>";
    private const string FlashClass = "class=\"flash\"";

    private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);
    private readonly List<double> _requestLatenciesUs = new(1 << 16);
    private long _cycle;

    private WebBrowser(string slug, string email)
    {
        Slug = slug;
        Email = email;
    }

    public string Slug { get; }
    public string Email { get; }
    public long HttpRequests { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>Signs one browser in per worker. Worker w edits draft web-draft-(w+1), owned by its seeded author.</summary>
    public static async Task<WebBrowser[]> SignInAllAsync(HttpClient client, int workers)
    {
        var browsers = new WebBrowser[workers];
        for (var w = 0; w < workers; w++)
        {
            var index = w + 1;
            browsers[w] = await SignInAsync(client, $"web-draft-{index:D6}", AuthorOfSeededDraft(index).Email);
        }
        return browsers;
    }

    private static SeedAuthorDefinition AuthorOfSeededDraft(int index)
        => PostDatabaseInitializer.CanonicalSeedAuthors[index % PostDatabaseInitializer.CanonicalSeedAuthors.Count];

    internal static async Task<WebBrowser> SignInAsync(HttpClient client, string slug, string email)
    {
        var browser = new WebBrowser(slug, email);
        var (status, _, html) = await browser.SendAsync(client, HttpMethod.Get, "/login", null);
        Expect(status == HttpStatusCode.OK, $"GET /login returned {(int)status}.");
        var (posted, location, _) = await browser.SendAsync(client, HttpMethod.Post, "/login", new FormUrlEncodedContent(
        [
            new("_token", CsrfToken(html)),
            new("email", email),
            new("password", "password")
        ]));
        Expect(posted == HttpStatusCode.Found && location is not null, $"POST /login as {email} returned {(int)posted}, not a redirect.");
        // Follow the redirect like a browser, which also consumes the "Welcome back" flash.
        var (landed, _, home) = await browser.SendAsync(client, HttpMethod.Get, location!, null);
        Expect(landed == HttpStatusCode.OK && home.Contains("Welcome back", StringComparison.Ordinal),
            $"GET {location} after signing in as {email} returned {(int)landed} without the welcome flash.");
        return browser;
    }

    /// <summary>
    /// One cycle. Returns null on success, or what went wrong. Latencies of the three requests are recorded when asked.
    /// </summary>
    private async Task<string?> CycleAsync(HttpClient client, bool record)
    {
        var cycle = ++_cycle;
        var edit = $"/posts/{Slug}/edit";

        var (status, _, form) = await TimedAsync(client, HttpMethod.Get, edit, null, record);
        if (status != HttpStatusCode.OK)
            return $"GET {edit} returned {(int)status}";
        if (form.Contains(FlashClass, StringComparison.Ordinal))
            return $"GET {edit} still shows the previous cycle's flash";

        var title = $"Web draft {Slug} #{cycle}";
        var (updated, location, _) = await TimedAsync(client, HttpMethod.Post, $"/posts/{Slug}", new FormUrlEncodedContent(
        [
            new("_token", CsrfToken(form)),
            new("_method", "PUT"),
            new("title", title),
            new("body", $"Edited through the browser form, cycle {cycle}.")
        ]), record);
        if (updated != HttpStatusCode.Found || location is null)
            return $"PUT /posts/{Slug} returned {(int)updated}";

        var target = new Uri(location, UriKind.RelativeOrAbsolute) is { IsAbsoluteUri: true } absolute ? absolute.PathAndQuery : location;
        if (target != edit)
            return $"PUT /posts/{Slug} redirected to {location}";
        var (followed, _, page) = await TimedAsync(client, HttpMethod.Get, target, null, record);
        if (followed != HttpStatusCode.OK)
            return $"GET {target} after the redirect returned {(int)followed}";
        if (!page.Contains(FlashSaved, StringComparison.Ordinal))
            return $"GET {target} after the redirect has no \"Draft saved.\" flash";
        if (!page.Contains(WebUtility.HtmlEncode(title), StringComparison.Ordinal))
            return $"GET {target} after the redirect does not show the saved title";
        return null;
    }

    private async Task<(HttpStatusCode Status, string? Location, string Body)> TimedAsync(
        HttpClient client, HttpMethod method, string path, HttpContent? content, bool record)
    {
        var start = Stopwatch.GetTimestamp();
        var result = await SendAsync(client, method, path, content).ConfigureAwait(false);
        if (record)
            _requestLatenciesUs.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
        return result;
    }

    /// <summary>The Cookie header this browser sends.</summary>
    public string CookieHeader => string.Join("; ", _cookies.Select(static c => $"{c.Key}={c.Value}"));

    internal async Task<(HttpStatusCode Status, string? Location, string Body)> SendAsync(
        HttpClient client, HttpMethod method, string path, HttpContent? content, string? referer = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (referer is not null)
            request.Headers.Referrer = new Uri(client.BaseAddress!, referer);
        if (_cookies.Count > 0)
            request.Headers.Add("Cookie", string.Join("; ", _cookies.Select(static c => $"{c.Key}={c.Value}")));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead).ConfigureAwait(false);
        HttpRequests++;
        if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (var header in setCookies)
                ApplySetCookie(header);
        }
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return (response.StatusCode, response.Headers.Location?.OriginalString, body);
    }

    private void ApplySetCookie(string header)
    {
        var parts = header.Split(';', StringSplitOptions.TrimEntries);
        var eq = parts[0].IndexOf('=');
        if (eq <= 0)
            return;
        var name = parts[0][..eq];
        var value = parts[0][(eq + 1)..];
        var expired = value.Length == 0 || parts.Skip(1).Any(static a =>
            a.Equals("Max-Age=0", StringComparison.OrdinalIgnoreCase) ||
            (a.StartsWith("Expires=", StringComparison.OrdinalIgnoreCase) &&
             DateTimeOffset.TryParse(a[8..], out var at) && at < DateTimeOffset.UtcNow));
        if (expired)
            _cookies.Remove(name);
        else
            _cookies[name] = value;
    }

    internal static string CsrfToken(string html)
    {
        const string marker = "name=\"_token\" value=\"";
        var at = html.IndexOf(marker, StringComparison.Ordinal);
        Expect(at >= 0, "The page has no _token field.");
        var start = at + marker.Length;
        var end = html.IndexOf('"', start);
        return WebUtility.HtmlDecode(html[start..end]);
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("Web cycle: " + message);
    }

    /// <summary>Runs every browser in its own loop until the deadline. One count and one latency per cycle.</summary>
    public static async Task<(long Total, long Errors, double[] LatenciesUs)> ExecuteLoadAsync(
        HttpClient client, WebBrowser[] browsers, TimeSpan duration, bool recordLatencies)
    {
        using var cts = new CancellationTokenSource(duration);
        long total = 0, errors = 0;
        var samples = new ConcurrentBag<double[]>();
        foreach (var browser in browsers)
            browser._requestLatenciesUs.Clear();

        await Task.WhenAll(browsers.Select(browser => Task.Run(async () =>
        {
            var latencies = recordLatencies ? new List<double>(4096) : null;
            long count = 0, failed = 0;
            while (!cts.IsCancellationRequested)
            {
                var start = Stopwatch.GetTimestamp();
                string? error;
                try
                {
                    error = await browser.CycleAsync(client, recordLatencies).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    error = ex.GetType().Name + ": " + ex.Message;
                }
                if (error is not null)
                {
                    failed++;
                    browser.LastError = error;
                }
                count++;
                latencies?.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
            }
            Interlocked.Add(ref total, count);
            Interlocked.Add(ref errors, failed);
            if (latencies is { Count: > 0 })
                samples.Add(latencies.ToArray());
        })));

        if (errors != 0)
            Console.Write($" [web errors: {browsers.FirstOrDefault(static b => b.LastError is not null)?.LastError}]");
        return (total, errors, recordLatencies ? samples.SelectMany(static s => s).ToArray() : []);
    }

    /// <summary>Per-HTTP-request latency over the last measured window, for the log.</summary>
    public static string Describe(WebBrowser[] browsers)
    {
        var all = browsers.SelectMany(static b => b._requestLatenciesUs).ToArray();
        Array.Sort(all);
        double P(double p) => all.Length == 0 ? 0 : all[Math.Clamp((int)Math.Ceiling(p * all.Length) - 1, 0, all.Length - 1)] / 1000.0;
        return $"web: {all.Length:N0} HTTP requests (3 per cycle) | request P50={P(0.50):F2}ms P95={P(0.95):F2}ms P99={P(0.99):F2}ms";
    }

    /// <summary>
    /// Response checks before any load: sign-in, the full cycle with a database readback, a missing CSRF token (419),
    /// another author's draft (403) and an anonymous edit (redirect to sign-in).
    /// </summary>
    public static async Task ValidateAsync(HttpClient client, string label, string connectionString)
    {
        await PostDatabaseInitializer.SeedBenchmarkDraftsAsync(connectionString, 2, "web-check");
        var browser = await SignInAsync(client, "web-check-000001", AuthorOfSeededDraft(1).Email);
        if (await browser.CycleAsync(client, record: false) is { } error)
            throw new InvalidOperationException($"{label}: {error}.");
        if (await browser.CycleAsync(client, record: false) is { } again)
            throw new InvalidOperationException($"{label}: second cycle: {again}.");

        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT title FROM posts WHERE slug = 'web-check-000001'", connection);
            var title = (string?)await command.ExecuteScalarAsync();
            Expect(title == "Web draft web-check-000001 #2", $"{label}: the saved title is '{title}'.");
        }

        var (noToken, _, _) = await browser.SendAsync(client, HttpMethod.Post, "/posts/web-check-000001", new FormUrlEncodedContent(
            [new("_method", "PUT"), new("title", "No token"), new("body", "Rejected")]));
        Expect(noToken == (HttpStatusCode)419, $"{label}: a PUT without a CSRF token returned {(int)noToken}, not 419.");

        var (denied, _, _) = await browser.SendAsync(client, HttpMethod.Get, "/posts/web-check-000002/edit", null);
        Expect(denied == HttpStatusCode.Forbidden, $"{label}: another author's draft returned {(int)denied}, not 403.");

        var anonymous = new WebBrowser("web-check-000001", "");
        var (redirected, location, _) = await anonymous.SendAsync(client, HttpMethod.Get, "/posts/web-check-000001/edit", null);
        // LaraNet keeps the intended URL in the session; ASP.NET Core's cookie authentication puts it in ?ReturnUrl=.
        var loginPath = location is null ? null
            : Uri.TryCreate(location, UriKind.Absolute, out var absoluteLogin) ? absoluteLogin.AbsolutePath : location.Split('?')[0];
        Expect(redirected == HttpStatusCode.Found && loginPath?.EndsWith("/login", StringComparison.Ordinal) == true,
            $"{label}: an anonymous edit returned {(int)redirected} {location}, not a redirect to /login.");
    }
}

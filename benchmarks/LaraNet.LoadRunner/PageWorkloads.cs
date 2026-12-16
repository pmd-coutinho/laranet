using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;
using Publishing.Data;

/// <summary>
/// M10 page benchmark for <c>--suite pages</c>: the same publishing pages rendered by Publishing.App's Blade views (cookie
/// session store) and by the Razor Pages baseline (benchmarks/RazorPages.Baseline). Every page is a GET by one
/// signed-in author (Ada, author 1). The browser cookies are taken once per scenario and replayed unchanged, so every
/// request does the same work: both hosts' cookies are stateless. The edit form with errors replays the cookies a failed
/// PUT left, which still carry the flashed errors and old input. Each response must have the expected status and the
/// exact length the page had when it was checked, which catches a missing flash, error or row cheaply.
/// </summary>
static class PageWorkloads
{
    public const string Author = "ada@laranet.dev";
    public const string EditSlug = "draft-welcome";
    private const int EncodedPosts = 100;

    // Normalized and raw HTML per host label and page, captured during validation, compared after both hosts ran.
    private static readonly ConcurrentDictionary<(string Host, string Page), (string Raw, string Normalized)> Captured = new();

    public static IEnumerable<Scenario> Scenarios()
    {
        yield return new Scenario("M10 1 (post list, 10 posts)", ScenarioKind.PageList10, HttpMethod.Get, "/posts?size=10", null, 200, CommandsPerRequest: 2);
        yield return new Scenario("M10 2 (post list, 100 posts)", ScenarioKind.PageList100, HttpMethod.Get, "/posts?size=100", null, 200, CommandsPerRequest: 2);
        yield return new Scenario("M10 3 (encoding-heavy list, 100 posts)", ScenarioKind.PageEncoded, HttpMethod.Get, "/posts?size=100", null, 200, CommandsPerRequest: 2);
        yield return new Scenario("M10 4 (edit form)", ScenarioKind.PageEdit, HttpMethod.Get, $"/posts/{EditSlug}/edit", null, 200, CommandsPerRequest: 1);
        yield return new Scenario("M10 5 (edit form, errors + old input)", ScenarioKind.PageEditErrors, HttpMethod.Get, $"/posts/{EditSlug}/edit", null, 200, CommandsPerRequest: 1);
        yield return new Scenario("M10 6 (home page)", ScenarioKind.PageHome, HttpMethod.Get, "/", null, 200, CommandsPerRequest: 0);
        yield return new Scenario("M10 7 (404 error page, missing draft)", ScenarioKind.PageError, HttpMethod.Get, "/posts/no-such-draft/edit", null, 404, CommandsPerRequest: 1);
    }

    /// <summary>Benchmark backlog (M13): the post lists, cached against uncached. A list is 1 command (the drafts) when cached.</summary>
    public static IEnumerable<Scenario> CacheScenarios()
    {
        yield return new Scenario("M13 1 (post list, 10 posts)", ScenarioKind.PageList10, HttpMethod.Get, "/posts?size=10", null, 200, CommandsPerRequest: 1, EnforceExactCommandCount: false);
        yield return new Scenario("M13 2 (post list, 100 posts)", ScenarioKind.PageList100, HttpMethod.Get, "/posts?size=100", null, 200, CommandsPerRequest: 1, EnforceExactCommandCount: false);
    }

    public static bool IsPage(ScenarioKind kind) => kind is >= ScenarioKind.PageList10 and <= ScenarioKind.PageError;

    /// <summary>A prepared GET: the cookies to replay and the response length every request must have.</summary>
    public sealed record PreparedPage(Scenario Scenario, string Cookies, int Length, (string Name, string Value)[]? Headers = null, int LengthTolerance = 0);

    /// <summary>
    /// Reseeds for the scenario (fresh seed, plus 100 newer published posts with titles full of characters that need
    /// escaping for the encoding scenario), signs in and records the page's length.
    /// </summary>
    public static async Task<PreparedPage> PrepareAsync(HttpClient client, Scenario scenario, string connectionString)
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(connectionString);
        if (scenario.Kind == ScenarioKind.PageEncoded)
            await SeedEncodedPostsAsync(connectionString);

        var cookies = await CookiesForAsync(client, scenario.Kind);
        var (status, body) = await GetAsync(client, scenario.Path, cookies);
        if ((int)status != scenario.ExpectedStatus)
            throw new InvalidOperationException($"{scenario.Name}: GET {scenario.Path} returned {(int)status}.");
        CheckContent(scenario.Kind, body);
        // The length must be stable: a second request with the same cookies renders the same page.
        var (_, again) = await GetAsync(client, scenario.Path, cookies);
        if (Encoding.UTF8.GetByteCount(again) != Encoding.UTF8.GetByteCount(body))
            throw new InvalidOperationException($"{scenario.Name}: two renders of {scenario.Path} differ in length.");
        return new PreparedPage(scenario, cookies, Encoding.UTF8.GetByteCount(body));
    }

    private static async Task<string> CookiesForAsync(HttpClient client, ScenarioKind kind)
    {
        var browser = await WebBrowser.SignInAsync(client, EditSlug, Author);
        if (kind != ScenarioKind.PageEditErrors)
            return browser.CookieHeader;

        // A PUT that fails validation (empty title) redirects back with the errors and the old input in the flash.
        var edit = $"/posts/{EditSlug}/edit";
        var (status, _, form) = await browser.SendAsync(client, HttpMethod.Get, edit, null);
        if (status != HttpStatusCode.OK)
            throw new InvalidOperationException($"GET {edit} returned {(int)status}.");
        var (posted, location, _) = await browser.SendAsync(client, HttpMethod.Post, $"/posts/{EditSlug}", new FormUrlEncodedContent(
        [
            new("_token", WebBrowser.CsrfToken(form)),
            new("_method", "PUT"),
            new("title", ""),
            new("body", OldBody)
        ]), referer: edit);
        if (posted != HttpStatusCode.Found || location is null || !location.EndsWith(edit, StringComparison.Ordinal))
            throw new InvalidOperationException($"An invalid PUT /posts/{EditSlug} returned {(int)posted} {location}, not a redirect back.");
        return browser.CookieHeader;
    }

    public const string OldBody = "Old <body> & \"quotes\" 'kept' as typed";
    private const string TitleError = "<p class=\"error\" data-field=\"title\">A title is required.</p>";

    private static void CheckContent(ScenarioKind kind, string body)
    {
        bool ok = kind switch
        {
            ScenarioKind.PageList10 => Count(body, "<li>Seeded Post ") == 10 && body.Contains("Draft Welcome", StringComparison.Ordinal),
            ScenarioKind.PageList100 => Count(body, "<li>Seeded Post ") == 100,
            ScenarioKind.PageEncoded => Count(body, "&lt;script&gt;") == EncodedPosts && !body.Contains("<script>", StringComparison.Ordinal),
            ScenarioKind.PageEdit => body.Contains("value=\"Draft Welcome\"", StringComparison.Ordinal) && !body.Contains("class=\"error\"", StringComparison.Ordinal),
            ScenarioKind.PageEditErrors => body.Contains(TitleError, StringComparison.Ordinal) && body.Contains("Old &lt;body&gt; &amp;", StringComparison.Ordinal),
            ScenarioKind.PageHome => body.Contains("Upload a file", StringComparison.Ordinal),
            ScenarioKind.PageError => body.Contains("<h1>404 | Not Found</h1>", StringComparison.Ordinal),
            _ => false
        };
        if (!ok || !body.Contains("</html>", StringComparison.Ordinal))
            throw new InvalidOperationException($"{kind}: the page does not have the expected content.");
    }

    private static int Count(string haystack, string needle)
    {
        var n = 0;
        for (var at = haystack.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = haystack.IndexOf(needle, at + needle.Length, StringComparison.Ordinal))
            n++;
        return n;
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(HttpClient client, string path, string cookies)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Cookie", cookies);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    public static async Task SeedEncodedPostsAsync(string connectionString)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using (var writer = await conn.BeginBinaryImportAsync(
            "COPY posts (slug, title, body, status, author_id, created_at_utc, published_at_utc) FROM STDIN (FORMAT BINARY)"))
        {
            // Newer than every seeded post, so they are the 100 newest.
            var at = new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);
            for (var i = 1; i <= EncodedPosts; i++)
            {
                await writer.StartRowAsync();
                await writer.WriteAsync($"encoded-{i:D3}", NpgsqlDbType.Varchar);
                await writer.WriteAsync($"<b>Q&A #{i:D3}</b>: \"Tom\" & 'Jerry' <script>alert({i})</script> <i>a<b & c>d</i>", NpgsqlDbType.Varchar);
                await writer.WriteAsync("Encoding benchmark post.", NpgsqlDbType.Text);
                await writer.WriteAsync(PostStatus.Published, NpgsqlDbType.Varchar);
                await writer.WriteAsync((i % PostDatabaseInitializer.CanonicalSeedAuthors.Count) + 1, NpgsqlDbType.Integer);
                await writer.WriteAsync(at.AddSeconds(i), NpgsqlDbType.TimestampTz);
                await writer.WriteAsync(at.AddSeconds(i), NpgsqlDbType.TimestampTz);
            }
            await writer.CompleteAsync();
        }
        await using var analyze = new NpgsqlCommand("ANALYZE posts;", conn);
        await analyze.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Response checks before any load, after the M9 browser checks: every page renders with the expected content on
    /// this host, and its HTML is kept for the cross-host comparison.
    /// </summary>
    public static async Task ValidateAsync(HttpClient client, string label, string connectionString, string? htmlDir, IEnumerable<Scenario>? only = null)
    {
        foreach (var scenario in only ?? Scenarios())
        {
            var page = await PrepareAsync(client, scenario, connectionString);
            var (_, body) = await GetAsync(client, scenario.Path, page.Cookies);
            Captured[(label, scenario.Name)] = (body, Normalize(body));
            if (htmlDir is not null)
            {
                Directory.CreateDirectory(htmlDir);
                var host = label.StartsWith("Razor", StringComparison.Ordinal) ? "razor" : "blade";
                await File.WriteAllTextAsync(Path.Combine(htmlDir, $"{host}-{scenario.Kind}.html"), body);
            }
        }
    }

    /// <summary>
    /// The DOM-level comparison: CSRF token values replaced, whitespace between tags removed, other whitespace runs
    /// collapsed and character references decoded. What remains must be identical on both hosts.
    /// </summary>
    public static string Normalize(string html)
    {
        var s = Regex.Replace(html, "name=\"_token\" value=\"[^\"]*\"", "name=\"_token\" value=\"TOKEN\"");
        s = Regex.Replace(s.Trim(), @">\s+<", "><");
        s = Regex.Replace(s, @"\s+", " ");
        return WebUtility.HtmlDecode(s);
    }

    /// <summary>Prints each page's size on both hosts and fails when the normalized pages differ.</summary>
    public static void CompareHtml(string reference, string candidate, bool strict = true)
    {
        Console.WriteLine();
        Console.WriteLine("=== PAGE HTML (normalized comparison) ===");
        Console.WriteLine();
        Console.WriteLine($"| Page | {reference} (B) | {candidate} (B) | Normalized HTML |");
        Console.WriteLine("|---|---:|---:|---|");
        var mismatches = new List<string>();
        foreach (var scenario in Scenarios().Concat(CacheScenarios()))
        {
            if (!Captured.TryGetValue((reference, scenario.Name), out var r) || !Captured.TryGetValue((candidate, scenario.Name), out var c))
                continue;
            var same = r.Normalized == c.Normalized;
            if (!same)
                mismatches.Add(scenario.Name);
            Console.WriteLine($"| {scenario.Name} | {Encoding.UTF8.GetByteCount(r.Raw):N0} | {Encoding.UTF8.GetByteCount(c.Raw):N0} | {(same ? "identical" : "DIFFERENT")} |");
        }
        // Two builds of one app (M14) may render different pages on purpose; the table reports it.
        if (mismatches.Count > 0 && strict)
            throw new InvalidOperationException("The hosts render different pages: " + string.Join(", ", mismatches) + ". Comparison invalid.");
    }

    /// <summary>Every worker GETs the page with the same cookies until the deadline. One latency per request.</summary>
    public static async Task<(long Total, long Errors, double[] LatenciesUs)> ExecuteLoadAsync(
        HttpClient client, PreparedPage page, int concurrency, TimeSpan duration, bool recordLatencies)
    {
        using var cts = new CancellationTokenSource(duration);
        long total = 0, errors = 0;
        string? lastError = null;
        var samples = new ConcurrentBag<double[]>();

        await Task.WhenAll(Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
        {
            var latencies = recordLatencies ? new List<double>(8192) : null;
            long count = 0, failed = 0;
            while (!cts.IsCancellationRequested)
            {
                var start = Stopwatch.GetTimestamp();
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, page.Scenario.Path);
                    request.Headers.Add("Cookie", page.Cookies);
                    foreach (var (name, value) in page.Headers ?? [])
                        request.Headers.Add(name, value);
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead).ConfigureAwait(false);
                    var body = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    if ((int)response.StatusCode != page.Scenario.ExpectedStatus || Math.Abs(body.Length - page.Length) > page.LengthTolerance)
                    {
                        failed++;
                        lastError = $"{(int)response.StatusCode}, {body.Length} B (expected {page.Scenario.ExpectedStatus}, {page.Length} B)";
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    lastError = ex.GetType().Name + ": " + ex.Message;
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
            Console.Write($" [page errors: {lastError}]");
        return (total, errors, recordLatencies ? samples.SelectMany(static s => s).ToArray() : []);
    }
}

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests;

/// <summary>
/// M11 differential test: the scripted requests of <c>conformance/scenarios.json</c> are sent to LaraNet's M11 test
/// app (<see cref="M11InertiaHost"/>) and compared with what the Laravel app in <c>conformance/laravel-inertia</c>
/// answered to the same requests (<c>conformance/recorded/laravel.json</c>, written by <c>conformance/run-laravel.sh</c>).
/// Status, the Inertia and Precognition headers, Location, the content type and the page JSON are compared; every
/// difference must be listed, with its reason, in <c>conformance/documented-differences.json</c>, and every listed
/// difference must still occur.
/// </summary>
[Collection(M11SharedState.Name)]
public sealed class InertiaDifferentialM11Tests(ITestOutputHelper output)
{
    private static readonly string[] ComparedHeaders =
        ["x-inertia", "x-inertia-version", "vary", "location", "x-inertia-location", "x-inertia-redirect", "precognition", "precognition-success", "content-type", "cache-control"];

    private static string Conformance(string file)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LaraNet.PoC.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return Path.Combine(directory!.FullName, "conformance", file);
    }

    private sealed record Recorded(int Status, Dictionary<string, string> Headers, string Body);

    [Fact]
    public async Task LaraNet_AnswersTheScenariosAsLaravelDoes_ExceptForTheDocumentedDifferences()
    {
        var scenarios = JsonNode.Parse(await File.ReadAllTextAsync(Conformance("scenarios.json")))!["scenarios"]!.AsArray();
        var laravel = JsonNode.Parse(await File.ReadAllTextAsync(Conformance(Path.Combine("recorded", "laravel.json"))))!;
        var laravelBase = (string)laravel["base"]!;
        var documented = JsonNode.Parse(await File.ReadAllTextAsync(Conformance("documented-differences.json")))!["differences"]!.AsArray()
            .Select(static d => new DocumentedDifference((string)d!["where"]!, (string)d["why"]!, (string?)d["laravel"], (string?)d["laranet"]))
            .ToList();

        var host = new M11InertiaHost(TestPorts.Free());
        await host.InitializeAsync();
        var differences = new List<(string Where, string Laravel, string LaraNet)>();
        try
        {
            var recordedScenarios = laravel["scenarios"]!.AsArray();
            Assert.Equal(scenarios.Count, recordedScenarios.Count);
            for (var s = 0; s < scenarios.Count; s++)
            {
                var scenario = scenarios[s]!;
                var name = (string)scenario["name"]!;
                Assert.Equal(name, (string)recordedScenarios[s]!["name"]!);
                var steps = scenario["steps"]!.AsArray();
                var recordedSteps = recordedScenarios[s]!["steps"]!.AsArray();
                Assert.Equal(steps.Count, recordedSteps.Count);
                var browser = host.NewBrowser();
                for (var i = 0; i < steps.Count; i++)
                {
                    var ours = await SendAsync(browser, host.Client.BaseAddress!, steps[i]!);
                    var theirs = recordedSteps[i]!;
                    var theirsRecorded = new Recorded(
                        (int)theirs["status"]!,
                        theirs["headers"]!.AsObject().ToDictionary(static p => p.Key, static p => (string)p.Value!),
                        (string)theirs["body"]!);
                    Compare($"{name}#{i}", Normalize(theirsRecorded, laravelBase), Normalize(ours, host.Client.BaseAddress!.ToString().TrimEnd('/')), differences);
                }
            }
        }
        finally
        {
            await host.DisposeAsync();
        }

        foreach (var (where, theirs, ours) in differences)
            output.WriteLine($"{where}: Laravel {theirs} | LaraNet {ours}{(Documented(documented, (where, theirs, ours)) is { } entry ? "  [documented: " + entry.Why + "]" : "  [UNDOCUMENTED]")}");

        var undocumented = differences.Where(d => Documented(documented, d) is null).Select(static d => $"{d.Where}: Laravel {d.Laravel} | LaraNet {d.LaraNet}").ToList();
        Assert.True(undocumented.Count == 0, "Differences from Laravel that conformance/documented-differences.json does not list:\n" + string.Join("\n", undocumented));
        var stale = documented.Where(e => !differences.Any(e.Covers)).Select(static e => e.Where).ToList();
        Assert.True(stale.Count == 0, "Documented differences that no longer occur (remove them):\n" + string.Join("\n", stale));
    }

    /// <summary>Sends a step as conformance/record-laravel.mjs does.</summary>
    private static async Task<Recorded> SendAsync(Browser browser, Uri baseAddress, JsonNode step)
    {
        var method = new HttpMethod((string)step["method"]!);
        var message = new HttpRequestMessage(method, (string)step["path"]!);
        var json = step["json"]?.ToJsonString() ?? (method == HttpMethod.Get ? null : "{}");
        if (json is not null)
            message.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await browser.SendAsync(message, m =>
        {
            m.Headers.Remove("Accept");
            if (step["inertia"]?.GetValue<bool>() == true)
            {
                m.Headers.TryAddWithoutValidation("X-Inertia", "true");
                m.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                m.Headers.TryAddWithoutValidation("Accept", "text/html, application/xhtml+xml");
                m.Headers.TryAddWithoutValidation("X-Inertia-Version", (string?)step["version"] ?? "v1");
            }
            else
            {
                m.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");
            }
            foreach (var (name, value) in step["headers"]?.AsObject() ?? [])
            {
                m.Headers.Remove(name);
                m.Headers.TryAddWithoutValidation(name, (string)value!);
            }
            if ((string?)step["referer"] is { } referer)
                m.Headers.Referrer = new Uri(baseAddress, referer);
            if (method != HttpMethod.Get && browser.Cookie("XSRF-TOKEN") is { } token)
                m.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", WebUtility.UrlDecode(token));
        });
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in ComparedHeaders)
        {
            if (response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values))
                headers[name] = string.Join(", ", values);
        }
        // As the recorder: the names of the cookies set, sorted.
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
            headers["set-cookie"] = string.Join(", ", cookies.Select(static c => c[..c.IndexOf('=')]).Order(StringComparer.Ordinal));
        return new Recorded((int)response.StatusCode, headers, browser.LastBody ?? "");
    }

    private sealed record Normalized(int Status, SortedDictionary<string, string> Headers, JsonNode? Body);

    /// <summary>
    /// What the comparison sees: the origin removed from URLs (Laravel's redirects are absolute, LaraNet's are
    /// relative; the browser resolves both to the same URL), the Vary tokens as a set, the media type without
    /// parameters, and the body as the page JSON (from the root view on a first visit), other JSON, or a marker.
    /// </summary>
    private static Normalized Normalize(Recorded recorded, string origin)
    {
        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in recorded.Headers)
        {
            headers[name] = name switch
            {
                "vary" => string.Join(", ", value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Select(static v => v.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal)),
                "content-type" => value.Split(';')[0].Trim().ToLowerInvariant(),
                "location" or "x-inertia-location" or "x-inertia-redirect" => value.StartsWith(origin, StringComparison.Ordinal) ? value[origin.Length..] : value,
                // The session cookie's name is each framework's own (laravel-session, laranet_session).
                "set-cookie" => string.Join(", ", value.Split(", ").Select(static n => n is "laravel-session" or "laranet_session" ? "<session>" : n).Order(StringComparer.Ordinal)),
                _ => value,
            };
        }
        // A body with no content is no content, whatever type it was labelled with.
        if (recorded.Body.Length == 0)
            headers.Remove("content-type");

        JsonNode? body;
        var mime = headers.GetValueOrDefault("content-type");
        if (recorded.Body.Length == 0)
            body = null;
        else if (mime == "application/json")
            body = JsonNode.Parse(recorded.Body);
        else if (mime == "text/html" && PageJson(recorded.Body) is { } page)
            body = new JsonObject { ["page"] = page };
        else if (mime == "text/html")
            body = (JsonNode)"<html page>";
        else
            body = (JsonNode)recorded.Body;
        // Redirect bodies are framework boilerplate (Symfony's meta refresh page; LaraNet sends none).
        if (recorded.Status is >= 300 and < 400)
        {
            body = null;
            headers.Remove("content-type");
        }
        return new Normalized(recorded.Status, headers, body);
    }

    private static JsonNode? PageJson(string html)
    {
        const string open = "<script data-page=\"app\" type=\"application/json\">";
        var start = html.IndexOf(open, StringComparison.Ordinal);
        if (start < 0)
            return null;
        start += open.Length;
        return JsonNode.Parse(html[start..html.IndexOf("</script>", start, StringComparison.Ordinal)]);
    }

    private static void Compare(string where, Normalized laravel, Normalized laranet, List<(string, string, string)> differences)
    {
        if (laravel.Status != laranet.Status)
            differences.Add(($"{where} status", laravel.Status.ToString(), laranet.Status.ToString()));
        foreach (var name in laravel.Headers.Keys.Union(laranet.Headers.Keys).Order(StringComparer.Ordinal))
        {
            var theirs = laravel.Headers.GetValueOrDefault(name);
            var ours = laranet.Headers.GetValueOrDefault(name);
            if (theirs != ours)
                differences.Add(($"{where} header {name}", theirs ?? "(none)", ours ?? "(none)"));
        }
        if (laravel.Body is null != laranet.Body is null)
            differences.Add(($"{where} body", laravel.Body?.ToJsonString() ?? "(no body)", laranet.Body?.ToJsonString() ?? "(no body)"));
        else if (laravel.Body is not null)
            CompareJson($"{where} body", laravel.Body, laranet.Body, differences);
    }

    /// <summary>
    /// Compares two JSON values that both exist. In an object, a key one side has and the other lacks is a
    /// difference, even when the present value is <c>null</c>: the protocol sends optional fields only when they apply
    /// (Laravel's <c>array_filter</c>), so <c>"flash": null</c> is not the same page as no <c>flash</c>. Key order is
    /// not compared: no part of the protocol reads it (the client indexes objects by key). Array order is compared:
    /// lists are values (merge and prepend lists, deferred groups, scroll pages, error messages).
    /// </summary>
    internal static void CompareJson(string path, JsonNode? laravel, JsonNode? laranet, List<(string, string, string)> differences)
    {
        if (laravel is JsonObject theirs && laranet is JsonObject ours)
        {
            foreach (var key in theirs.Select(static p => p.Key).Union(ours.Select(static p => p.Key)))
            {
                var inTheirs = theirs.ContainsKey(key);
                var inOurs = ours.ContainsKey(key);
                if (inTheirs && inOurs)
                    CompareJson($"{path}.{key}", theirs[key], ours[key], differences);
                else
                    differences.Add(($"{path}.{key}", inTheirs ? Describe(theirs[key]) : "(missing)", inOurs ? Describe(ours[key]) : "(missing)"));
            }
            return;
        }
        if (laravel is JsonArray theirArray && laranet is JsonArray ourArray && theirArray.Count == ourArray.Count)
        {
            for (var i = 0; i < theirArray.Count; i++)
                CompareJson($"{path}[{i}]", theirArray[i], ourArray[i], differences);
            return;
        }
        if (!JsonNode.DeepEquals(laravel, laranet))
            differences.Add((path, Describe(laravel), Describe(laranet)));
    }

    private static string Describe(JsonNode? node) => node?.ToJsonString() ?? "null";

    /// <summary>The documented entry that covers a difference: its exact place, or a pattern with <c>*</c> (any text).</summary>
    /// <summary>
    /// An entry of documented-differences.json. <c>Where</c> may hold <c>*</c> patterns; when <c>Laravel</c> or
    /// <c>LaraNet</c> is given, the entry covers only a difference with exactly those values, so a wildcard entry cannot
    /// hide a different wrong value (M11 verification V1-N1).
    /// </summary>
    internal sealed record DocumentedDifference(string Where, string Why, string? Laravel = null, string? LaraNet = null)
    {
        public bool Covers((string Where, string Laravel, string LaraNet) difference)
            => Matches(Where, difference.Where)
               && (Laravel is null || Laravel == difference.Laravel)
               && (LaraNet is null || LaraNet == difference.LaraNet);
    }

    private static DocumentedDifference? Documented(IEnumerable<DocumentedDifference> documented, (string Where, string Laravel, string LaraNet) difference)
        => documented.FirstOrDefault(d => d.Covers(difference));

    private static bool Matches(string pattern, string where)
        => pattern == where || pattern.Contains('*') && System.Text.RegularExpressions.Regex.IsMatch(where,
            "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal) + "$");

    // ------------------------------------------------------------------ self-tests of the comparer

    [Fact]
    public void DocumentedDifference_WithValues_CoversOnlyThoseValues()
    {
        var entry = JsonNode.Parse(File.ReadAllText(Conformance("documented-differences.json")))!["differences"]!.AsArray()
            .Select(static d => new DocumentedDifference((string)d!["where"]!, (string)d["why"]!, (string?)d["laravel"], (string?)d["laranet"]))
            .Single(static d => d.Where == "* header cache-control");
        Assert.True(entry.Covers(("render-status#2 header cache-control", "no-cache, private", "(none)")));
        // A LaraNet Cache-Control that is wrong in a new way is not hidden by the wildcard.
        Assert.False(entry.Covers(("render-status#2 header cache-control", "no-cache, private", "public, max-age=3600")));
        Assert.False(entry.Covers(("render-status#2 header cache-control", "no-store", "(none)")));
    }


    private static JsonObject RecordedPage(string scenario, int step)
    {
        var laravel = JsonNode.Parse(File.ReadAllText(Conformance(Path.Combine("recorded", "laravel.json"))))!;
        var body = (string)laravel["scenarios"]!.AsArray().Single(s => (string)s!["name"]! == scenario)!["steps"]![step]!["body"]!;
        return JsonNode.Parse(body)!.AsObject();
    }

    private static List<(string Where, string Laravel, string LaraNet)> Diff(JsonNode laravel, JsonNode laranet)
    {
        var differences = new List<(string, string, string)>();
        CompareJson("body", laravel, laranet, differences);
        return differences;
    }

    [Fact]
    public void Comparer_ReportsAFieldThatIsMissingInsteadOfNull()
    {
        // The reviewer's mutation: onceProps.*.expiresAt omitted where Laravel sends `"expiresAt": null`.
        var laravel = RecordedPage("once", 0);
        Assert.Null(laravel["onceProps"]!["plans"]!["expiresAt"]);
        Assert.True(laravel["onceProps"]!["plans"]!.AsObject().ContainsKey("expiresAt"));
        var laranet = laravel.DeepClone().AsObject();
        laranet["onceProps"]!["plans"]!.AsObject().Remove("expiresAt");

        var difference = Assert.Single(Diff(laravel, laranet));
        Assert.Equal(("body.onceProps.plans.expiresAt", "null", "(missing)"), difference);
    }

    [Fact]
    public void Comparer_ReportsAnOptionalFieldSentAsNull()
    {
        // The reviewer's mutation: `"flash": null` where Laravel sends no flash field.
        var laravel = RecordedPage("inertia-visit", 0);
        Assert.False(laravel.ContainsKey("flash"));
        var laranet = laravel.DeepClone().AsObject();
        laranet["flash"] = null;

        Assert.Equal([("body.flash", "(missing)", "null")], Diff(laravel, laranet));
        laranet.Remove("flash");
        laranet["clearHistory"] = null;
        Assert.Equal([("body.clearHistory", "(missing)", "null")], Diff(laravel, laranet));
    }

    [Fact]
    public void Comparer_IgnoresKeyOrder_ButNotArrayOrderOrValues()
    {
        var laravel = JsonNode.Parse("""{"component":"A","props":{"x":1,"y":[1,2]},"url":"/a"}""")!;
        Assert.Empty(Diff(laravel, JsonNode.Parse("""{"url":"/a","props":{"y":[1,2],"x":1},"component":"A"}""")!));
        Assert.Equal([("body.props.y[0]", "1", "2"), ("body.props.y[1]", "2", "1")],
            Diff(laravel, JsonNode.Parse("""{"component":"A","props":{"x":1,"y":[2,1]},"url":"/a"}""")!));
        Assert.Equal([("body.props.x", "1", "\"1\"")], Diff(laravel, JsonNode.Parse("""{"component":"A","props":{"x":"1","y":[1,2]},"url":"/a"}""")!));
    }
}

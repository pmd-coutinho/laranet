using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Publishing.Data;

/// <summary>
/// Benchmark backlog (M11), <c>--suite inertia</c>: the publishing app's Inertia post list (<c>/inertia/posts</c>) as
/// the Vue client requests it, signed in as Ada with the cookie session store. A first visit renders the Blade root view
/// with the page object in its script element; an Inertia visit (<c>X-Inertia</c>) returns the page object as JSON; a
/// partial reload asks for the deferred drafts only, as the client does right after the visit. The M10 Blade post list
/// of 10 runs beside them for context. The page has no reference implementation, so the suite runs the same build
/// twice (A/A); the ratio between the runs is the noise. The page carries a timestamp (stats), so its length may vary
/// by a few bytes; the length check allows 16.
/// </summary>
static class InertiaWorkloads
{
    private const string Component = "Posts/Index";

    public static IEnumerable<Scenario> Scenarios()
    {
        yield return new Scenario("M11 1 (Inertia first visit, HTML)", ScenarioKind.InertiaFirstVisit, HttpMethod.Get, "/inertia/posts", null, 200, CommandsPerRequest: 3, EnforceExactCommandCount: false);
        yield return new Scenario("M11 2 (Inertia visit, JSON)", ScenarioKind.InertiaJsonVisit, HttpMethod.Get, "/inertia/posts", null, 200, CommandsPerRequest: 3, EnforceExactCommandCount: false);
        yield return new Scenario("M11 3 (partial reload, deferred drafts)", ScenarioKind.InertiaPartialReload, HttpMethod.Get, "/inertia/posts", null, 200, CommandsPerRequest: 1, EnforceExactCommandCount: false);
        yield return new Scenario("M11 4 (Blade post list, 10 posts)", ScenarioKind.PageList10, HttpMethod.Get, "/posts?size=10", null, 200, CommandsPerRequest: 1, EnforceExactCommandCount: false);
    }

    public static bool IsInertia(ScenarioKind kind) => kind is >= ScenarioKind.InertiaFirstVisit and <= ScenarioKind.InertiaPartialReload;

    public static async Task ValidateAsync(HttpClient client, string label, string connectionString)
    {
        await WebBrowser.ValidateAsync(client, label, connectionString);
        foreach (var scenario in Scenarios())
        {
            if (IsInertia(scenario.Kind))
                await PrepareAsync(client, scenario, connectionString);
            else
                await PageWorkloads.PrepareAsync(client, scenario, connectionString);
        }
        Console.WriteLine($"  {label} passed the Inertia page checks.");
    }

    public static async Task<PageWorkloads.PreparedPage> PrepareAsync(HttpClient client, Scenario scenario, string connectionString)
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(connectionString);
        var browser = await WebBrowser.SignInAsync(client, PageWorkloads.EditSlug, PageWorkloads.Author);
        var cookies = browser.CookieHeader;

        // The first visit gives the asset version the client echoes back.
        var (status, first) = await GetAsync(client, scenario.Path, cookies, []);
        if (status != HttpStatusCode.OK || !first.Contains("data-page", StringComparison.Ordinal) || !first.Contains(Component.Replace("/", "\\/"), StringComparison.Ordinal) && !first.Contains(Component, StringComparison.Ordinal))
            throw new InvalidOperationException($"{scenario.Name}: the first visit to {scenario.Path} returned {(int)status} without the page object.");
        var json = Regex.Match(first, "data-page=\"app\" type=\"application/json\">(.*?)</script>", RegexOptions.Singleline);
        if (!json.Success)
            throw new InvalidOperationException($"{scenario.Name}: no page object in the first visit.");
        var version = System.Text.Json.Nodes.JsonNode.Parse(json.Groups[1].Value)?["version"]?.GetValue<string>();

        (string, string)[] headers = scenario.Kind switch
        {
            ScenarioKind.InertiaFirstVisit => [],
            ScenarioKind.InertiaJsonVisit => Inertia(version),
            _ => [.. Inertia(version), ("X-Inertia-Partial-Component", Component), ("X-Inertia-Partial-Data", "drafts")],
        };
        var (s2, body) = await GetAsync(client, scenario.Path, cookies, headers);
        if (s2 != HttpStatusCode.OK)
            throw new InvalidOperationException($"{scenario.Name}: GET {scenario.Path} returned {(int)s2}.");
        var ok = scenario.Kind switch
        {
            ScenarioKind.InertiaFirstVisit => body.Contains("</html>", StringComparison.Ordinal) && body.Contains("Seeded Post", StringComparison.Ordinal),
            ScenarioKind.InertiaJsonVisit => body.StartsWith("{", StringComparison.Ordinal) && body.Contains("\"published\"", StringComparison.Ordinal) && body.Contains("\"deferredProps\"", StringComparison.Ordinal),
            _ => body.StartsWith("{", StringComparison.Ordinal) && body.Contains("\"drafts\"", StringComparison.Ordinal) && body.Contains("Draft Welcome", StringComparison.Ordinal) && !body.Contains("\"published\"", StringComparison.Ordinal),
        };
        if (!ok)
            throw new InvalidOperationException($"{scenario.Name}: unexpected response: {body[..Math.Min(400, body.Length)]}");
        var (_, again) = await GetAsync(client, scenario.Path, cookies, headers);
        var length = Encoding.UTF8.GetByteCount(body);
        if (Math.Abs(Encoding.UTF8.GetByteCount(again) - length) > 16)
            throw new InvalidOperationException($"{scenario.Name}: two responses differ in length by more than 16 bytes.");
        return new PageWorkloads.PreparedPage(scenario, cookies, length, headers, LengthTolerance: 16);
    }

    private static (string, string)[] Inertia(string? version)
        => version is null ? [("X-Inertia", "true"), ("X-Requested-With", "XMLHttpRequest")] : [("X-Inertia", "true"), ("X-Requested-With", "XMLHttpRequest"), ("X-Inertia-Version", version)];

    private static async Task<(HttpStatusCode, string)> GetAsync(HttpClient client, string path, string cookies, (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Cookie", cookies);
        foreach (var (name, value) in headers)
            request.Headers.Add(name, value);
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }
}

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Maintenance;
using LaraNet.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Console;

/// <summary>M22: route:list, key:generate and down/up against Laravel's recorded commands and responses.</summary>
public sealed class ArtisanConformanceM22Tests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("laranet-m22-artisan-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static JsonNode Laravel => M22Recording.Laravel;

    // ----- route:list -----

    [Fact]
    public void Route_list_filters_sorts_and_lays_out_as_Laravel_does()
    {
        var recorded = Laravel["route_list"]!;
        var runs = recorded["runs"]!.AsArray();
        // The --json run has every column of every route: the rows Laravel listed.
        var json = runs.Single(static r => r!["parameters"]!.AsObject().ContainsKey("--json"))!;
        var rows = JsonNode.Parse((string)json["output"]!)!.AsArray().Select(static r => new RouteListRow(
            (string?)r!["domain"], (string)r["method"]!, (string)r["uri"]!, (string?)r["name"], (string)r["action"]!,
            r["middleware"]!.AsArray().Select(static m => (string)m!).ToList(), (string?)r["path"], Vendor: false)).ToList();
        // Back in definition order (routes/web.php of the recording), which --sort and --sort=definition start from.
        string[] definition = ["/", "health", "status/live", "GET|HEAD users", "POST users", "GET|HEAD users/{user}", "DELETE users/{user}",
            "reports/{year}/{month?}", "GET|HEAD photos", "POST photos", "photos/{photo}", "api/very/long/path/segment/that/keeps/going/and/going/{id}", "api/items/{item}"];
        rows = [.. rows.OrderBy(r => Array.FindIndex(definition, d => d == r.Uri || d == r.Method + " " + r.Uri))];
        Assert.DoesNotContain(rows, r => Array.FindIndex(definition, d => d == r.Uri || d == r.Method + " " + r.Uri) < 0);
        for (var i = 0; i < runs.Count; i++)
        {
            var parameters = runs[i]!["parameters"]!.AsObject();
            string? Text(string key) => parameters.TryGetPropertyValue(key, out var v) ? (string?)v : null;
            bool Flag(string key) => parameters.TryGetPropertyValue(key, out var v) && (bool)v!;
            var options = new RouteListOptions
            {
                Method = Text("--method"),
                Name = Text("--name"),
                Path = Text("--path"),
                ExceptPath = Text("--except-path"),
                Action = Text("--action"),
                Sort = Text("--sort") ?? "uri",
                Reverse = Flag("--reverse"),
                ExceptVendor = Flag("--except-vendor"),
                Json = Flag("--json"),
                RootControllerNamespace = "App\\Http\\Controllers",
            };
            // The recorder strips -v from the parameters it records: the second run is the verbose one.
            var output = ConsoleOutput.Buffered(i == 1 ? Verbosity.Verbose : Verbosity.Normal, (int)recorded["width"]!);
            Assert.Equal((int)runs[i]!["exit_code"]!, RouteListCommand.Render(output, rows, options));
            Assert.Equal((string)runs[i]!["output"]!, output.Fetch());
        }
    }

    [Fact]
    public async Task Route_list_lists_the_applications_routes()
    {
        await using var app = Builder()
            .WithRoutes(routes => routes.Map(r =>
            {
                r.Get("/", static (_, _) => ValueTask.FromResult(Response.Html("home")));
                r.Get("/users/{user}", static (_, _) => ValueTask.FromResult(Response.Html("user")));
                r.Put("/photos/{photo}", static (_, _) => ValueTask.FromResult(Response.Html("u")));
                r.Delete("/users/{user}", static (_, _) => ValueTask.FromResult(Response.Html("d")));
            }))
            .Build();
        var output = ConsoleOutput.Buffered(width: 100);
        Assert.Equal(0, await app.Artisan.CallAsync("route:list", [new("--json", true)], output));
        var listed = JsonNode.Parse(output.Fetch())!.AsArray();
        Assert.Equal(["/", "photos/{photo}", "users/{user}", "users/{user}"], listed.Select(static r => (string)r!["uri"]!));
        Assert.Equal(["GET|HEAD", "PUT", "GET|HEAD", "DELETE"], listed.Select(static r => (string)r!["method"]!));
        Assert.All(listed, static r => Assert.Equal("Closure", (string)r!["action"]!));

        output = ConsoleOutput.Buffered(width: 100);
        await app.Artisan.CallAsync("route:list", [new("--method", "delete")], output);
        Assert.Contains("DELETE", output.Fetch(), StringComparison.Ordinal);
        output = ConsoleOutput.Buffered(width: 100);
        await app.Artisan.CallAsync("route:list", [new("--path", "nothing")], output);
        Assert.Equal("\n   ERROR  Your application doesn't have any routes matching the given criteria.  \n\n", output.Fetch());
    }

    [Fact]
    public async Task Route_list_very_verbose_prints_the_detailed_listing_that_routes_aliases()
    {
        await using var app = Builder()
            .WithRoutes(routes => routes.Map(r =>
            {
                r.Get("/users/{user}", static (_, _) => ValueTask.FromResult(Response.Html("user")));
                r.Delete("/users/{user}", static (_, _) => ValueTask.FromResult(Response.Html("d")));
            }))
            .Build();
        var expected = new StringWriter();
        Assert.Equal(0, app.WriteRoutes(expected));

        var output = ConsoleOutput.Buffered(width: 100);
        Assert.Equal(0, await app.Artisan.RunAsync(["route:list", "-vv"], output));
        Assert.Equal(expected.ToString(), output.Fetch());

        // -v keeps Laravel's table, and --json keeps its JSON even at -vv.
        output = ConsoleOutput.Buffered(width: 100);
        await app.Artisan.RunAsync(["route:list", "-v"], output);
        Assert.Contains("Showing [2] routes", output.Fetch(), StringComparison.Ordinal);
        output = ConsoleOutput.Buffered(width: 100);
        await app.Artisan.RunAsync(["route:list", "-vv", "--json"], output);
        Assert.Equal(2, JsonNode.Parse(output.Fetch())!.AsArray().Count);
    }

    // ----- key:generate -----

    private ApplicationBuilder Builder(IEnvironmentStore? store = null) => Application.Configure()
        .WithBasePath(_root)
        .WithEnvironmentStore(store ?? new InMemoryEnvironmentStore([new("APP_URL", "http://localhost"), new("APP_ENV", "local")]));

    [Fact]
    public async Task Key_generate_writes_the_env_file_as_Laravel_does()
    {
        var recorded = Laravel["key_generate"]!;
        var env = Path.Combine(_root, ".env");
        await File.WriteAllTextAsync(env, "APP_NAME=Recorder\nAPP_KEY=\nAPP_DEBUG=true\n");
        await using (var app = Builder(new InMemoryEnvironmentStore()).WithEnvironmentFile().Build())
        {
            var output = ConsoleOutput.Buffered();
            Assert.Equal(0, await app.Artisan.CallAsync("key:generate", output: output));
            Assert.Equal((string)recorded["generate"]!["output"]!, output.Fetch());
            var shape = Regex.Escape((string)recorded["env_shape"]!).Replace(@"\{key}", "[A-Za-z0-9+/]{43}=", StringComparison.Ordinal);
            var written = await File.ReadAllTextAsync(env);
            Assert.Matches("^" + shape + "$", written);
            Assert.Equal(written[(written.IndexOf("APP_KEY=", StringComparison.Ordinal) + 8)..written.IndexOf("\nAPP_DEBUG", StringComparison.Ordinal)], app.Services.GetRequiredService<ConfigRepository>().Get("app.key"));

            output = ConsoleOutput.Buffered();
            await app.Artisan.CallAsync("key:generate", [new("--show", true)], output);
            Assert.Matches("^" + Regex.Escape((string)recorded["show_shape"]!).Replace(@"\{key}", "[A-Za-z0-9+/]{43}=", StringComparison.Ordinal) + "$", output.Fetch());
            Assert.True((bool)recorded["env_unchanged_by_show"]!);
            Assert.Equal(written, await File.ReadAllTextAsync(env));
        }

        await File.WriteAllTextAsync(env, "APP_NAME=Recorder\n");
        await using (var app = Builder(new InMemoryEnvironmentStore()).WithEnvironmentFile().Build())
        {
            var output = ConsoleOutput.Buffered();
            Assert.Equal((int)recorded["no_app_key_line"]!["exit_code"]!, await app.Artisan.CallAsync("key:generate", output: output));
            Assert.Equal((string)recorded["no_app_key_line"]!["output"]!, output.Fetch());
        }
    }

    // ----- down / up -----

    private TestApplication MaintenanceApp() => TestApplication.Create(Builder()
        .WithMaintenanceMode(o => o.Except.AddRange(["/health", "status/*"]))
        .WithRoutes(routes => routes.Map(r =>
        {
            r.Get("/", static (_, _) => ValueTask.FromResult(Response.Html("home")));
            r.Get("/users", static (_, _) => ValueTask.FromResult(Response.Html("index")));
            r.Get("/health", static (_, _) => ValueTask.FromResult(Response.Html("ok")));
            r.Get("/status/live", static (_, _) => ValueTask.FromResult(Response.Html("ok")));
        })));

    private static async Task<string> Artisan(TestApplication app, string command, params KeyValuePair<string, object?>[] parameters)
    {
        var output = ConsoleOutput.Buffered();
        Assert.Equal(0, await app.Application.Artisan.CallAsync(command, parameters, output));
        return output.Fetch();
    }

    private static KeyValuePair<string, object?> P(string key, object? value) => new(key, value);

    private string DownFile => Path.Combine(_root, "storage", "framework", "down");

    private static void SameFile(JsonNode expected, string path)
    {
        var actual = JsonNode.Parse(File.ReadAllText(path));
        Assert.True(JsonNode.DeepEquals(expected, actual), $"expected {expected.ToJsonString()}, got {actual!.ToJsonString()}");
    }

    // Laravel's response, with LaraNet's recorded differences: a relative Location and no HTML body on redirects.
    private static void SameResponse(JsonNode expected, TestResponse actual)
    {
        var uri = (string)expected["uri"]!;
        Assert.True((int)expected["status"]! == actual.StatusCode, $"{uri}: status {actual.StatusCode}, expected {expected["status"]}");
        Assert.Equal((string?)expected["retry_after"], actual.Header("Retry-After"));
        Assert.Equal((string?)expected["refresh"], actual.Header("Refresh"));
        if ((string?)expected["location"] is { } location)
        {
            var path = new Uri(location).AbsolutePath;
            Assert.Equal(path, actual.Location);
        }
        else
        {
            Assert.Null(actual.Location);
        }
        if ((string?)expected["body"] is { } body && actual.StatusCode != 302)
            Assert.Equal(body, actual.Content);
        if ((bool)expected["body_mentions_service_unavailable"]!)
            Assert.Contains("Service Unavailable", actual.Content, StringComparison.Ordinal);
        if (actual.StatusCode != 302)
            Assert.Equal((string)expected["content_type"]!, actual.Header("Content-Type"));
        var cookies = expected["cookies"]!.AsArray();
        var setCookie = actual.HeaderValues("Set-Cookie").Where(static c => c.StartsWith(MaintenanceModeBypassCookie.Name + "=", StringComparison.Ordinal)).ToList();
        Assert.Equal(cookies.Count, setCookie.Count);
        foreach (var cookie in setCookie)
        {
            Assert.Contains("path=/", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Down_and_up_match_Laravel_in_output_file_and_responses()
    {
        var recorded = Laravel["maintenance"]!;
        await using var app = MaintenanceApp();

        Assert.Equal((string)recorded["up_when_up"]!["output"]!, await Artisan(app, "up"));
        Assert.Equal((string)recorded["down_plain"]!["output"]!, await Artisan(app, "down"));
        SameFile(recorded["down_plain_file"]!, DownFile);
        Assert.Equal((string)recorded["down_again"]!["output"]!, await Artisan(app, "down"));
        var plain = recorded["plain_requests"]!.AsArray();
        SameResponse(plain[0]!, await app.GetAsync("/users"));
        SameResponse(plain[1]!, await app.GetAsync("/users", [new("Accept", "application/json")]));
        SameResponse(plain[2]!, await app.GetAsync("/health"));
        SameResponse(plain[3]!, await app.GetAsync("/status/live"));
        Assert.Equal((string)recorded["up"]!["output"]!, await Artisan(app, "up"));
        Assert.Equal((string)recorded["up_again"]!["output"]!, await Artisan(app, "up"));
        Assert.False(File.Exists(DownFile));

        Assert.Equal((string)recorded["down_options"]!["output"]!,
            await Artisan(app, "down", P("--secret", "let-me-in"), P("--retry", "60"), P("--refresh", "15"), P("--status", "502")));
        var optionsFile = JsonNode.Parse(File.ReadAllText(DownFile))!;
        // Laravel's recorder passed --refresh as a PHP integer; from a command line it is a string, as here.
        Assert.Equal("15", (string)optionsFile["refresh"]!);
        optionsFile["refresh"] = 15;
        Assert.True(JsonNode.DeepEquals(recorded["down_options_file"], optionsFile), optionsFile.ToJsonString());

        var requests = recorded["option_requests"]!.AsArray();
        SameResponse(requests[0]!, await app.GetAsync("/users"));
        var bypass = await app.GetAsync("/let-me-in");
        SameResponse(requests[1]!, bypass);
        var cookie = bypass.HeaderValues("Set-Cookie").Single(static c => c.StartsWith(MaintenanceModeBypassCookie.Name + "=", StringComparison.Ordinal));
        var value = Uri.UnescapeDataString(cookie[(MaintenanceModeBypassCookie.Name.Length + 1)..cookie.IndexOf(';', StringComparison.Ordinal)]);
        Assert.Contains("max-age=43200", cookie, StringComparison.OrdinalIgnoreCase);
        SameResponse(requests[2]!, await app.WithUnencryptedCookie(MaintenanceModeBypassCookie.Name, value).GetAsync("/users"));
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var forged = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{{\"expires_at\":{now + 3600},\"mac\":\"forged\"}}"));
        SameResponse(requests[3]!, await app.WithoutCookies().WithUnencryptedCookie(MaintenanceModeBypassCookie.Name, forged).GetAsync("/users"));
        var expired = MaintenanceModeBypassCookie.Create("let-me-in", app.Clock.GetUtcNow().AddHours(-13)).Value;
        SameResponse(requests[4]!, await app.WithoutCookies().WithUnencryptedCookie(MaintenanceModeBypassCookie.Name, expired).GetAsync("/users"));
        SameResponse(requests[5]!, await app.WithoutCookies().WithUnencryptedCookie(MaintenanceModeBypassCookie.Name, "not base64 json").GetAsync("/users"));
        SameResponse(requests[6]!, await app.WithoutCookies().GetAsync("/let-me-in/extra"));

        Assert.True((bool)recorded["bypass_cookie"]!["valid"]!);
        Assert.True(MaintenanceModeBypassCookie.IsValid(value, "let-me-in", app.Clock.GetUtcNow()));
        Assert.Equal((bool)recorded["bypass_cookie"]!["valid_with_other_secret"]!, MaintenanceModeBypassCookie.IsValid(value, "other", app.Clock.GetUtcNow()));

        await Artisan(app, "up");
        Assert.Equal((string)recorded["down_redirect"]!["output"]!, await Artisan(app, "down", P("--redirect", "/health")));
        SameFile(recorded["down_redirect_file"]!, DownFile);
        var redirects = recorded["redirect_requests"]!.AsArray();
        SameResponse(redirects[0]!, await app.GetAsync("/users"));
        SameResponse(redirects[1]!, await app.GetAsync("/health"));
        SameResponse(redirects[2]!, await app.GetAsync("/"));

        await Artisan(app, "up");
        var withSecret = await Artisan(app, "down", P("--with-secret", true));
        var secret = (string)JsonNode.Parse(File.ReadAllText(DownFile))!["secret"]!;
        Assert.Equal((int)recorded["down_with_secret_secret_length"]!, secret.Length);
        Assert.Equal((string)recorded["down_with_secret_output_redacted"]!, withSecret.Replace(secret, "{secret}", StringComparison.Ordinal));

        await Artisan(app, "up");
        Assert.Equal((string)recorded["down_retry_date"]!["output"]!, await Artisan(app, "down", P("--retry", "2030-01-01 00:00:00")));
        SameFile(recorded["down_retry_date_file"]!, DownFile);
        SameResponse(recorded["retry_date_request"]!, await app.GetAsync("/users"));
        await Artisan(app, "up");
    }
}

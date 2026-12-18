using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Exceptions;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.RequestLayer;

/// <summary>
/// M25: LaraNet's request-layer middleware diffed against Laravel 12's recorded answers
/// (<c>conformance/m25-laravel/recorded/laravel.json</c>). Every difference is listed here with its reason, and in
/// <c>docs/parity/middleware.md</c>; anything else that differs fails.
/// </summary>
public sealed class RequestLayerConformanceM25Tests
{
    // ---------------------------------------------------------------------------------------------------------------
    // TrimStrings and ConvertEmptyStringsToNull
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TrimStringsAndConvertEmptyStringsToNullMatchLaravelOnQueryFormAndJson()
    {
        var mismatches = new List<string>();
        foreach (var @case in M25Recording.Section("normalize")["cases"]!.AsArray())
        {
            var name = @case!["name"]!.GetValue<string>();
            var uri = @case["uri"]!.GetValue<string>();
            var method = @case["method"]!.GetValue<string>();
            var type = @case["type"]?.GetValue<string>();
            var body = @case["body"]?.GetValue<string>();
            var request = M25Http.Create(method, uri, body: body, contentType: type);
            await Normalize(request);

            // The query: Query(name) is $request->query($name); QueryValues keeps an empty value as "" (documented).
            var query = QueryHelpers.ParseQuery(new Uri("http://localhost" + uri).Query);
            foreach (var (key, raw) in query)
            {
                var expected = At(@case["query"], RequestInput.DottedBase(key));
                Compare(mismatches, $"{name} query {key}", expected, key.EndsWith("[]", StringComparison.Ordinal), request.QueryValues(key), request.Query(key), checkSingle: !key.EndsWith("[]", StringComparison.Ordinal));
            }

            if (type == "application/x-www-form-urlencoded")
            {
                var form = RequestInput.Form(request, new FormCollection(QueryHelpers.ParseQuery(body)));
                foreach (var (key, values) in form)
                {
                    var expected = At(@case["request"], RequestInput.DottedBase(key));
                    Compare(mismatches, $"{name} form {key}", expected, key.EndsWith("[]", StringComparison.Ordinal), values, null, checkSingle: false);
                }
            }

            if (type == "application/json")
            {
                var json = await request.JsonAsync(M25JsonContext.Default.JsonNode);
                if (!JsonNode.DeepEquals(PhpArrays(@case["json"]), PhpArrays(json)))
                    mismatches.Add($"{name} json: Laravel {@case["json"]?.ToJsonString()}, LaraNet {json?.ToJsonString()}");
            }
        }
        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
    }

    [Fact]
    public async Task TrimStringsExceptPatternsMatchLaravel()
    {
        foreach (var @case in M25Recording.Section("normalize")["except"]!.AsArray())
        {
            var except = @case!["except"]!.AsArray().Select(static e => e!.GetValue<string>()).ToArray();
            var request = M25Http.Create("POST", "/x", body: @case["body"]!.GetValue<string>(), contentType: "application/json");
            await M25Http.Run(new TrimStrings(except), request, static _ => Response.Text("ok"));
            var json = await request.JsonAsync(M25JsonContext.Default.JsonNode);
            Assert.True(JsonNode.DeepEquals(@case["json"], json), $"except {string.Join(",", except)}: Laravel {@case["json"]!.ToJsonString()}, LaraNet {json!.ToJsonString()}");
        }
    }

    // M25 review #9: Laravel's except list ('password', 'password_confirmation', 'current_password') names dotted keys,
    // so only the top-level keys are kept as sent: user.password is trimmed, in Laravel and here.
    [Fact]
    public async Task TrimStringsKeepsOnlyTopLevelPasswordsAsLaravelDoes()
    {
        var request = M25Http.Create("POST", "/x",
            body: """{"password":" top ","user":{"password":" nested ","name":" n "},"password_confirmation":" c "}""", contentType: "application/json");
        await M25Http.Run(new TrimStrings(), request, static _ => Response.Text("ok"));
        var json = await request.JsonAsync(M25JsonContext.Default.JsonNode);
        var expected = M25Recording.Section("nested_password");
        Assert.True(JsonNode.DeepEquals(expected, json), $"Laravel {expected.ToJsonString()}, LaraNet {json!.ToJsonString()}");
    }

    [Fact]
    public void TrimStringsTrimsExactlyTheCodePointsStrTrimDoes()
    {
        var expected = M25Recording.Section("normalize")["trimmed_code_points"]!.AsArray().Select(static c => c!.GetValue<int>()).ToArray();
        var actual = new List<int>();
        for (var cp = 0; cp <= 0x10FFFF; cp++)
        {
            if (cp is >= 0xD800 and <= 0xDFFF)
                continue;
            var c = char.ConvertFromUtf32(cp);
            if (RequestInput.StrTrim(c + "a" + c) == "a")
                actual.Add(cp);
        }
        Assert.Equal(expected, actual);
    }

    private static async Task Normalize(Request request)
        => await new TrimStrings().HandleAsync(request, r => new ConvertEmptyStringsToNull().HandleAsync(r, static _ => ValueTask.FromResult(Response.Text("ok"))));

    private static JsonNode? At(JsonNode? node, string dotted)
    {
        foreach (var segment in dotted.Split('.'))
        {
            node = node switch
            {
                JsonObject o => o[segment],
                JsonArray a when int.TryParse(segment, out var i) && i < a.Count => a[i],
                _ => null,
            };
        }
        return node;
    }

    private static void Compare(List<string> mismatches, string what, JsonNode? expected, bool list, Microsoft.Extensions.Primitives.StringValues values, string? single, bool checkSingle)
    {
        var expectedValues = list
            ? expected!.AsArray().Select(static v => v?.GetValue<string>()).ToArray()
            : [expected?.GetValue<string>()];
        // ConvertEmptyStringsToNull leaves query and form StringValues as "" (the binders treat it as Laravel's null).
        var actual = values.Select(static v => v).ToArray();
        if (!expectedValues.Select(static v => v ?? string.Empty).SequenceEqual(actual))
            mismatches.Add($"{what}: Laravel [{string.Join("|", expectedValues)}], LaraNet [{string.Join("|", actual)}]");
        if (checkSingle && single != expectedValues[0])
            mismatches.Add($"{what} Query(): Laravel {expectedValues[0] ?? "null"}, LaraNet {single ?? "null"}");
    }

    // PHP decodes a JSON object as an array, so {} and [] are both [] in the recording.
    private static JsonNode? PhpArrays(JsonNode? node) => node switch
    {
        JsonObject { Count: 0 } => new JsonArray(),
        JsonObject o => new JsonObject(o.Select(static p => KeyValuePair.Create(p.Key, PhpArrays(p.Value)))),
        JsonArray a => new JsonArray(a.Select(PhpArrays).ToArray()),
        null => null,
        _ => JsonNode.Parse(node.ToJsonString()),
    };

    // ---------------------------------------------------------------------------------------------------------------
    // TrustProxies
    // ---------------------------------------------------------------------------------------------------------------

    // Documented: with several values in X-Forwarded-Proto or -Host, LaraNet reads the rightmost (the one the trusted
    // proxy appended); Symfony the leftmost, which the client may have sent.
    private static readonly HashSet<string> ProxyDifferences =
    [
        """{"X-Forwarded-Proto":"https, http"} secure""",
        """{"X-Forwarded-Proto":"https, http"} scheme""",
        """{"X-Forwarded-Proto":"https, http"} port""",
        """{"X-Forwarded-Proto":"https, http"} scheme_and_http_host""",
        """{"X-Forwarded-Proto":"http, https"} secure""",
        """{"X-Forwarded-Proto":"http, https"} scheme""",
        """{"X-Forwarded-Proto":"http, https"} port""",
        """{"X-Forwarded-Proto":"http, https"} scheme_and_http_host""",
        """{"X-Forwarded-Host":"evil.test, app.test"} host""",
        """{"X-Forwarded-Host":"evil.test, app.test"} http_host""",
        """{"X-Forwarded-Host":"evil.test, app.test"} scheme_and_http_host""",
        // Symfony throws "Invalid Host" on the first getHost() only, then answers ''; LaraNet throws every time, so no
        // URL is ever built on an empty host.
        """{"X-Forwarded-Host":"bad host!"} http_host""",
        """{"X-Forwarded-Host":"bad host!"} scheme_and_http_host""",
    ];

    [Fact]
    public async Task TrustProxiesMatchesLaravelOnEveryForwardedHeaderCombination()
    {
        var mismatches = new List<string>();
        foreach (var @case in M25Recording.Section("trust_proxies").AsArray())
        {
            var at = @case!["at"] switch
            {
                null => null,
                JsonArray a => a.Select(static e => e!.GetValue<string>()).ToArray(),
                var s => [s.GetValue<string>()],
            };
            var headers = M25Http.Headers(@case["headers"]);
            var request = M25Http.Create("GET", "http://origin.test/path?x=1", headers, peer: @case["peer"]!.GetValue<string>());
            await M25Http.Run(new TrustProxies(at), request, static _ => Response.Text("ok"));

            var label = JsonSerializer.Serialize(headers);
            Check("ip", () => JsonValue.Create(request.Ip()));
            Check("ips", () => new JsonArray(request.Ips().Select(static i => (JsonNode)JsonValue.Create(i)!).ToArray()));
            Check("secure", () => JsonValue.Create(request.IsSecure()));
            Check("scheme", () => JsonValue.Create(request.Scheme()));
            Check("host", () => JsonValue.Create(request.Host()));
            Check("port", () => JsonValue.Create(request.Port()));
            Check("http_host", () => JsonValue.Create(request.HttpHost()));
            Check("scheme_and_http_host", () => JsonValue.Create(request.SchemeAndHttpHost()));

            void Check(string what, Func<JsonNode?> read)
            {
                var expected = @case[what]!;
                string? difference = null;
                try
                {
                    var value = read();
                    if (!expected["ok"]!.GetValue<bool>())
                        difference = $"Laravel throws {expected["message"]}, LaraNet {value?.ToJsonString()}";
                    else if (!JsonNode.DeepEquals(expected["value"], value))
                        difference = $"Laravel {expected["value"]?.ToJsonString()}, LaraNet {value?.ToJsonString()}";
                }
                catch (Exception error) when (error is not Xunit.Sdk.XunitException)
                {
                    if (expected["ok"]!.GetValue<bool>())
                        difference = $"Laravel {expected["value"]?.ToJsonString()}, LaraNet throws {error.Message}";
                }
                if (difference is not null && !ProxyDifferences.Contains($"{label} {what}"))
                    mismatches.Add($"at {string.Join(",", at ?? [])} peer {@case["peer"]} {label} {what}: {difference}");
            }
        }
        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // TrustHosts
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TrustHostsMatchesLaravelExceptThatPatternsAreAnchored()
    {
        // Documented: Symfony matches a pattern anywhere in the host ({pattern}i); LaraNet anchors it, so
        // 'example\.org' no longer trusts example.org.evil.test (host-header poisoning) or sub.example.org.
        var anchored = new HashSet<string> { "example.org.evil.test", "sub.example.org" };
        foreach (var @case in M25Recording.Section("trust_hosts").AsArray())
        {
            var at = @case!["at"] is JsonArray a ? a.Select(static e => e!.GetValue<string>()).ToArray() : null;
            var subdomains = @case["subdomains"]!.GetValue<bool>();
            var host = @case["host"]!.GetValue<string>();
            // Laravel's at([], subdomains: false) is how the recording turns the application URL's pattern off.
            var middleware = new TrustHosts(at ?? (subdomains ? null : []), subdomains, "https://example.com");
            var request = M25Http.Create("GET", $"http://{host}/");
            var result = @case["result"]!;
            Exception? error = null;
            try
            {
                await M25Http.Run(middleware, request, static _ => Response.Text("ok"));
            }
            catch (NotFoundHttpException e)
            {
                error = e;
            }

            var laravelTrusts = result["ok"]!.GetValue<bool>();
            if (anchored.Contains(host))
            {
                Assert.True(laravelTrusts);
                Assert.NotNull(error);
                continue;
            }
            Assert.True(laravelTrusts == (error is null), $"{host} (at {string.Join(",", at ?? [])}, subdomains {subdomains}): Laravel {result.ToJsonString()}");
            if (laravelTrusts)
                Assert.Equal(result["value"]!.GetValue<string>(), request.Host());
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // ValidatePostSize
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ValidatePostSizeMatchesLaravel()
    {
        var section = M25Recording.Section("post_size");
        var middleware = new ValidatePostSize(ValidatePostSize.ParsePhpSize(section["post_max_size"]!.GetValue<string>()));
        foreach (var @case in section["cases"]!.AsArray())
        {
            var length = @case!["content_length"]?.GetValue<string>();
            var request = M25Http.Create("POST", "/x", length is null ? null : [KeyValuePair.Create("Content-Length", length)]);
            var result = @case["result"]!;
            if (result["ok"]!.GetValue<bool>())
            {
                await M25Http.Run(middleware, request, static _ => Response.Text("ok"));
                continue;
            }
            var error = await Assert.ThrowsAsync<PostTooLargeException>(() => M25Http.Run(middleware, request, static _ => Response.Text("ok")));
            Assert.Equal(result["status"]!.GetValue<int>(), error.StatusCode);
            Assert.Equal(result["message"]!.GetValue<string>(), error.Message);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // SetCacheHeaders
    // ---------------------------------------------------------------------------------------------------------------

    private static readonly string[] CacheHeaderNames = ["cache-control", "etag", "last-modified", "x-keep", "content-language", "allow"];

    [Fact]
    public async Task SetCacheHeadersMatchesLaravel()
    {
        var section = M25Recording.Section("cache_headers");
        Assert.Equal(section["etag_of_hello"]!.GetValue<string>(), Convert.ToHexStringLower(System.IO.Hashing.XxHash128.Hash("hello"u8)));
        var mismatches = new List<string>();
        foreach (var @case in section["cases"]!.AsArray())
        {
            var options = @case!["options"]!.GetValue<string>();
            var method = @case["method"]!.GetValue<string>();
            var content = @case["content"]!.GetValue<string>();
            var status = @case["status"]?.GetValue<int>() ?? 200;
            var result = @case["result"]!;
            var label = $"{options} {method} {@case["request"]?.ToJsonString()} {@case["response"]?.ToJsonString()}";

            SetCacheHeaders middleware;
            try
            {
                middleware = new SetCacheHeaders(options);
            }
            catch (ArgumentException error)
            {
                if (result["ok"]!.GetValue<bool>() || !error.Message.StartsWith(result["message"]!.GetValue<string>(), StringComparison.Ordinal))
                    mismatches.Add($"{label}: LaraNet throws {error.Message}; Laravel {result.ToJsonString()}");
                continue;
            }
            if (!result["ok"]!.GetValue<bool>())
            {
                mismatches.Add($"{label}: Laravel throws {result["message"]}");
                continue;
            }

            var request = M25Http.Create(method, "/x", M25Http.Headers(@case["request"]));
            var response = await M25Http.Run(middleware, request, _ =>
            {
                var r = Response.Text(content, status);
                foreach (var (name, value) in M25Http.Headers(@case["response"]))
                    r = r.WithHeader(name, value);
                return r;
            });
            var expected = result["value"]!;
            if (expected["status"]!.GetValue<int>() != response.StatusCode)
                mismatches.Add($"{label}: status Laravel {expected["status"]}, LaraNet {response.StatusCode}");
            if (expected["content"]!.GetValue<string>() != (response.TextBody ?? string.Empty))
                mismatches.Add($"{label}: content Laravel '{expected["content"]}', LaraNet '{response.TextBody}'");
            var headers = M25Http.HeadersOf(response);
            foreach (var name in CacheHeaderNames)
            {
                var laravel = expected["headers"]![name]?.GetValue<string>();
                var mine = headers.GetValueOrDefault(name);
                // Symfony gives every response without Cache-Control "no-cache, private"; the middleware did nothing.
                if (name == "cache-control" && laravel == "no-cache, private" && mine is null && expected["headers"]!["etag"] is null)
                    continue;
                if (laravel != mine)
                    mismatches.Add($"{label}: {name} Laravel '{laravel}', LaraNet '{mine}'");
            }
        }
        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // HandleCors
    // ---------------------------------------------------------------------------------------------------------------

    // Documented difference, for safety: with a single configured origin php-cors sends it on every response,
    // whatever the request's origin (and answers a disallowed origin's preflight), without Vary: Origin. LaraNet treats
    // one origin as a list of one: only that origin gets CORS headers, always with Vary: Origin.
    private const string SingleOrigin = "single";

    [Fact]
    public async Task HandleCorsMatchesPhpCorsOnPreflightsOriginsPatternsAndCredentials()
    {
        var section = M25Recording.Section("cors");
        var mismatches = new List<string>();
        var index = 0;
        foreach (var @case in section["cases"]!.AsArray())
        {
            var configName = @case!["config"]!.GetValue<string>();
            var cors = new HandleCors(Options(section["configs"]![configName]!));
            var input = @case["request"]!;
            var request = M25Http.Create(input["method"]!.GetValue<string>(), input["uri"]!.GetValue<string>(), M25Http.Headers(input["headers"]));
            var reached = false;
            var response = await M25Http.Run(cors, request, _ =>
            {
                reached = true;
                return Response.Text("handled").WithHeader("Vary", "Accept-Encoding");
            });

            var label = $"#{index++} {configName} {input["method"]} {input["uri"]} {input["headers"]!.ToJsonString()}";
            var expected = new SortedDictionary<string, string>(M25Http.Headers(@case["headers"]), StringComparer.Ordinal);
            expected.Remove("cache-control"); // Symfony's default on every response, not CORS
            var actual = M25Http.HeadersOf(response);
            actual.Remove("content-type");
            var difference = new StringBuilder();
            if (@case["reached"]!.GetValue<bool>() != reached)
                difference.Append($" reached Laravel {@case["reached"]}, LaraNet {reached};");
            if (@case["status"]!.GetValue<int>() != response.StatusCode)
                difference.Append($" status Laravel {@case["status"]}, LaraNet {response.StatusCode};");
            foreach (var name in expected.Keys.Union(actual.Keys).Order(StringComparer.Ordinal))
            {
                if (expected.GetValueOrDefault(name) != actual.GetValueOrDefault(name))
                    difference.Append($" {name} Laravel '{expected.GetValueOrDefault(name)}', LaraNet '{actual.GetValueOrDefault(name)}';");
            }
            if (configName == SingleOrigin && HasMatchingPath(input["uri"]!.GetValue<string>()))
            {
                // Checked against the rule instead: what list_credentials (a list) does, without credentials.
                var origin = M25Http.Headers(input["headers"]).GetValueOrDefault("Origin");
                var allowed = origin == "https://app.test";
                Assert.Equal(allowed ? origin : null, actual.GetValueOrDefault("access-control-allow-origin"));
                Assert.Contains("Origin", actual.GetValueOrDefault("vary") ?? string.Empty, StringComparison.Ordinal);
                Assert.Equal(@case["reached"]!.GetValue<bool>(), reached);
                if (!allowed)
                    Assert.DoesNotContain(actual.Keys, static k => k.StartsWith("access-control-", StringComparison.Ordinal));
                continue;
            }
            if (difference.Length > 0)
                mismatches.Add(label + ":" + difference);
        }
        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
    }

    /// <summary>
    /// Laravel's routing pipeline renders an exception inside each stage, so HandleCors decorates error responses
    /// (a 500, abort(404), an unmatched route, a thrown 422, ValidatePostSize's 413) exactly as it decorates a 200. Run
    /// through a whole application with the default global stack. The single allowed origin is the documented
    /// difference: LaraNet sends it only to that origin, with Vary: Origin.
    /// </summary>
    [Fact]
    public async Task HandleCorsDecoratesErrorResponsesAsLaravelDoes()
    {
        var section = M25Recording.Section("cors_errors");
        var mismatches = new List<string>();
        foreach (var @case in section["cases"]!.AsArray())
        {
            var configName = @case!["config"]!.GetValue<string>();
            var options = Options(section["configs"]![configName]!);
            using var app = LaraNet.Core.Hosting.Application.Configure()
                .WithServices(s => s.AddSingleton(options))
                .WithMiddleware(static m => m.ValidatePostSize(ValidatePostSize.ParsePhpSize("8M")))
                .WithRoutes(static r => r.Map(static router =>
                {
                    router.Get("/api/ok", static (_, _) => ValueTask.FromResult(Response.Text("ok")));
                    router.Get("/api/boom", static (_, _) => throw new InvalidOperationException("boom"));
                    router.Get("/api/missing", static (_, _) => { ErrorHelpers.Abort(404); return default; });
                    router.Post("/api/invalid", static (_, _) => throw Invalid());
                    router.Post("/api/upload", static (_, _) => ValueTask.FromResult(Response.Text("stored")));
                }))
                .Build();
            var input = @case["request"]!;
            var headers = new Dictionary<string, string> { ["Origin"] = input["origin"]!.GetValue<string>(), ["Accept"] = "application/json" };
            if (input["content_length"] is { } length)
                headers["Content-Length"] = length.GetValue<string>();
            var response = await app.Kernel.HandleAsync(
                M25Http.Create(input["method"]!.GetValue<string>(), "http://localhost" + input["uri"]!.GetValue<string>(), headers), CancellationToken.None);
            var actual = M25Http.HeadersOf(response);
            foreach (var name in actual.Keys.Where(static k => !k.StartsWith("access-control-", StringComparison.Ordinal) && k != "vary").ToList())
                actual.Remove(name);
            var expected = new SortedDictionary<string, string>(M25Http.Headers(@case["headers"]), StringComparer.Ordinal);
            var label = $"{configName} {input["method"]} {input["uri"]} from {input["origin"]}";
            if (@case["status"]!.GetValue<int>() != response.StatusCode)
                mismatches.Add($"{label}: status Laravel {@case["status"]}, LaraNet {response.StatusCode}");
            if (configName == "credentials")
            {
                // The documented difference: the configured origin goes only to itself, with Vary: Origin.
                var allowed = input["origin"]!.GetValue<string>() == "https://spa.test";
                Assert.True(actual.ContainsKey("vary") && actual["vary"].Contains("Origin", StringComparison.Ordinal), label + ": no Vary: Origin");
                actual.Remove("vary");
                if (!allowed)
                {
                    Assert.True(actual.Count == 0, label + ": a disallowed origin got CORS headers");
                    continue;
                }
            }
            foreach (var name in expected.Keys.Union(actual.Keys).Order(StringComparer.Ordinal))
            {
                if (expected.GetValueOrDefault(name) != actual.GetValueOrDefault(name))
                    mismatches.Add($"{label}: {name} Laravel '{expected.GetValueOrDefault(name)}', LaraNet '{actual.GetValueOrDefault(name)}'");
            }
        }
        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
    }

    private static LaraNet.Core.Validation.ValidationException Invalid()
    {
        using var json = JsonDocument.Parse("{}");
        return new LaraNet.Core.Validation.ValidationException(LaraNet.Core.Validation.Validator.Make(
            LaraNet.Core.Validation.ValidationArray.FromJson(json.RootElement), new LaraNet.Core.Validation.RuleSet { ["name"] = "required" }));
    }

    private static bool HasMatchingPath(string uri)
        => new Uri(uri).AbsolutePath is var path && (path.StartsWith("/api/", StringComparison.Ordinal) || path == "/sanctum/csrf-cookie");

    internal static CorsOptions Options(JsonNode config)
    {
        var options = new CorsOptions();
        options.Paths.Clear();
        if (config["paths"] is JsonObject byHost)
        {
            foreach (var (key, value) in byHost)
            {
                if (int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    options.Paths.Add(value!.GetValue<string>());
                else
                    options.PathsByHost[key] = value!.AsArray().Select(static v => v!.GetValue<string>()).ToList();
            }
        }
        else
        {
            foreach (var path in config["paths"]!.AsArray())
                options.Paths.Add(path!.GetValue<string>());
        }
        Fill(options.AllowedMethods, config["allowed_methods"]);
        Fill(options.AllowedOrigins, config["allowed_origins"]);
        Fill(options.AllowedOriginsPatterns, config["allowed_origins_patterns"]);
        Fill(options.AllowedHeaders, config["allowed_headers"]);
        Fill(options.ExposedHeaders, config["exposed_headers"]);
        options.MaxAge = config["max_age"]?.GetValue<int>();
        options.SupportsCredentials = config["supports_credentials"]!.GetValue<bool>();
        return options;

        static void Fill(IList<string> list, JsonNode? values)
        {
            list.Clear();
            foreach (var value in values!.AsArray())
                list.Add(value!.GetValue<string>());
        }
    }
}

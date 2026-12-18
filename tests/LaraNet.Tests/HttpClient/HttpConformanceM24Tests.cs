using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using LaraNet.Core.Http.Client;
using LaraNet.Core.Pagination;
using LaraNet.Testing.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using FakeHttp = LaraNet.Testing.Fakes.Http;

namespace LaraNet.Tests.Outbound;

/// <summary>
/// M24: the HTTP client and its fake against Laravel 12 with Guzzle (recorded through <c>Http::fake</c>, nothing on the
/// network): URL patterns, stub values, merged fakes, sequences, stray requests, assertion messages, retry and throw
/// semantics, status helpers, exception messages, request bodies, queries, base URLs and headers, and pool order.
/// </summary>
public sealed class HttpConformanceM24Tests
{
    private static JsonNode Recorded => M24Recording.Section("http");

    private sealed class Client : IDisposable
    {
        public Client(IEnumerable<KeyValuePair<string, object?>>? stubs = null)
        {
            Services = new ServiceCollection().AddHttp().BuildServiceProvider();
            Http = Services.GetRequiredService<HttpFactory>();
            Fake = FakeHttp.Fake(Services, stubs);
        }

        public ServiceProvider Services { get; }

        public HttpFactory Http { get; }

        public HttpFake Fake { get; }

        public void Dispose()
        {
            Fake.Dispose();
            Services.Dispose();
        }
    }

    private static KeyValuePair<string, object?> Stub(string pattern, object? value) => new(pattern, value);

    [Fact]
    public async Task Url_patterns_match_as_laravel()
    {
        foreach (var item in Recorded["patterns"]!.AsArray())
        {
            var pattern = item!["pattern"]!.GetValue<string>();
            var url = item["url"]!.GetValue<string>();
            using var client = new Client([Stub(pattern, FakeHttp.Response("matched"))]);
            client.Fake.PreventStrayRequests();
            var label = $"{pattern} ~ {url}";
            if (item["matched"]!.GetValue<bool>())
            {
                Assert.True("matched" == (await client.Http.GetAsync(url)).Body(), label);
            }
            else
            {
                var error = await Assert.ThrowsAsync<StrayRequestException>(() => client.Http.GetAsync(url));
                Assert.True(item["message"]!.GetValue<string>() == error.Message, label + ": " + error.Message);
            }
        }
    }

    [Fact]
    public async Task Stub_values_answer_as_laravel()
    {
        var expected = Recorded["stubs"]!;
        using (var client = new Client(
        [
            Stub("int.test/*", 201),
            Stub("bignum.test/*", 1000),
            Stub("string.test/*", "plain body"),
            Stub("array.test/*", new Dictionary<string, object?> { ["a"] = 1, ["b"] = "/x" }),
            Stub("empty-array.test/*", new Dictionary<string, object?>()),
            Stub("closure.test/*", (Func<ClientRequest, object?>)(r => FakeHttp.Response("from " + r.Method, 202, [new("X-Closure", "yes")]))),
        ]))
        {
            foreach (var host in new[] { "int", "bignum", "string", "array", "empty-array", "closure" })
                Check(host, await client.Http.GetAsync($"https://{host}.test/x"), expected[host]!);
        }
        using (var client = new Client())
            Check("no_stubs", await client.Http.GetAsync("https://anything.test"), expected["no_stubs"]!);

        static void Check(string name, ClientResponse response, JsonNode expected)
        {
            Assert.True(expected["status"]!.GetValue<int>() == response.Status, name);
            Assert.True(expected["body"]!.GetValue<string>() == response.Body(), name + ": " + response.Body());
            Assert.True(expected["content_type"]!.GetValue<string>() == response.Header("Content-Type"), name);
            if (name != "no_stubs")
                Assert.True(expected["x_closure"]!.GetValue<string>() == response.Header("X-Closure"), name);
        }
    }

    [Fact]
    public async Task Fake_again_merges_stubs_and_forgets_recorded_requests()
    {
        var expected = Recorded["merged_fakes"]!;
        using var client = new Client([Stub("a.test/*", FakeHttp.Response("first"))]);
        await client.Http.GetAsync("https://a.test/1");
        var again = FakeHttp.Fake(client.Services, [Stub("a.test/*", FakeHttp.Response("second")), Stub("b.test/*", FakeHttp.Response("b"))]);
        Assert.Same(client.Fake, again);
        Assert.Equal(expected["a"]!.GetValue<string>(), (await client.Http.GetAsync("https://a.test/2")).Body());
        Assert.Equal(expected["b"]!.GetValue<string>(), (await client.Http.GetAsync("https://b.test/2")).Body());
        Assert.Equal(expected["recorded"]!.GetValue<int>(), client.Fake.Recorded().Count);
    }

    [Fact]
    public async Task Sequences_answer_as_laravel()
    {
        var expected = Recorded["sequences"]!.AsArray();
        var actual = new List<JsonObject>();
        using (var client = new Client([Stub("seq.test/*", FakeHttp.Sequence().Push("one").PushStatus(404).Push(new Dictionary<string, object?> { ["two"] = 2 }, 201))]))
        {
            for (var i = 0; i < 4; i++)
                actual.Add(await Outcome(() => client.Http.GetAsync("https://seq.test/x")));
        }
        using (var client = new Client([Stub("seq.test/*", FakeHttp.Sequence().Push("only").WhenEmpty(FakeHttp.Response("empty", 204)))]))
        {
            for (var i = 0; i < 2; i++)
                actual.Add(await Outcome(() => client.Http.GetAsync("https://seq.test/x")));
        }
        using (var client = new Client([Stub("seq.test/*", FakeHttp.Sequence().DontFailWhenEmpty())]))
            actual.Add(await Outcome(() => client.Http.GetAsync("https://seq.test/x")));
        using (var client = new Client([Stub("seq.test/*", FakeHttp.Sequence().PushFailedConnection("down"))]))
        {
            var outcome = await Outcome(() => client.Http.GetAsync("https://seq.test/x"));
            outcome["recorded"] = client.Fake.Recorded().Count;
            outcome["response_null"] = client.Fake.Recorded()[0].Response is null;
            actual.Add(outcome);
        }
        using (var client = new Client([Stub("seq.test/*", FakeHttp.FailedConnection())]))
            actual.Add(await Outcome(() => client.Http.GetAsync("https://seq.test/x?y=1")));

        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
            Assert.True(JsonNode.DeepEquals(expected[i], actual[i]), $"#{i}: expected {expected[i]!.ToJsonString()}, got {actual[i].ToJsonString()}");
    }

    private static async Task<JsonObject> Outcome(Func<Task<ClientResponse>> send)
    {
        try
        {
            var response = await send();
            return new JsonObject { ["status"] = response.Status, ["body"] = response.Body() };
        }
        catch (Exception error)
        {
            // PHP's OutOfBoundsException is .NET's InvalidOperationException here.
            var name = error is InvalidOperationException && error.GetType() == typeof(InvalidOperationException) ? "OutOfBoundsException" : error.GetType().Name;
            return new JsonObject { ["exception"] = name, ["message"] = error.Message };
        }
    }

    [Fact]
    public async Task Stray_requests_are_refused_as_laravel()
    {
        var expected = Recorded["stray"]!;
        using var client = new Client([Stub("known.test/*", "ok")]);
        client.Fake.PreventStrayRequests();
        var error = await Assert.ThrowsAsync<StrayRequestException>(() => client.Http.GetAsync("https://elsewhere.test/path?q=1"));
        Assert.Equal(expected["message"]!.GetValue<string>(), error.Message);
        Assert.Equal(expected["recorded"]!.GetValue<int>(), client.Fake.Recorded().Count);
        client.Fake.AllowStrayRequests(["https://allowed.test/*"]);
        Assert.Equal(expected["allowed_list_still_prevents"]!.GetValue<bool>(), client.Fake.PreventingStrayRequests());
    }

    [Fact]
    public async Task Assertions_fail_with_laravels_messages()
    {
        var expected = Recorded["assertions"]!.AsObject();
        var actual = new Dictionary<string, string?>();
        using (var client = new Client())
        {
            await client.Http.WithHeaders([new("X-First", "yes")]).PostAsync("https://assert.test/a", new Dictionary<string, object?> { ["name"] = "Taylor" });
            await client.Http.GetAsync("https://assert.test/b?x=1");
            var fake = client.Fake;
            Try("sent_passes", () => fake.AssertSent(r => r.Url == "https://assert.test/a" && (string?)r["name"] == "Taylor" && r.HasHeader("X-First", "yes")));
            Try("sent_fails", () => fake.AssertSent(r => r.Url == "https://nope.test"));
            Try("not_sent_passes", () => fake.AssertNotSent(r => r.Url == "https://nope.test"));
            Try("not_sent_fails", () => fake.AssertNotSent(r => r.Method == "POST"));
            Try("count_passes", () => fake.AssertSentCount(2));
            Try("count_fails", () => fake.AssertSentCount(3));
            Try("nothing_sent_fails", () => fake.AssertNothingSent());
            Try("in_order_passes", () => fake.AssertSentInOrder(["https://assert.test/a", "https://assert.test/b?x=1"]));
            Try("in_order_fails", () => fake.AssertSentInOrder(["https://assert.test/a", "https://assert.test/c"]));
            Try("in_order_count_fails", () => fake.AssertSentInOrder(["https://assert.test/a"]));
            Try("get_data_has_query", () => fake.AssertSent(r => r.Method == "GET" && (string?)r["x"] == "1"));
        }
        using (var client = new Client())
        {
            Try("nothing_sent_passes", () => client.Fake.AssertNothingSent());
            var sequence = FakeHttp.Sequence().Push("x");
            FakeHttp.Fake(client.Services, [Stub("s.test/*", sequence)]);
            Try("sequences_empty_fails", () => client.Fake.AssertSequencesAreEmpty());
            await client.Http.GetAsync("https://s.test/1");
            Try("sequences_empty_passes", () => client.Fake.AssertSequencesAreEmpty());
        }

        Assert.Equal(expected.Select(p => p.Key).Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, message) in expected)
        {
            var mine = actual[name];
            if (message is null)
            {
                Assert.True(mine is null, $"{name}: {mine}");
                continue;
            }
            // Laravel's own line; PHPUnit's "Failed asserting that ..." line follows it when Laravel wrote one.
            var text = message.GetValue<string>();
            var laravelLine = text.Contains('\n', StringComparison.Ordinal) ? text[..text.IndexOf('\n', StringComparison.Ordinal)] : text;
            Assert.True(mine is not null && mine.StartsWith(laravelLine, StringComparison.Ordinal), $"{name}: expected \"{laravelLine}\", got \"{mine}\"");
        }

        void Try(string name, Action assert)
        {
            try
            {
                assert();
                actual[name] = null;
            }
            catch (Exception error)
            {
                actual[name] = error.Message;
            }
        }
    }

    [Fact]
    public async Task Retry_and_throw_follow_laravel()
    {
        var cases = new Dictionary<string, (object[] Statuses, Func<PendingRequest, PendingRequest> Configure)>
        {
            ["no_retry_500"] = ([500], p => p),
            ["retry_3_all_500"] = ([500, 500, 500], p => p.Retry(3)),
            ["retry_3_then_200"] = ([500, 500, 200], p => p.Retry(3)),
            ["retry_3_no_throw"] = ([500, 500, 500], p => p.Retry(3, 0, null, false)),
            ["retry_when_false"] = ([500, 500, 500], p => p.Retry(3, 0, (e, r) => false)),
            ["retry_when_false_no_throw"] = ([500, 500, 500], p => p.Retry(3, 0, (e, r) => false, false)),
            ["retry_when_only_500"] = ([500, 404, 500], p => p.Retry(3, 0, (e, r) => e is RequestException { Response.Status: 500 })),
            ["retry_backoff_array"] = ([500, 500, 500], p => p.Retry([0, 0])),
            ["throw_404"] = ([404], p => p.Throw()),
            ["throw_200"] = ([200], p => p.Throw()),
            ["throw_if_false"] = ([500], p => p.ThrowIf(false)),
            ["throw_if_true"] = ([500], p => p.ThrowIf(true)),
            ["throw_if_callback"] = ([500], p => p.ThrowIf(r => r.Status == 404)),
            ["throw_unless_false"] = ([500], p => p.ThrowUnless(false)),
            ["throw_with_retry"] = ([500, 500, 200], p => p.Retry(3).Throw()),
            ["throw_with_retry_when_false"] = ([500, 200], p => p.Retry(3, 0, (e, r) => false).Throw()),
            ["redirect_not_failed"] = ([302], p => p.WithoutRedirecting().Retry(2)),
            ["retry_connection_failure"] = (["fail", "fail", 200], p => p.Retry(3)),
            ["retry_connection_failure_exhausted"] = (["fail", "fail"], p => p.Retry(2)),
            ["retry_connection_when_false"] = (["fail", 200], p => p.Retry(2, 0, (e, r) => e is not ConnectionException)),
        };
        var expected = Recorded["retries"]!.AsObject();
        Assert.Equal(expected.Select(p => p.Key).Order(StringComparer.Ordinal), cases.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, recorded) in expected)
        {
            var (statuses, configure) = cases[name];
            var sequence = FakeHttp.Sequence();
            foreach (var status in statuses)
            {
                if (status is string)
                    sequence.PushFailedConnection("down");
                else
                    sequence.Push("body " + status, (int)status);
            }
            using var client = new Client([Stub("retry.test/*", sequence)]);
            JsonObject actual;
            try
            {
                var response = await configure(client.Http.Request()).GetAsync("https://retry.test/x");
                actual = new JsonObject { ["attempts"] = client.Fake.Recorded().Count, ["status"] = response.Status, ["exception"] = null, ["message"] = null };
            }
            catch (Exception error)
            {
                actual = new JsonObject { ["attempts"] = client.Fake.Recorded().Count, ["status"] = null, ["exception"] = error.GetType().Name, ["message"] = error.Message };
            }
            Assert.True(JsonNode.DeepEquals(recorded, actual), $"{name}: expected {recorded!.ToJsonString()}, got {actual.ToJsonString()}");
        }
    }

    [Fact]
    public async Task Response_throw_helpers_follow_laravel()
    {
        using var client = new Client([Stub("t.test/*", FakeHttp.Sequence().Push("client", 404).Push("server", 503).Push("ok", 200).Push("teapot", 418))]);
        var r404 = await client.Http.GetAsync("https://t.test/1");
        var r503 = await client.Http.GetAsync("https://t.test/2");
        var r200 = await client.Http.GetAsync("https://t.test/3");
        var r418 = await client.Http.GetAsync("https://t.test/4");
        var checks = new Dictionary<string, Action>
        {
            ["throw_404"] = () => r404.Throw(),
            ["throw_200"] = () => r200.Throw(),
            ["throw_if_status_404"] = () => r404.ThrowIfStatus(404),
            ["throw_if_status_500_on_404"] = () => r404.ThrowIfStatus(500),
            ["throw_unless_status_200_on_404"] = () => r404.ThrowUnlessStatus(200),
            ["throw_unless_status_404_on_404"] = () => r404.ThrowUnlessStatus(404),
            ["throw_if_status_200_on_200"] = () => r200.ThrowIfStatus(200),
            ["throw_if_client_error_404"] = () => r404.ThrowIfClientError(),
            ["throw_if_server_error_404"] = () => r404.ThrowIfServerError(),
            ["throw_if_server_error_503"] = () => r503.ThrowIfServerError(),
            ["throw_unless_status_418_on_418"] = () => r418.ThrowUnlessStatus(418),
        };
        var expected = Recorded["response_throws"]!.AsObject();
        Assert.Equal(expected.Select(p => p.Key).Order(StringComparer.Ordinal), checks.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, message) in expected)
        {
            string? actual = null;
            try
            {
                checks[name]();
            }
            catch (RequestException error)
            {
                actual = error.Message;
            }
            Assert.True(message?.GetValue<string>() == actual, $"{name}: {actual}");
        }
    }

    [Fact]
    public async Task Status_helpers_match_laravel()
    {
        foreach (var item in Recorded["status_helpers"]!.AsArray())
        {
            var status = item!["status"]!.GetValue<int>();
            using var client = new Client([Stub("s.test/*", FakeHttp.Response(status == 204 ? "" : "x", status))]);
            var r = await client.Http.Request().WithoutRedirecting().GetAsync("https://s.test/x");
            var actual = new JsonObject
            {
                ["status"] = status, ["successful"] = r.Successful(), ["ok"] = r.Ok(), ["redirect"] = r.Redirect(), ["failed"] = r.Failed(),
                ["client_error"] = r.ClientError(), ["server_error"] = r.ServerError(), ["created"] = r.Created(), ["accepted"] = r.Accepted(),
                ["no_content"] = r.NoContent(), ["moved_permanently"] = r.MovedPermanently(), ["found"] = r.Found(), ["not_modified"] = r.NotModified(),
                ["bad_request"] = r.BadRequest(), ["unauthorized"] = r.Unauthorized(), ["payment_required"] = r.PaymentRequired(), ["forbidden"] = r.Forbidden(),
                ["not_found"] = r.NotFound(), ["request_timeout"] = r.RequestTimeout(), ["conflict"] = r.Conflict(), ["unprocessable"] = r.UnprocessableEntity(),
                ["too_many_requests"] = r.TooManyRequests(), ["unprocessable_content"] = r.UnprocessableContent(),
                ["reason"] = r.ReasonPhrase,
            };
            Assert.True(JsonNode.DeepEquals(item, actual), $"{status}: expected {item.ToJsonString()}, got {actual.ToJsonString()}");
        }
    }

    [Fact]
    public async Task Request_exception_messages_use_guzzles_summary()
    {
        foreach (var (name, item) in Recorded["exception_messages"]!.AsObject())
        {
            var body = Convert.FromBase64String(item!["body"]!.GetValue<string>());
            using var client = new Client([Stub("e.test/*", FakeHttp.Response(body, name == "truncate_at_10" ? 500 : 422))]);
            var request = client.Http.Request();
            if (name == "truncate_at_10")
                request.TruncateExceptionsAt(10);
            var response = await request.GetAsync("https://e.test/x");
            Assert.True(item["message"]!.GetValue<string>() == response.ToException()?.Message, $"{name}: {response.ToException()?.Message}");
        }
    }

    [Fact]
    public async Task Requests_are_built_as_laravel_builds_them()
    {
        var expected = Recorded["requests"]!.AsObject();
        using var client = new Client();
        var http = client.Http;
        var actual = new Dictionary<string, JsonObject>();
        void Last(string name)
        {
            var request = client.Fake.Recorded()[^1].Request;
            var contentType = request.Header("Content-Type");
            actual[name] = new JsonObject
            {
                ["method"] = request.Method,
                ["url"] = request.Url,
                ["body"] = request.Body(),
                ["content_type"] = contentType.Length > 0 ? contentType[0] : null,
                ["data"] = ClientData.ToJson(request.Data()),
            };
        }

        await http.PostAsync("https://b.test/json", new Dictionary<string, object?>
        {
            ["name"] = "Taylor", ["path"] = "/a/b", ["uni"] = "é", ["list"] = new object[] { 1, 2 },
            ["nested"] = new Dictionary<string, object?> { ["x"] = null, ["y"] = true }, ["float"] = 1.0,
        });
        Last("json");
        await http.PostAsync("https://b.test/json-empty");
        Last("json_empty");
        await http.AsForm().PostAsync("https://b.test/form", new Dictionary<string, object?>
        {
            ["name"] = "Taylor Otwell", ["tags"] = new object[] { "a", "b" }, ["nested"] = new Dictionary<string, object?> { ["k"] = "v w" },
            ["sym"] = "&=+~*", ["bool"] = true, ["null"] = null,
        });
        Last("form");
        await http.GetAsync("https://b.test/query", new Dictionary<string, object?> { ["q"] = "a b", ["list"] = new object[] { 1, 2 }, ["tilde"] = "~*" });
        Last("query");
        await http.GetAsync("https://b.test/query?old=1", new Dictionary<string, object?> { ["new"] = "2" });
        Last("query_replaces");
        await http.GetAsync("https://b.test/query?kept=1");
        Last("query_kept");
        await http.Request().WithQueryParameters(new Dictionary<string, object?> { ["page"] = 2 }).GetAsync("https://b.test/withquery?x=1");
        Last("with_query_parameters");
        await http.Request().WithQueryParameters(new Dictionary<string, object?> { ["page"] = 2 }).GetAsync("https://b.test/withquery", new Dictionary<string, object?> { ["per"] = 5 });
        Last("with_query_parameters_merged");
        await http.DeleteAsync("https://b.test/delete");
        Last("delete_without_data");
        await http.DeleteAsync("https://b.test/delete", new Dictionary<string, object?> { ["id"] = 5 });
        Last("delete_with_data");
        await http.Request().WithBody("raw <xml/>", "application/xml").PutAsync("https://b.test/raw");
        Last("with_body");
        var bases = new (string Base, string Path)[] { ("https://api.test", "users"), ("https://api.test/", "/users"), ("https://api.test/v1", "users/1"), ("https://api.test/v1/", "https://other.test/x"), ("", "https://plain.test/y") };
        for (var i = 0; i < bases.Length; i++)
        {
            await http.BaseUrl(bases[i].Base).GetAsync(bases[i].Path);
            Last("base_url_" + i.ToString(CultureInfo.InvariantCulture));
        }
        await http.Request().WithUrlParameters([new("endpoint", "https://laravel.com"), new("page", "docs"), new("version", "12.x"), new("topic", "a b/c")])
            .GetAsync("{+endpoint}/{page}/{version}/{topic}");
        Last("url_parameters");

        foreach (var (name, mine) in actual)
        {
            var theirs = expected[name]!.AsObject();
            Assert.True(theirs["method"]!.GetValue<string>() == mine["method"]!.GetValue<string>(), name);
            Assert.True(theirs["url"]!.GetValue<string>() == mine["url"]!.GetValue<string>(), $"{name}: {mine["url"]}");
            Assert.True(theirs["body"]!.GetValue<string>() == mine["body"]!.GetValue<string>(), $"{name}: {mine["body"]}");
            Assert.True(theirs["content_type"]?.GetValue<string>() == mine["content_type"]?.GetValue<string>(), $"{name}: {mine["content_type"]}");
            Assert.True(Canonical(theirs["data"]) == Canonical(mine["data"]), $"{name}: expected {Canonical(theirs["data"])}, got {Canonical(mine["data"])}");
        }

        await http.WithHeaders([new("X-A", "one")]).WithHeaders([new("X-A", "two")]).WithToken("tok").AcceptJson().GetAsync("https://b.test/headers");
        var headers = client.Fake.Recorded()[^1].Request;
        var recordedHeaders = expected["headers"]!;
        Assert.Equal(Strings(recordedHeaders["x_a"]), headers.Header("X-A"));
        Assert.Equal(Strings(recordedHeaders["authorization"]), headers.Header("Authorization"));
        Assert.Equal(Strings(recordedHeaders["accept"]), headers.Header("Accept"));
        Assert.Equal(Strings(recordedHeaders["content_type"]), headers.Header("Content-Type"));
        await http.Request().WithBasicAuth("user", "p@ss").GetAsync("https://b.test/basic");
        Assert.Equal(Strings(expected["basic"]!["authorization"]), client.Fake.Recorded()[^1].Request.Header("Authorization"));
    }

    private static string[] Strings(JsonNode? node) => node!.AsArray().Select(n => n!.GetValue<string>()).ToArray();

    // JSON with numbers compared by value (PHP's 1.0 and 1 are the same here) and objects by key order.
    private static string Canonical(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject obj => "{" + string.Join(",", obj.Select(p => p.Key + ":" + Canonical(p.Value))) + "}",
        JsonArray array => "[" + string.Join(",", array.Select(Canonical)) + "]",
        JsonValue value when value.TryGetValue<double>(out var number) => number.ToString("R", CultureInfo.InvariantCulture),
        JsonValue value when value.TryGetValue<long>(out var integer) => integer.ToString(CultureInfo.InvariantCulture),
        JsonValue value when value.TryGetValue<int>(out var small) => small.ToString(CultureInfo.InvariantCulture),
        _ => node.ToJsonString(),
    };

    [Fact]
    public async Task Pools_keep_laravels_order()
    {
        using var client = new Client([
            Stub("pool.test/slow", FakeHttp.Response("slow")),
            Stub("pool.test/fast", FakeHttp.Response("fast", 201)),
            Stub("pool.test/down", FakeHttp.FailedConnection("down")),
        ]);
        var named = await client.Http.PoolAsync(pool =>
        {
            pool.As("second").Get("https://pool.test/slow");
            pool.As("first").Get("https://pool.test/fast");
            pool.As("down").Get("https://pool.test/down");
        });
        var expected = Recorded["pool_named"]!.AsObject();
        Assert.Equal(expected.Select(p => p.Key), named.Keys);
        Assert.Equal(expected["second"]!.GetValue<string>(), named["second"].Body());
        Assert.Equal(expected["first"]!.GetValue<string>(), named["first"].Body());
        Assert.Equal(expected["down"]!.GetValue<string>(), named.Exception("down")!.GetType().Name);
        Assert.Throws<ConnectionException>(() => named["down"]);

        var indexed = await client.Http.PoolAsync(pool =>
        {
            pool.Get("https://pool.test/fast");
            pool.Get("https://pool.test/slow");
        });
        Assert.Equal(Strings(Recorded["pool_indexed"]), new[] { indexed[0].Body(), indexed[1].Body() });
    }
}

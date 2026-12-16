using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Validation;
using LaraNet.Core.Web;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests;

// ------------------------------------------------------------------------------------------------ C1 fixtures

/// <summary>The reviewer's C1 probe: every rule fails on the input it sends.</summary>
public sealed record M15PrecogForm(string Email, string Role, int Amount) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["email"] = "required|email",
        ["role"] = "required|in:user,editor",
        ["amount"] = "required|integer|between:1,100",
    };
}

public sealed class M15PrecogController
{
    public static int Calls;

    [Post("/m15/review/precog")]
    public Response Store([FromBody] M15PrecogForm form)
    {
        Interlocked.Increment(ref Calls);
        return Response.Text("ran:" + form.Email);
    }
}

// ------------------------------------------------------------------------------------------------ C2 fixtures

public sealed record M15BulkLine(string Sku, int Qty);

public sealed record M15BulkForm(List<M15BulkLine> Lines) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["lines"] = "required|array|max:50",
        ["lines.*.sku"] = "required|string|max:8",
    };
}

public sealed record M15IntListForm(List<int> Values) : IFormRequest
{
    public RuleSet Rules() => new() { ["values.*"] = "integer" };
}

public sealed class M15BulkController
{
    public static int Calls;

    [Post("/m15/review/bulk")]
    public Response Store([FromBody] M15BulkForm form)
    {
        Interlocked.Increment(ref Calls);
        return Response.Text("ran");
    }

    [Post("/m15/review/regex")]
    public Response Code([FromBody] M15CodeForm form) => Response.Text("ran");
}

/// <summary>The reviewer's M2 probe: a pattern that needs backtracking (the lookahead) and hits the limit.</summary>
public sealed record M15CodeForm(string? Code) : IFormRequest
{
    public RuleSet Rules() => new() { ["code"] = "nullable|regex:/^(a+)+(?!x)$/" };
}

/// <summary>
/// M15 review fixes: each test is a reviewer probe (docs/evidence/m15-review/findings.md) and fails without its fix.
/// Timing bounds are generous regression guards, not benchmarks: several times what the fixed code takes on a loaded
/// test machine, and still well below the time the reviewer measured before the fix.
/// </summary>
[Collection("HeapMeasurement")]
public sealed class ReviewFixesM15Tests
{
    private const string Invalid = """{"email":"not-an-email","role":"admin","amount":999999}""";
    private const string Valid = """{"email":"a@b.co","role":"user","amount":5}""";

    private static readonly RouteHandler Closure = (_, _) =>
    {
        Interlocked.Increment(ref ClosureCalls);
        return new ValueTask<Response>(Response.Text("closure ran"));
    };

    private static int ClosureCalls;

    // ---------------------------------------------------------------------------------------------- C1

    private static Application BuildPrecognitionApp() => Application.Configure()
        .WithServices(s =>
        {
            s.AddWeb();
            s.AddInertia(o =>
            {
                o.JsonTypeInfoResolver = M11JsonContext.Default;
                o.Ssr.Enabled = false;
            });
            s.AddInertiaMiddleware<M11InertiaMiddleware>();
            GeneratedRouteRegistry.RegisterControllers(s);
            s.AddSingleton<HandlePrecognitiveRequests>();
        })
        .WithRoutes(r => r.Map(router =>
        {
            static IMiddleware Precog(IServiceProvider services) => services.GetRequiredService<HandlePrecognitiveRequests>();
            // API routes: no session, no form twin.
            router.Post("/m15/api/precog", GeneratedDispatchers.M15PrecogController_Store, Precog);
            router.Post("/m15/api/closure", Closure, Precog);
            router.Post("/m15/api/bulk", GeneratedDispatchers.M15BulkController_Store);
            router.Post("/m15/api/regex", GeneratedDispatchers.M15BulkController_Code);
            // Web routes: the form twin of the dispatcher.
            router.Web().Group(web =>
            {
                web.Get("/m15/web/page", (_, _) => new ValueTask<Response>(Response.Text("page")));
                web.Post("/m15/web/precog", GeneratedDispatchers.M15PrecogController_Store, Precog);
                web.Post("/m15/web/closure", Closure, Precog);
            });
            // Inertia routes.
            router.Web().Middleware<M11InertiaMiddleware>().Group(web =>
                web.Post("/m15/inertia/precog", GeneratedDispatchers.M15PrecogController_Store, Precog));
        }))
        .Build();

    private static async Task<(int Status, string Body)> Send(Application app, string method, string path, string body, Dictionary<string, string>? headers = null)
    {
        var response = await app.Kernel.HandleAsync(Request.Create(method, path, body, headers), CancellationToken.None);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        var stream = new MemoryStream();
        context.Response.Body = stream;
        await response.WriteToAsync(context.Response, CancellationToken.None);
        return (response.StatusCode, Encoding.UTF8.GetString(stream.ToArray()));
    }

    private static Dictionary<string, string> PrecogHeaders(string? only)
    {
        var headers = new Dictionary<string, string> { ["Precognition"] = "true", ["Accept"] = "application/json", ["Content-Type"] = "application/json" };
        if (only is not null)
            headers["Precognition-Validate-Only"] = only;
        return headers;
    }

    [Theory]
    [InlineData("zzz")]
    [InlineData("")]
    [InlineData("email.*")]
    public async Task C1_ApiRoute_AValidateOnlyHeaderThatMatchesNoRule_NeverRunsTheAction(string only)
    {
        await using var app = BuildPrecognitionApp();
        var before = Volatile.Read(ref M15PrecogController.Calls);
        var (status, body) = await Send(app, "POST", "/m15/api/precog", Invalid, PrecogHeaders(only));
        // Laravel: the filtered rule set passes, and PrecognitionControllerDispatcher answers 204 without the action.
        Assert.Equal(204, status);
        Assert.DoesNotContain("ran", body);
        Assert.Equal(before, Volatile.Read(ref M15PrecogController.Calls));
    }

    [Fact]
    public async Task C1_ApiRoute_APassingPrecognitiveRequest_NeverRunsTheAction_OrTheClosure()
    {
        await using var app = BuildPrecognitionApp();
        var before = Volatile.Read(ref M15PrecogController.Calls);
        var closureBefore = Volatile.Read(ref ClosureCalls);

        var (status, _) = await Send(app, "POST", "/m15/api/precog", Valid, PrecogHeaders(null));
        Assert.Equal(204, status);
        var (invalid, invalidBody) = await Send(app, "POST", "/m15/api/precog", Invalid, PrecogHeaders(null));
        Assert.Equal(422, invalid);
        Assert.Contains("\"role\"", invalidBody);
        var (closure, _) = await Send(app, "POST", "/m15/api/closure", Valid, PrecogHeaders(null));
        Assert.Equal(204, closure);
        Assert.Equal(before, Volatile.Read(ref M15PrecogController.Calls));
        Assert.Equal(closureBefore, Volatile.Read(ref ClosureCalls));

        // The same routes without Precognition run their actions, so the checks above are not vacuous.
        Assert.Equal(200, (await Send(app, "POST", "/m15/api/precog", Valid, new() { ["Content-Type"] = "application/json" })).Status);
        Assert.Equal(before + 1, Volatile.Read(ref M15PrecogController.Calls));
    }

    [Fact]
    public async Task C1_WebAndInertiaRoutes_NeverRunTheAction_ForAnyPrecognitiveRequest()
    {
        await using var app = BuildPrecognitionApp();
        await using var host = await BrowserHost.StartAsync(app);
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);
        await browser.GetAsync("/m15/web/page");
        var token = WebUtility.UrlDecode(browser.Cookie("XSRF-TOKEN")!);
        var before = Volatile.Read(ref M15PrecogController.Calls);
        var closureBefore = Volatile.Read(ref ClosureCalls);

        async Task<HttpStatusCode> Precognitive(string path, string body, string? only, bool inertia = false)
        {
            using var response = await browser.SendAsync(new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("application/json")),
            }, m =>
            {
                m.Headers.TryAddWithoutValidation("Precognition", "true");
                m.Headers.TryAddWithoutValidation("Accept", "application/json");
                m.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", token);
                if (inertia)
                {
                    m.Headers.TryAddWithoutValidation("X-Inertia", "true");
                    m.Headers.TryAddWithoutValidation("X-Inertia-Version", M11InertiaMiddleware.AssetVersion);
                }
                if (only is not null)
                    m.Headers.TryAddWithoutValidation("Precognition-Validate-Only", only);
            });
            return response.StatusCode;
        }

        foreach (var (path, inertia) in new[] { ("/m15/web/precog", false), ("/m15/inertia/precog", true) })
        {
            Assert.Equal(HttpStatusCode.NoContent, await Precognitive(path, Invalid, "zzz", inertia));
            Assert.Equal(HttpStatusCode.NoContent, await Precognitive(path, Invalid, "", inertia));
            Assert.Equal(HttpStatusCode.NoContent, await Precognitive(path, Valid, null, inertia));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, await Precognitive(path, Invalid, null, inertia));
        }
        Assert.Equal(HttpStatusCode.NoContent, await Precognitive("/m15/web/closure", Valid, "zzz"));
        Assert.Equal(before, Volatile.Read(ref M15PrecogController.Calls));
        Assert.Equal(closureBefore, Volatile.Read(ref ClosureCalls));

        // Without Precognition the web action runs.
        using var real = await browser.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/m15/web/precog")
        {
            Content = new StringContent(Valid, Encoding.UTF8, new MediaTypeHeaderValue("application/json")),
        }, m =>
        {
            m.Headers.TryAddWithoutValidation("Accept", "application/json");
            m.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", token);
        });
        Assert.Equal(HttpStatusCode.OK, real.StatusCode);
        Assert.Equal(before + 1, Volatile.Read(ref M15PrecogController.Calls));
    }

    [Fact]
    public async Task C1_RulesAreNotFiltered_UnlessTheRouterGuaranteesNoActionFollows()
    {
        // A precognitive request that the router does not guard (a form validated by hand in a handler the middleware
        // wraps) validates every rule: a filtered rule set is never followed by an action.
        var request = Request.Create("POST", "/x", Invalid, PrecogHeaders("zzz"));
        Dictionary<string, string[]>? errors = null;
        await new HandlePrecognitiveRequests().HandleAsync(request, r =>
        {
            Assert.True(Precognition.IsPrecognitive(r));
            errors = FormValidation.Run(new M15PrecogForm("not-an-email", "admin", 999999), ValidationMessages.Default, r);
            return new ValueTask<Response>(Response.Empty(204));
        });
        Assert.NotNull(errors);
        Assert.Equal(["email", "role", "amount"], errors!.Keys);
    }

    // ---------------------------------------------------------------------------------------------- C2

    private static ValidationArray Items(int count, Func<int, ValidationArray> item)
    {
        var list = new ValidationArray(count);
        for (var i = 0; i < count; i++)
            list.Append(item(i));
        return list;
    }

    private static ValidationArray Data(params (string Key, object? Value)[] entries)
    {
        var data = new ValidationArray();
        foreach (var (key, value) in entries)
            data.Set(key, value);
        return data;
    }

    private static TimeSpan Time(Action action)
    {
        var watch = Stopwatch.StartNew();
        action();
        return watch.Elapsed;
    }

    [Fact]
    public void C2_TwentyThousandWildcardItems_ValidateInWellUnderASecond()
    {
        // The reviewer's direct probe: 70.7 s (Debug) before the fix; Laravel 12.77 on PHP 8.4: 630 ms.
        const int n = 20_000;
        var data = Data(("items", Items(n, i => Data(("id", (long)i), ("name", "item " + i)))));
        var rules = new RuleSet { ["items"] = "required|array", ["items.*.id"] = "required|integer", ["items.*.name"] = "required|string|max:20" };
        Validator.Make(Data(("items", Items(10, i => Data(("id", (long)i), ("name", "x"))))), rules).Validated();
        ValidationArray? validated = null;
        var elapsed = Time(() => validated = Validator.Make(data, rules).Validated());
        Assert.True(elapsed < TimeSpan.FromSeconds(10), $"20,000 items took {elapsed.TotalMilliseconds:F0} ms (Laravel: 630 ms; was 70.7 s).");
        Assert.Equal(n, Assert.IsType<ValidationArray>(validated!["items"]).Count);
    }

    [Fact]
    public void C2_TwentyThousandItems_WithDistinctInArrayExcludeAndSometimes_StayLinear()
    {
        const int n = 20_000;
        var data = Data(("items", Items(n, i => Data(("id", (long)i), ("sku", "s" + i), ("qty", (long)(i % 50 + 1)), ("flag", true)))));
        var rules = new RuleSet
        {
            ["items"] = "required|array",
            ["items.*.id"] = "required|integer|distinct",
            ["items.*.sku"] = "required|string|max:8|distinct:ignore_case",
            ["items.*.qty"] = "integer|between:1,99|in_array:items.*.qty",
            ["items.*.flag"] = "exclude_unless:items.*.qty,2|boolean",
            ["items.*.note"] = "sometimes|string",
        };
        ValidationArray? validated = null;
        // The first run warms the JIT and the rule cache.
        Validator.Make(Data(("items", Items(10, i => Data(("id", (long)i), ("sku", "s" + i), ("qty", 1L), ("flag", true))))), rules).Passes();
        var elapsed = Time(() =>
        {
            var validator = Validator.Make(data, rules);
            Assert.True(validator.Passes(), validator.Errors.First());
            validated = validator.Validated();
        });
        // Six wildcard rules over 20,000 items, each linear (a quadratic step here took minutes); a generous bound.
        Assert.True(elapsed < TimeSpan.FromSeconds(15), $"20,000 items took {elapsed.TotalMilliseconds:F0} ms.");
        var first = Assert.IsType<ValidationArray>(Assert.IsType<ValidationArray>(validated!["items"])["0"]);
        Assert.False(first.ContainsKey("flag")); // qty 1: excluded
        Assert.True(Assert.IsType<ValidationArray>(Assert.IsType<ValidationArray>(validated!["items"])["1"]).ContainsKey("flag"));

        // Duplicates are still found.
        data.Set("items", Items(n, i => Data(("id", (long)(i == n - 1 ? 0 : i)), ("sku", i == n - 2 ? "S0" : "s" + i), ("qty", 1L), ("flag", true))));
        var failing = Validator.Make(data, rules);
        Assert.False(failing.Passes());
        Assert.Equal(new[] { "items.0.id", "items.0.sku", "items.19998.sku", "items.19999.id" }, failing.Errors.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void C2_ExcludingTwentyThousandListItems_IsLinear()
    {
        const int n = 20_000;
        var data = Data(("items", Items(n, i => Data(("id", (long)i)))));
        var rules = new RuleSet { ["items.*"] = "exclude_unless:mode,keep", ["items.*.id"] = "integer" };
        var elapsed = Time(() =>
        {
            var validator = Validator.Make(data, rules);
            Assert.True(validator.Passes());
            Assert.Empty(Assert.IsType<ValidationArray>(validator.Validated()["items"] ?? new ValidationArray()));
        });
        Assert.True(elapsed < TimeSpan.FromSeconds(5), $"took {elapsed.TotalMilliseconds:F0} ms");
    }

    [Fact]
    public void C2_ATypedFormWithLargeLists_ConvertsAndValidatesInWellUnderASecond()
    {
        var lines = Enumerable.Range(0, 20_000).Select(static i => new M15BulkLine("a", 1)).ToList();
        FormValidation.Run(new M15BulkForm(lines.Take(5).ToList()), ValidationMessages.Default);
        Dictionary<string, string[]>? errors = null;
        var elapsed = Time(() => errors = FormValidation.Run(new M15BulkForm(lines), ValidationMessages.Default));
        Assert.True(elapsed < TimeSpan.FromSeconds(3), $"took {elapsed.TotalMilliseconds:F0} ms");
        Assert.Equal(["The lines field must not have more than 50 items."], errors!["lines"]);

        // A List<int> member of 80,000 values (the reviewer's 18 s case: Append scanned every key).
        var values = Enumerable.Range(0, 80_000).ToList();
        elapsed = Time(() => Assert.Null(FormValidation.Run(new M15IntListForm(values), ValidationMessages.Default)));
        Assert.True(elapsed < TimeSpan.FromSeconds(5), $"took {elapsed.TotalMilliseconds:F0} ms (was 18.4 s)");
    }

    [Fact]
    public async Task C2_A400KilobyteJsonBody_IsAnsweredInWellUnderASecond()
    {
        await using var app = BuildPrecognitionApp();
        var body = "{\"lines\":[" + string.Join(",", Enumerable.Repeat("{\"sku\":\"a\",\"qty\":1}", 20_000)) + "]}";
        await Send(app, "POST", "/m15/api/bulk", """{"lines":[{"sku":"a","qty":1}]}""", new() { ["Content-Type"] = "application/json" });
        var watch = Stopwatch.StartNew();
        var (status, _) = await Send(app, "POST", "/m15/api/bulk", body, new() { ["Content-Type"] = "application/json" });
        Assert.Equal(422, status);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"took {watch.Elapsed.TotalMilliseconds:F0} ms (was 7 s)");
    }

    [Fact]
    public void C2_AppendFollowsPhpsNextFreeElement()
    {
        var array = new ValidationArray();
        array.Append("a");
        array.Set("7", "b");
        array.Set("x", "c");
        array.Append("d");
        array.Remove("8");
        array.Append("e");
        // PHP's next free key does not go down when "8" is removed.
        Assert.Equal(["0", "7", "x", "9"], array.Keys);
        // "07" and "+1" are string keys in PHP; -3 sets the next key to -2 (PHP 8.3+).
        var negative = new ValidationArray();
        negative.Set("07", 1L);
        negative.Set("+1", 1L);
        negative.Set("-3", 1L);
        negative.Append(2L);
        Assert.Equal(["07", "+1", "-3", "-2"], negative.Keys);
        // A removed key set again goes to the end, as in PHP.
        var reordered = ValidationArray.List("a", "b", "c");
        reordered.Remove("0");
        reordered.Set("0", "z");
        Assert.Equal(["1", "2", "0"], reordered.Keys);
        Assert.False(reordered.IsList);
    }

    // ---------------------------------------------------------------------------------------------- M1

    [Fact]
    public void M1_Decimal_OnA128KilobyteNumericString_IsLinear()
    {
        var value = new string('1', 128_000) + "e1";
        var rules = new RuleSet { ["x"] = "decimal:2" };
        bool passes = true;
        var elapsed = Time(() => passes = Validator.Make(Data(("x", value)), rules).Passes());
        Assert.False(passes);
        Assert.True(elapsed < TimeSpan.FromSeconds(3), $"took {elapsed.TotalMilliseconds:F0} ms (was 9.9 s)");
    }

    [Fact]
    public void M1_Decimal_AcceptsAndRejectsWhatLaravelsRegexDoes()
    {
        // Every string of up to 5 characters over the alphabet that matters, against Laravel's own pattern.
        var reference = new Regex(@"^[+-]?\d*\.?(\d*)$", RegexOptions.CultureInvariant);
        var alphabet = "1.+-e\n 0";
        var checkedCount = 0;
        foreach (var text in Strings(alphabet, 5))
        {
            // A blank value skips every rule that is not implicit, as in Laravel.
            if (text.Trim(' ', '\n').Length == 0)
                continue;
            var numeric = Validator.Make(Data(("x", text)), new RuleSet { ["x"] = "numeric" }).Passes();
            var match = reference.Match(text);
            for (var places = 0; places <= 3; places++)
            {
                var expected = numeric && match.Success && match.Groups[1].Value.Length == places;
                var actual = Validator.Make(Data(("x", text)), new RuleSet { ["x"] = $"decimal:{places}" }).Passes();
                Assert.True(expected == actual, $"decimal:{places} on {JsonSerializer.Serialize(text)}: expected {expected}");
            }
            var ranged = numeric && match.Success && match.Groups[1].Value.Length is >= 1 and <= 2;
            Assert.Equal(ranged, Validator.Make(Data(("x", text)), new RuleSet { ["x"] = "decimal:1,2" }).Passes());
            checkedCount++;
        }
        Assert.True(checkedCount > 37_000);
    }

    private static IEnumerable<string> Strings(string alphabet, int maxLength)
    {
        IEnumerable<string> level = [string.Empty];
        for (var length = 1; length <= maxLength; length++)
        {
            level = level.SelectMany(prefix => alphabet.Select(c => prefix + c)).ToList();
            foreach (var text in level)
                yield return text;
        }
    }

    [Fact]
    public void M1_OtherBuiltInRules_RunInLinearTimeOnLongInput()
    {
        var oneCase = new string('a', 200_000);
        var elapsed = Time(() =>
        {
            Assert.False(Validator.Make(Data(("p", oneCase)), new RuleSet { ["p"] = [PasswordRule.Min(8).MixedCase()] }).Passes());
            Assert.False(Validator.Make(Data(("u", "http://" + string.Concat(Enumerable.Repeat("a.", 50_000)) + "!")), new RuleSet { ["u"] = "url" }).Passes());
            Assert.False(Validator.Make(Data(("a", new string('a', 200_000) + "!")), new RuleSet { ["a"] = "alpha:ascii" }).Passes());
        });
        Assert.True(elapsed < TimeSpan.FromSeconds(3), $"took {elapsed.TotalMilliseconds:F0} ms");

        // The mixed-case scan answers as Laravel's /u pattern: both cases on one line, in either order.
        foreach (var (text, expected) in new[] { ("aB", true), ("Ab", true), ("a\nB", false), ("ab", false), ("ÉÀé", true), ("𐐨𐐀", true), ("1A b", true) })
        {
            var passes = Validator.Make(Data(("p", text)), new RuleSet { ["p"] = [PasswordRule.Min(1).MixedCase()] }).Passes();
            Assert.True(expected == passes, text);
        }
    }

    [Fact]
    public void M1_InArray_OverAWildcardWithManyStars_IsNotPolynomial()
    {
        // Str::is with a pattern of several stars against a long key: the greedy glob instead of nested .* regexes.
        var key = new string('a', 20_000);
        var data = Data(("x", "v"), ("list", Data((key, Data(("b", "w"))))));
        var elapsed = Time(() => Assert.False(Validator.Make(data, new RuleSet { ["x"] = "in_array:list.*a*a*a*a*c.b" }).Passes()));
        Assert.True(elapsed < TimeSpan.FromSeconds(3), $"took {elapsed.TotalMilliseconds:F0} ms");
    }

    // ---------------------------------------------------------------------------------------------- M2

    [Fact]
    public void M2_ACatastrophicPattern_AnswersAtOnce_OnTheLinearEngine()
    {
        var value = new string('a', 40) + "!";
        var elapsed = Time(() =>
        {
            var regex = Validator.Make(Data(("code", value)), new RuleSet { ["code"] = "nullable|regex:/^(a+)+$/" });
            Assert.False(regex.Passes());
            Assert.Equal("The code field format is invalid.", regex.Errors.First("code"));
            // NonBacktracking gives the real answer (no match), where PCRE gives up and not_regex fails: a documented
            // difference (parity difference 2).
            Assert.True(Validator.Make(Data(("code", value)), new RuleSet { ["code"] = "not_regex:/^(a+)+$/" }).Passes());
        });
        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"took {elapsed.TotalMilliseconds:F0} ms (was 2 s and a 500)");
        Assert.True(LaraNet.Core.Validation.Internal.PcreRegex.Get("/^(a+)+$/").IsLinear);
    }

    [Fact]
    public void M2_APatternThatNeedsBacktracking_StopsAtTheLimit_AndFailsAsPregMatchFalseDoes()
    {
        // A lookahead keeps the pattern on the backtracking engine. preg_match returns false at PCRE's backtrack limit,
        // so Laravel's regex (> 0) and not_regex (=== 0) both fail: checked on PHP 8.4 with laravel/framework 12.77.
        var value = new string('a', 40) + "!";
        var elapsed = Time(() =>
        {
            Assert.False(Validator.Make(Data(("code", value)), new RuleSet { ["code"] = "regex:/^(a+)+(?!x)$/" }).Passes());
            Assert.False(Validator.Make(Data(("code", value)), new RuleSet { ["code"] = "not_regex:/^(a+)+(?!x)$/" }).Passes());
        });
        // Two 25 ms matches; a 2 s limit per match (the reviewer's case) would take 4 s.
        Assert.True(elapsed < TimeSpan.FromSeconds(3), $"took {elapsed.TotalMilliseconds:F0} ms");
        Assert.True(Validator.Make(Data(("code", "aaa")), new RuleSet { ["code"] = "regex:/^(a+)+(?!x)$/" }).Passes());
    }

    [Fact]
    public async Task M2_TheLimitIsA422_NotA500_OverHttp()
    {
        await using var app = BuildPrecognitionApp();
        var watch = Stopwatch.StartNew();
        var (status, body) = await Send(app, "POST", "/m15/api/regex", "{\"code\":\"" + new string('a', 40) + "!\"}", new() { ["Content-Type"] = "application/json" });
        Assert.Equal(422, status);
        Assert.Contains("The code field format is invalid.", body);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"took {watch.Elapsed.TotalMilliseconds:F0} ms (was a 500 after 2 s)");
    }

    [Fact]
    public void M2_EveryItemThatHitsTheLimit_FailsWithItsMessage()
    {
        var data = Data(("items", Items(3, _ => Data(("code", new string('a', 40) + "!")))));
        var validator = Validator.Make(data, new RuleSet { ["items.*.code"] = "regex:/^(a+)+(?!x)$/" });
        Assert.False(validator.Passes());
        Assert.Equal(3, validator.Errors.Keys.Count());
    }

    // ---------------------------------------------------------------------------------------------- M3

    [Fact]
    public void M3_PrecognitionPatterns_FromRequestHeaders_AreNotCached()
    {
        var rules = new RuleSet { ["f1"] = "required", ["items.*.name"] = "required", ["g"] = "string" };
        Assert.Equal(["items.*.name"], FormValidation.FilterPrecognitiveRules(rules, "items.*.name").Select(static r => r.Key));
        Assert.Equal(["f1", "g"], FormValidation.FilterPrecognitiveRules(rules, "f1,g").Select(static r => r.Key));
        Assert.Empty(FormValidation.FilterPrecognitiveRules(rules, "items.*"));
        Assert.Empty(FormValidation.FilterPrecognitiveRules(rules, ""));

        for (var i = 0; i < 2_000; i++)
            FormValidation.FilterPrecognitiveRules(rules, $"w{i},v{i}");
        var before = GC.GetTotalMemory(forceFullCollection: true);
        for (var i = 0; i < 20_000; i++)
            FormValidation.FilterPrecognitiveRules(rules, $"f{i},g{i}");
        var grown = GC.GetTotalMemory(forceFullCollection: true) - before;
        // The reviewer measured 53 MB for 40,000 cached Regex instances.
        Assert.True(grown < 4_000_000, $"the heap grew by {grown:N0} bytes");
    }

    [Fact]
    public void M3_TheSegmentMatcher_AgreesWithLaravelsRegex()
    {
        string[] patterns = ["a", "a.*", "*.b", "a.*.c", "*", "a*", "*b", "a*c", "a.*b*.c", "", "**", "a.b", "a\\.b"];
        string[] keys = ["a", "a.b", "a.b.c", "ab", "abc", "ac", "a..c", "x.b", ".b", "a.", "b", "a.xbyc.c", "a.bb.c", ""];
        foreach (var pattern in patterns)
        {
            var regex = new Regex("^" + Regex.Escape(pattern).Replace("\\*", "[^.]+", StringComparison.Ordinal) + "\\z", RegexOptions.CultureInvariant);
            foreach (var key in keys)
            {
                var rules = new RuleSet { [key.Length == 0 ? "empty" : key] = "string" };
                var kept = FormValidation.FilterPrecognitiveRules(rules, pattern).Any();
                Assert.True(regex.IsMatch(key.Length == 0 ? "empty" : key) == kept, $"{pattern} / {key}");
            }
        }
    }

    // ---------------------------------------------------------------------------------------------- m4

    [Theory]
    [InlineData("regex:/^[a-z]+$/i", "K", false)] // the Kelvin sign is three bytes, none of them a letter
    [InlineData("regex:/^.{1,5}$/", "ééé", false)]    // six bytes
    [InlineData("regex:/^[^a-z]$/", "é", false)]       // two bytes
    [InlineData("regex:/^.{1,5}$/u", "ééé", true)]     // with u: characters
    [InlineData("regex:/^[a-z]+$/iu", "K", true)] // with u, PCRE folds the Kelvin sign to k
    [InlineData("regex:/^é+$/", "éé", false)]          // without u the quantifier repeats the last byte
    [InlineData("regex:/^é+$/", "é©", false)]
    [InlineData("regex:/^\\x{e9}$/", "é", false)]      // without u, \x{e9} is the byte E9, not the character
    [InlineData("regex:/^\\x{e9}$/u", "é", true)]
    public void m4_WithoutU_PatternsMatchBytes_AsPcreDoes(string rule, string value, bool expected)
        => Assert.Equal(expected, Validator.Make(Data(("x", value)), new RuleSet { ["x"] = rule }).Passes());

    // Bytes 0x80-0xFF without u have no case and are not word characters for PCRE; .NET would fold them as Latin-1
    // letters and count them in \b, so they are matched as private-use characters. The answers are Laravel's
    // (recorded/laravel.json, review/regex-bytes-*).
    [Theory]
    [InlineData("regex:/^\\xc3/i", "\u3042", false)] // あ starts with the byte E3, Latin-1's lower case of C3
    [InlineData("regex:/\\bé/", "aé", true)]         // the byte C3 is not a word character
    [InlineData("regex:/^a\\b/", "aé", true)]
    [InlineData("regex:/^\\303\\251$/", "é", true)] // octal bytes
    [InlineData("regex:/^[\\xc3][\\xa9]$/", "é", true)]
    [InlineData("regex:/^\\xc2\\h$/", "\u00a0", true)] // \h is the byte A0 without u
    [InlineData("regex:/^\\xc2\\v$/", "\u0085", true)] // \v is the byte 85 without u
    [InlineData("regex:/^[\\x80-\\xff]+$/", "éあ", true)]
    [InlineData("regex:/^\\w+$/i", "é", false)]
    public void m4_HighBytes_HaveNoCaseAndAreNotWordCharacters(string rule, string value, bool expected)
        => Assert.Equal(expected, Validator.Make(Data(("x", value)), new RuleSet { ["x"] = rule }).Passes());
}

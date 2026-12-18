using System.Collections.Immutable;
using System.Globalization;
using LaraNet.Core.Auth;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using LaraNet.Generators;
using DefaultHttpContext = Microsoft.AspNetCore.Http.DefaultHttpContext;
using QueryString = Microsoft.AspNetCore.Http.QueryString;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests;

// ---- M6.2: [FromQuery] binds the query string into a class or record. The M61 document types (user, binder,
// ---- authentication middleware, form) are reused for the ordering tests.

public enum M62Color { Red, DarkBlue }

// Every supported kind, a renamed key, a non-nullable int, and constructor defaults kept for a missing key.
public sealed record M62AllKinds(
    string? Text,
    bool? Flag,
    int? Count,
    long? Big,
    decimal? Price,
    double? Ratio,
    Guid? Id,
    DateOnly? Day,
    DateTimeOffset? At,
    M62Color? Color,
    int Plain,
    [FromQuery(Name = "page_size")] int? PageSize,
    int Page = 1,
    string Sort = "new",
    M62Color Shade = M62Color.DarkBlue)
{
    public string Describe() => string.Join("|",
        Text ?? "-",
        Flag?.ToString() ?? "-",
        Count?.ToString(CultureInfo.InvariantCulture) ?? "-",
        Big?.ToString(CultureInfo.InvariantCulture) ?? "-",
        Price?.ToString(CultureInfo.InvariantCulture) ?? "-",
        Ratio?.ToString("R", CultureInfo.InvariantCulture) ?? "-",
        Id?.ToString() ?? "-",
        Day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-",
        At?.ToString("O", CultureInfo.InvariantCulture) ?? "-",
        Color?.ToString() ?? "-",
        Plain.ToString(CultureInfo.InvariantCulture),
        PageSize?.ToString(CultureInfo.InvariantCulture) ?? "-",
        Page.ToString(CultureInfo.InvariantCulture),
        Sort,
        Shade.ToString());
}

// Settable properties: an initializer is kept when the key is missing. Get-only properties are not bound.
public sealed class M62Settable
{
    public string? Q { get; set; }
    public int Page { get; set; } = 1;

    [FromQuery(InvalidMessage = "Pick a real page size.")]
    public int? Size { get; init; }

    public string Computed => "computed";
}

// Validate() runs after binding, even when binding failed, and the binding error wins for its key.
public sealed record M62Range(int? Min, int? Max) : IFormRequest
{
    public static int Validated;

    public Dictionary<string, string[]>? Validate()
    {
        Interlocked.Increment(ref Validated);
        Dictionary<string, string[]>? errors = null;
        if (Min is < 0)
            (errors ??= new())["min"] = ["The min may not be negative."];
        if (Max is null)
            (errors ??= new())["max"] = ["The max field is required."];
        return errors;
    }
}

public sealed record M62Paging(int? Page);

public sealed record M62Alloc(int? Page, string? Q, M62Color? Color);

public sealed class M62QueryController
{
    private static readonly Response Ok = Response.Text("OK").Freeze();

    [Get("/m62/kinds")]
    public Response Kinds([FromQuery] M62AllKinds query) => Response.Text(query.Describe());

    [Get("/m62/settable")]
    public Response Settable([FromQuery] M62Settable query)
        => Response.Text($"{query.Q ?? "-"}|{query.Page}|{query.Size?.ToString(CultureInfo.InvariantCulture) ?? "-"}|{query.Computed}");

    [Get("/m62/range")]
    public Response Range([FromQuery] M62Range query) => Response.Text($"{query.Min}..{query.Max}");

    // Body, then query, then the route model, with the user hoisted: 401, body 415/400/422, query 422, 404, action.
    [Put("/m62/docs/{doc:int}")]
    [Middleware<M61Authenticate>]
    public Response Update([FromBody] M61Form form, [FromQuery] M62Paging query, M61Doc doc, [CurrentUser] M61User user)
        => Response.Text($"{user.Id} updated {doc.Id} page {query.Page}: {form.Title}");

    [Get("/m62/alloc")]
    public Response Alloc([FromQuery] M62Alloc query) => query.Page == 2 ? Ok : Response.Text("unexpected");
}

public sealed class QueryBindingM62Tests(ITestOutputHelper output)
{
    private static Application BuildApp() => Application.Configure()
        .WithServices(s =>
        {
            GeneratedRouteRegistry.RegisterControllers(s);
            s.AddSingleton<M61Docs>();
        })
        // M25: these tests pin the binder itself; TrimStrings and ConvertEmptyStringsToNull (on by default) are tested in M25's.
        .WithMiddleware(m => m.Remove<LaraNet.Core.Http.Middleware.TrimStrings>().Remove<LaraNet.Core.Http.Middleware.ConvertEmptyStringsToNull>())
        .WithRoutes(r => r.Map(router =>
        {
            router.Get("/m62/kinds", GeneratedDispatchers.M62QueryController_Kinds);
            router.Get("/m62/settable", GeneratedDispatchers.M62QueryController_Settable);
            router.Get("/m62/range", GeneratedDispatchers.M62QueryController_Range);
            router.Put("/m62/docs/{doc:int}", GeneratedDispatchers.M62QueryController_Update);
            router.Get("/m62/alloc", GeneratedDispatchers.M62QueryController_Alloc);
        }))
        .Build();

    [Fact]
    public async Task RouteListingShowsQueryObjects()
    {
        await using var app = BuildApp();
        var routes = app.DescribeRoutes();

        var range = Assert.Single(routes, r => r.Template == "/m62/range");
        var query = Assert.Single(range.Parameters);
        Assert.Equal("query", query.Source);
        Assert.True(query.IsFormRequest);
        var settable = Assert.Single(Assert.Single(routes, r => r.Template == "/m62/settable").Parameters);
        Assert.Equal("query", settable.Source);
        Assert.False(settable.IsFormRequest);

        var text = new StringWriter();
        Assert.Equal(0, app.WriteRoutes(text));
        Assert.Contains("query, IFormRequest", text.ToString());
    }

    /// <summary>A request with a real query string, so repeated and empty keys behave as they do over HTTP.</summary>
    private static Request Http(string method, string path, string query, string? body = null, string? user = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);
        if (user is not null)
            context.Request.Headers["X-User"] = user;
        if (body is not null)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(body);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
            context.Request.ContentType = "application/json";
        }
        return new Request(context.Request);
    }

    private static async Task<(int Status, string Body)> Send(Application app, Request request)
    {
        var response = await app.Kernel.HandleAsync(request, CancellationToken.None);
        var context = new DefaultHttpContext();
        var stream = new MemoryStream();
        context.Response.Body = stream;
        await response.WriteToAsync(context.Response, CancellationToken.None);
        return (response.StatusCode, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
    }

    private static Task<(int Status, string Body)> Get(Application app, string path, string query)
        => Send(app, Http("GET", path, query));

    [Fact]
    public async Task EveryKindParsesWithTheInvariantCulture()
    {
        await using var app = BuildApp();
        var previous = CultureInfo.CurrentCulture;
        // A comma decimal separator must not change parsing.
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            var (status, body) = await Get(app, "/m62/kinds",
                "?text=hello%20world&flag=TRUE&count=-42&big=9000000000&price=12.50&ratio=1.5e3" +
                "&id=6f9619ff-8b86-d011-b42d-00cf4fc964ff&day=2026-12-14&at=2026-12-14T10:30:00%2B01:00" +
                "&color=darkblue&plain=7&page_size=50&page=3&sort=old&shade=RED");

            Assert.Equal(200, status);
            Assert.Equal(
                "hello world|True|-42|9000000000|12.50|1500|6f9619ff-8b86-d011-b42d-00cf4fc964ff|2026-12-14|" +
                "2026-12-14T10:30:00.0000000+01:00|DarkBlue|7|50|3|old|Red",
                body);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public async Task MissingKeysKeepDefaultsAndConstructorDefaults()
    {
        await using var app = BuildApp();

        var expected = (200, "-|-|-|-|-|-|-|-|-|-|0|-|1|new|DarkBlue");
        Assert.Equal(expected, await Get(app, "/m62/kinds", ""));
        // A key that matches no member is ignored. Keys are case-insensitive, as in ASP.NET Core's query collection.
        Assert.Equal((200, "-|-|5|-|-|-|-|-|-|-|0|-|1|new|DarkBlue"), await Get(app, "/m62/kinds", "?COUNT=5&unknown=x"));
        // The renamed member reads only its own key.
        Assert.Equal(expected, await Get(app, "/m62/kinds", "?pageSize=50"));
        // A date and time without an offset is UTC; Z is accepted.
        Assert.Equal((200, "-|-|-|-|-|-|-|-|2026-12-14T10:30:00.0000000+00:00|-|0|-|1|new|DarkBlue"),
            await Get(app, "/m62/kinds", "?at=2026-12-14T10:30:00Z"));
    }

    [Fact]
    public async Task AnEmptyValueIsAValueNotAMissingKey()
    {
        await using var app = BuildApp();

        // A string member receives "" (its constructor default "new" does not apply); Validate() would decide.
        Assert.Equal((200, "|-|-|-|-|-|-|-|-|-|0|-|1||DarkBlue"), await Get(app, "/m62/kinds", "?text=&sort="));
        Assert.Equal((200, "|1|-|computed"), await Get(app, "/m62/settable", "?q="));
        // Every other kind fails to parse it, with the member's message, even where a default exists.
        Assert.Equal(
            (422, """{"errors":{"plain":["The plain field must be a whole number."],"page":["The page field must be a whole number."],"shade":["The shade field must be one of: red, darkBlue."]}}"""),
            await Get(app, "/m62/kinds", "?plain=&page=&shade="));
        Assert.Equal((422, """{"errors":{"size":["Pick a real page size."]}}"""), await Get(app, "/m62/settable", "?size="));
        // In a test request built from a dictionary too.
        var request = Request.Create("GET", "/m62/settable", query: new Dictionary<string, string> { ["page"] = "" });
        Assert.Equal((422, """{"errors":{"page":["The page field must be a whole number."]}}"""), await Send(app, request));
    }

    [Fact]
    public async Task NumbersAcceptALeadingMinusButNotAPlus()
    {
        await using var app = BuildApp();

        Assert.Equal((200, "-|-|-5|-9000000000|-1.25|-0.5|-|-|-|-|0|-|1|new|DarkBlue"),
            await Get(app, "/m62/kinds", "?count=-5&big=-9000000000&price=-1.25&ratio=-5e-1"));
        // An exponent keeps its own sign rules.
        Assert.Equal((200, "-|-|-|-|-|1000|-|-|-|-|0|-|1|new|DarkBlue"), await Get(app, "/m62/kinds", "?ratio=1e%2B3"));
    }

    [Theory]
    [InlineData("flag=", "flag", "The flag field must be true or false.")]
    [InlineData("count=", "count", "The count field must be a whole number.")]
    [InlineData("count=%2B5", "count", "The count field must be a whole number.")]
    [InlineData("big=%2B5", "big", "The big field must be a whole number.")]
    [InlineData("price=%2B1.5", "price", "The price field must be a number.")]
    [InlineData("ratio=%2B1.5", "ratio", "The ratio field must be a number.")]
    [InlineData("count=--5", "count", "The count field must be a whole number.")]
    [InlineData("count=5-", "count", "The count field must be a whole number.")]
    [InlineData("id=", "id", "The id field must be a GUID.")]
    [InlineData("day=", "day", "The day field must be a date (yyyy-MM-dd).")]
    [InlineData("at=", "at", "The at field must be a date and time (yyyy-MM-ddTHH:mm:ssZ).")]
    [InlineData("color=", "color", "The color field must be one of: red, darkBlue.")]
    [InlineData("page_size=", "page_size", "The page_size field must be a whole number.")]
    [InlineData("flag=yes", "flag", "The flag field must be true or false.")]
    [InlineData("flag=1", "flag", "The flag field must be true or false.")]
    [InlineData("count=abc", "count", "The count field must be a whole number.")]
    [InlineData("count=1.5", "count", "The count field must be a whole number.")]
    [InlineData("count=%201", "count", "The count field must be a whole number.")]
    [InlineData("count=1%2C000", "count", "The count field must be a whole number.")]
    [InlineData("count=2147483648", "count", "The count field must be a whole number.")]
    [InlineData("big=9223372036854775808", "big", "The big field must be a whole number.")]
    [InlineData("price=1e3", "price", "The price field must be a number.")]
    [InlineData("price=12%2C5", "price", "The price field must be a number.")]
    [InlineData("ratio=NaN", "ratio", "The ratio field must be a number.")]
    [InlineData("ratio=Infinity", "ratio", "The ratio field must be a number.")]
    [InlineData("id=not-a-guid", "id", "The id field must be a GUID.")]
    [InlineData("day=14%2F12%2F2026", "day", "The day field must be a date (yyyy-MM-dd).")]
    [InlineData("day=2026-02-30", "day", "The day field must be a date (yyyy-MM-dd).")]
    [InlineData("at=tomorrow", "at", "The at field must be a date and time (yyyy-MM-ddTHH:mm:ssZ).")]
    [InlineData("color=green", "color", "The color field must be one of: red, darkBlue.")]
    [InlineData("color=1", "color", "The color field must be one of: red, darkBlue.")]
    [InlineData("color=Red%2CDarkBlue", "color", "The color field must be one of: red, darkBlue.")]
    [InlineData("plain=x", "plain", "The plain field must be a whole number.")]
    [InlineData("page_size=x", "page_size", "The page_size field must be a whole number.")]
    public async Task AValueThatDoesNotParseIsA422WithTheDefaultMessage(string query, string key, string message)
    {
        await using var app = BuildApp();

        Assert.Equal((422, $$$"""{"errors":{"{{{key}}}":["{{{message}}}"]}}"""), await Get(app, "/m62/kinds", "?" + query));
    }

    [Fact]
    public async Task EveryBindingErrorIsReportedInMemberOrder()
    {
        await using var app = BuildApp();

        Assert.Equal(
            (422, """{"errors":{"flag":["The flag field must be true or false."],"count":["The count field must be a whole number."]}}"""),
            await Get(app, "/m62/kinds", "?count=x&flag=x"));
    }

    [Fact]
    public async Task ARepeatedKeyIsA422AndAMemberMessageReplacesTheDefault()
    {
        await using var app = BuildApp();

        Assert.Equal((422, """{"errors":{"count":["The count field may only be given once."]}}"""),
            await Get(app, "/m62/kinds", "?count=1&count=2"));
        // Repeated, even when every value is empty.
        Assert.Equal((422, """{"errors":{"text":["The text field may only be given once."]}}"""),
            await Get(app, "/m62/kinds", "?text=&text="));

        // [FromQuery(InvalidMessage = ...)] replaces both messages of its member.
        Assert.Equal((422, """{"errors":{"size":["Pick a real page size."]}}"""), await Get(app, "/m62/settable", "?size=big"));
        Assert.Equal((422, """{"errors":{"size":["Pick a real page size."]}}"""), await Get(app, "/m62/settable", "?size=1&size=2"));
    }

    [Fact]
    public async Task SettablePropertiesKeepTheirInitializerWhenTheKeyIsMissing()
    {
        await using var app = BuildApp();

        Assert.Equal((200, "-|1|-|computed"), await Get(app, "/m62/settable", ""));
        Assert.Equal((200, "find|4|25|computed"), await Get(app, "/m62/settable", "?q=find&page=4&size=25&computed=x"));
        Assert.Equal((422, """{"errors":{"page":["The page field must be a whole number."]}}"""), await Get(app, "/m62/settable", "?page=x"));
    }

    [Fact]
    public async Task ValidateRunsAfterBindingAndBindingErrorsAreMerged()
    {
        await using var app = BuildApp();
        var before = Volatile.Read(ref M62Range.Validated);

        Assert.Equal((200, "1..5"), await Get(app, "/m62/range", "?min=1&max=5"));
        Assert.Equal((422, """{"errors":{"max":["The max field is required."]}}"""), await Get(app, "/m62/range", "?min=1"));

        // Validate() still runs when max did not parse: max is null there, as if missing. Its keys come first,
        // and the binding error replaces its message for max.
        Assert.Equal(
            (422, """{"errors":{"min":["The min may not be negative."],"max":["The max field must be a whole number."]}}"""),
            await Get(app, "/m62/range", "?min=-1&max=abc"));
        // A binding error on a key Validate() does not report is added after its keys.
        Assert.Equal(
            (422, """{"errors":{"max":["The max field is required."],"min":["The min field must be a whole number."]}}"""),
            await Get(app, "/m62/range", "?min=x"));

        Assert.Equal(before + 4, Volatile.Read(ref M62Range.Validated));
    }

    [Fact]
    public async Task QueryErrorsFollowTheUserAndTheBodyAndPrecedeTheRouteModel()
    {
        await using var app = BuildApp();
        var docs = app.Services.GetRequiredService<M61Docs>();
        var lookups = docs.Lookups;

        (string? User, string Path, string Query, string? Body, int Status, string Expected)[] cases =
        [
            // 401 first: the user is hoisted, so neither the body nor the query is read.
            ("bad", "/m62/docs/1", "?page=x", "{", 401, """{"error":"Bad token."}"""),
            (null, "/m62/docs/1", "?page=x", "{", 401, """{"error":"Authentication required."}"""),
            // The body is declared before the query: its 400 and 422 win over the query's 422.
            ("7", "/m62/docs/1", "?page=x", "{", 400, """{"error":"Invalid JSON request payload."}"""),
            ("7", "/m62/docs/1", "?page=x", """{"title":""}""", 422, """{"errors":{"title":["The title field is required."]}}"""),
            // The query is declared before the route model: its 422 wins over the 404, and the model is not loaded.
            ("7", "/m62/docs/99", "?page=x", """{"title":"t"}""", 422, """{"errors":{"page":["The page field must be a whole number."]}}"""),
            ("7", "/m62/docs/99", "?page=2", """{"title":"t"}""", 404, "Not Found"),
            ("7", "/m62/docs/1", "?page=2", """{"title":"t"}""", 200, "7 updated 1 page 2: t"),
        ];

        foreach (var c in cases)
        {
            var (status, body) = await Send(app, Http("PUT", c.Path, c.Query, c.Body, c.User));
            Assert.True(c.Status == status, $"{c.User} {c.Path}{c.Query} {c.Body}: expected {c.Status}, got {status} {body}");
            Assert.Equal(c.Expected, body);
        }

        // Only the 404 and the 200 looked the document up.
        Assert.Equal(lookups + 2, docs.Lookups);
    }

    [Fact]
    public async Task TestRequestsCreatedWithAQueryDictionaryBindToo()
    {
        await using var app = BuildApp();

        var request = Request.Create("GET", "/m62/settable", query: new Dictionary<string, string> { ["q"] = "x", ["page"] = "2" });
        Assert.Equal((200, "x|2|-|computed"), await Send(app, request));
    }

#if DEBUG
    [Fact(Skip = "Debug builds allocate async state machines even for synchronous completion.")]
#else
    [Fact]
#endif
    public void BindingAllocatesOnlyTheQueryObject()
    {
        var app = Application.Configure()
            .WithServices(s => s.AddSingleton<M62QueryController>())
            .WithRoutes(r => r.Map(router => router.Get("/m62/alloc", GeneratedDispatchers.M62QueryController_Alloc)))
            .Build();

        // Request.Create's test dictionary path. QueryBindingReviewM62Tests measures the production path (Raw.Query).
        var request = Request.Create("GET", "/m62/alloc",
            query: new Dictionary<string, string> { ["page"] = "2", ["q"] = "term", ["color"] = "red" });
        var scope = Measure(() => app.Services.CreateScope().Dispose());
        var dispatch = Measure(() =>
        {
            var result = app.Kernel.HandleAsync(request, default);
            if (!result.IsCompletedSuccessfully || result.Result.TextBody != "OK")
                throw new InvalidOperationException("Expected a synchronous cached response.");
        });
        output.WriteLine($"Scope {scope} B, dispatch with [FromQuery] {dispatch} B");

        // M62Alloc: the object header (16 B) and three fields (int?, string?, M62Color?), nothing per member.
        Assert.True(dispatch <= scope + 48, $"dispatch {dispatch} B, scope {scope} B");
    }

    private static long Measure(Action action)
    {
        const int count = 64;
        for (var i = 0; i < count; i++) action();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < count; i++) action();
        return (GC.GetAllocatedBytesForCurrentThread() - before) / count;
    }

    // ---- Generator: the emitted code and the diagnostics.

    private const string Prelude = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using LaraNet.Core.Auth;
        using LaraNet.Core.Http;
        using LaraNet.Core.Routing;
        public sealed class User { public int Id { get; set; } }
        public enum Status { Open, Closed }
        public sealed record ListQuery(string? Status, int? Limit);
        """;

    [Fact]
    public void GeneratedBindingReadsEachKeyOnceAndValidatesAfterTheConstructor()
    {
        var (diagnostics, source) = RunGenerator("""
            public class BaseQuery
            {
                public bool? Archived { get; set; }
            }
            public sealed class SearchQuery : BaseQuery, IFormRequest
            {
                public SearchQuery(string term, [FromQuery(Name = "per_page", InvalidMessage = "Bad size.")] int perPage = 20) { Term = term; PerPage = perPage; }
                public string Term { get; }
                public int PerPage { get; }
                public Status? Status { get; init; }
                public string? @class { get; set; }
                public int Ignored => 1;
                public Dictionary<string, string[]>? Validate() => null;
            }
            public sealed class SearchController
            {
                [Get("/search")]
                public Response Search([FromQuery] SearchQuery query) => Response.Text("ok");

                [Get("/list")]
                [Get("/list/all")]
                public Response List([FromQuery] ListQuery query) => Response.Text("ok");
            }
            """);

        Assert.Empty(diagnostics);
        Assert.Contains("""string? p0m0 = default;""", source);
        Assert.Contains("""if (global::LaraNet.Core.Localization.LocalizedValidation.TryGetQuery(request, "term", "The term field may only be given once.", ref p0Errors, out var p0v0))""", source);
        Assert.Contains("""int p0m1 = 20;""", source);
        Assert.Contains("""if (global::LaraNet.Core.Http.QueryBinding.TryParseInt32(p0v1, out var p0t1)) p0m1 = p0t1;""", source);
        Assert.Contains("""else global::LaraNet.Core.Http.QueryBinding.AddError(ref p0Errors, "per_page", "Bad size.");""", source);
        Assert.Contains("""if (string.Equals(p0v2, "Open", global::System.StringComparison.OrdinalIgnoreCase)) p0m2 = global::Status.Open;""", source);
        Assert.Contains("""else global::LaraNet.Core.Http.QueryBinding.AddError(ref p0Errors, "status", global::LaraNet.Core.Localization.LocalizedValidation.Message(request, "The status field must be one of: open, closed.", "enum", "validation.binding.enum", "status", "values", "open, closed"));""", source);
        // Constructor arguments, then init properties; settable properties are assigned after, only when present.
        Assert.Contains("""var p0 = new global::SearchQuery(p0m0!, p0m1) { Status = p0m2 };""", source);
        Assert.Contains("""p0.@class = p0v3;""", source);
        Assert.Contains("""if (global::LaraNet.Core.Http.QueryBinding.TryParseBoolean(p0v4, out var p0t4)) p0.Archived = p0t4;""", source);
        Assert.DoesNotContain("Ignored", source);
        // SearchQuery has a required string, so Validate() and the required check share one response.
        Assert.Contains("""var p0Missing = global::LaraNet.Core.Localization.LocalizedValidation.ValidateAndMerge(p0, request, p0Errors);""", source);
        // Without IFormRequest the binding errors alone decide. One action with two routes has one dispatcher (no LN008).
        Assert.Contains("""if (p0Errors is not null) return new ValueTask<Response>(global::LaraNet.Core.Http.QueryBinding.Failed(p0Errors));""", source);
        Assert.Contains("""var p0 = new global::ListQuery(p0m0, p0m1);""", source);
        Assert.DoesNotContain("Reflection", source);
    }

    [Theory]
    [InlineData("[FromQuery] int limit", "'limit' of type 'int'", "[FromQuery] binds a class or record, not a single value")]
    [InlineData("[FromQuery] string? q", "'q' of type 'string?'", "[FromQuery] binds a class or record, not a single value")]
    [InlineData("[FromQuery] Status status", "'status' of type 'Status'", "[FromQuery] binds a class or record, not a single value")]
    [InlineData("[FromQuery] Point point", "'point' of type 'Point'", "It is a struct. Declare the query type as a class or record")]
    [InlineData("[FromQuery] IQuery query", "'query' of type 'IQuery'", "Its type cannot be constructed. Declare a concrete class or record")]
    [InlineData("[FromQuery] AbstractQuery query", "'query' of type 'AbstractQuery'", "Its type cannot be constructed")]
    [InlineData("[FromQuery] Request request", "'request' of type 'LaraNet.Core.Http.Request'", "It is the LaraNet.Core.Http.Request, which is bound already. Remove [FromQuery]")]
    [InlineData("[FromQuery][FromBody] ListQuery query", "'query' of type 'ListQuery'", "It is also [FromBody]. A parameter has one source")]
    [InlineData("[FromQuery][CurrentUser] User user", "'user' of type 'User'", "It is also [CurrentUser]. A parameter has one source")]
    [InlineData("[FromQuery(Name = \"q\")] ListQuery query", "'query' of type 'ListQuery'", "Name and InvalidMessage apply to members of the query type, not to the action parameter")]
    public void InvalidFromQueryParameterIsLN014(string parameter, string names, string problem)
    {
        var (diagnostics, _) = RunGenerator($$"""
            public record struct Point(int X, int Y);
            public interface IQuery { }
            public abstract class AbstractQuery { }
            public sealed class C
            {
                [Get("/c")]
                public Response A({{parameter}}) => Response.Text("ok");
            }
            """);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("LN014", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains($"Parameter {names} on 'C.A' is marked [FromQuery].", message);
        Assert.Contains(problem, message);
    }

    [Theory]
    [InlineData("public sealed class Q { public Q() { } public Q(int? page) { } public int? Page { get; set; } }", "it has 2 public constructors, so the binder cannot choose")]
    [InlineData("public sealed class Q { private Q() { } public int? Page { get; set; } }", "it has no public constructor")]
    public void QueryTypeWithoutOneConstructorIsLN015(string type, string problem)
    {
        var (diagnostics, _) = RunGenerator(type + """
            public sealed class C
            {
                [Get("/c")]
                public Response A([FromQuery] Q query) => Response.Text("ok");
            }
            """);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("LN015", diagnostic.Id);
        Assert.Equal(
            $"'Q' cannot be bound from the query string for parameter 'query' of 'C.A': {problem}. Give it exactly one public constructor: a positional record, or a class with a parameterless constructor and settable properties.",
            diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void UnsupportedMemberTypesAreLN016()
    {
        var (diagnostics, _) = RunGenerator("""
            public sealed record Q(int[] Ids, float? Ratio)
            {
                public List<string>? Tags { get; set; }
                public TimeSpan Window { get; init; }
                public object Computed => 1;
            }
            public sealed class C
            {
                [Get("/c")]
                public Response A([FromQuery] Q query) => Response.Text("ok");
            }
            """);

        Assert.All(diagnostics, static d => Assert.Equal("LN016", d.Id));
        var messages = diagnostics.Select(static d => d.GetMessage(CultureInfo.InvariantCulture)).ToList();
        Assert.Equal(4, messages.Count);
        Assert.Contains(messages, static m => m == "Member 'Ids' of type 'int[]' in 'Q', bound from the query string for 'C.A', has a type the query binder does not support. Use string, bool, int, long, decimal, double, Guid, DateOnly, DateTimeOffset or an enum, or the nullable form of one.");
        Assert.Contains(messages, static m => m.StartsWith("Member 'Ratio' of type 'float?'", StringComparison.Ordinal));
        Assert.Contains(messages, static m => m.StartsWith("Member 'Tags' of type 'System.Collections.Generic.List<string>?'", StringComparison.Ordinal) &&
            m.EndsWith("or the nullable form of one, or make the property get-only so it is not bound.", StringComparison.Ordinal));
        Assert.Contains(messages, static m => m.StartsWith("Member 'Window' of type 'System.TimeSpan'", StringComparison.Ordinal));
    }

    [Fact]
    public void TwoMembersReadingOneKeyAreLN017()
    {
        var (diagnostics, _) = RunGenerator("""
            public sealed record Q(int? PageSize, [FromQuery(Name = "pageSize")] int? Size);
            public sealed class C
            {
                [Get("/c")]
                public Response A([FromQuery] Q query) => Response.Text("ok");
            }
            """);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("LN017", diagnostic.Id);
        Assert.Equal(
            "Members 'PageSize' and 'Size' of 'Q' both read the query key 'pageSize' (bound for 'C.A'). Give one of them another key with [FromQuery(Name = \"...\")].",
            diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("[FromQuery(Name = \"\")]", "Name", "the default key 'limit'")]
    [InlineData("[FromQuery(InvalidMessage = \" \")]", "InvalidMessage", "the default message")]
    public void EmptyMemberAttributeArgumentIsLN018(string attribute, string argument, string fallback)
    {
        var (diagnostics, _) = RunGenerator($$"""
            public sealed record Q({{attribute}} int? Limit);
            public sealed class C
            {
                [Get("/c")]
                public Response A([FromQuery] Q query) => Response.Text("ok");
            }
            """);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("LN018", diagnostic.Id);
        Assert.Equal(
            $"[FromQuery] on member 'Limit' of 'Q' has an empty {argument}. Remove it to use {fallback}, or pass a non-empty value.",
            diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void InitPropertyWithAnInitializerIsTheLN019Warning()
    {
        var (diagnostics, source) = RunGenerator("""
            public sealed class Q
            {
                public int Page { get; init; } = 1;
                public int Size { get; set; } = 20;
            }
            public sealed class C
            {
                [Get("/c")]
                public Response A([FromQuery] Q query) => Response.Text("ok");
            }
            """);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("LN019", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.StartsWith("Property 'Page' of 'Q' is init-only and has an initializer, but the query binder always sets an init property, so a missing 'page' gives it default",
            diagnostic.GetMessage(CultureInfo.InvariantCulture));
        // The warning does not stop the route: it is generated.
        Assert.Contains("C_A", source);
    }

    [Fact]
    public void TheReadmeExampleBuildsWithoutDiagnostics()
    {
        var (diagnostics, source) = RunGenerator("""
            public enum IssueSort { Newest, Oldest }
            public sealed record IssueListQuery(
                string? Status,
                [FromQuery(InvalidMessage = "The limit must be an integer between 1 and 100.")] int? Limit,
                IssueSort Sort = IssueSort.Newest,
                [FromQuery(Name = "created_after")] DateOnly? CreatedAfter = null) : IFormRequest
            {
                public int ListLimit => Limit ?? 20;
                public Dictionary<string, string[]>? Validate()
                    => Limit is < 1 or > 100 ? new() { ["limit"] = ["The limit must be an integer between 1 and 100."] } : null;
            }
            public sealed class IssueController
            {
                [Get("/issues")]
                public Response Index([FromQuery] IssueListQuery query) => Response.Text("ok");
            }
            """);

        Assert.Empty(diagnostics);
        Assert.Contains("global::IssueSort p0m2 = (global::IssueSort)(0);", source);
        Assert.Contains("global::System.DateOnly? p0m3 = default;", source);
        Assert.Contains("""LocalizedValidation.TryGetQuery(request, "created_after", """, source);
    }

    [Fact]
    public void TypeDiagnosticsAreReportedOncePerTypeAndParameterDiagnosticsPerParameter()
    {
        var (diagnostics, source) = RunGenerator("""
            public sealed record Bad(object Anything, int? Other)
            {
                public int Page { get; init; } = 1;
            }
            public sealed class Two { public Two() { } public Two(int? page) { } }
            public sealed class C
            {
                [Get("/a")] public Response A([FromQuery] Bad query) => Response.Text("ok");
                [Get("/b")] public Response B([FromQuery] Bad q) => Response.Text("ok");
                [Get("/c")] public Response D([FromQuery] Two query) => Response.Text("ok");
                [Get("/d")] public Response E([FromQuery] Two other) => Response.Text("ok");
                [Get("/e")] public Response F([FromQuery] int x) => Response.Text("ok");
                [Get("/f")] public Response G([FromQuery] int x) => Response.Text("ok");
            }
            """);

        // Bad: LN016 on Anything and LN019 on Page, once although two actions use it. Two: LN015 once.
        // LN014 names the parameter and its action, so each action reports its own.
        Assert.Equal(new[] { "LN014", "LN014", "LN015", "LN016", "LN019" }, diagnostics.Select(static d => d.Id).Order().ToArray());
        Assert.DoesNotContain("C_A", source);
        Assert.DoesNotContain("C_B", source);
    }

    [Fact]
    public void AnInvalidQueryTypeDoesNotGenerateTheRoute()
    {
        var (diagnostics, source) = RunGenerator("""
            public sealed record Q(object Anything);
            public sealed class C
            {
                [Get("/c")]
                public Response A([FromQuery] Q query) => Response.Text("ok");

                [Get("/d")]
                public Response B([FromQuery] ListQuery query) => Response.Text("ok");
            }
            """);

        Assert.Equal("LN016", Assert.Single(diagnostics).Id);
        Assert.DoesNotContain("C_A", source);
        Assert.Contains("C_B", source);
    }

    private static (ImmutableArray<Diagnostic> Diagnostics, string Source) RunGenerator(string code)
    {
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => TestMetadataReferences.FromFile(a.Location))
            .Append(TestMetadataReferences.FromFile(typeof(Response).Assembly.Location));
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create(
            "M62Diagnostics",
            [CSharpSyntaxTree.ParseText(Prelude + code, parseOptions)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var driver = CSharpGeneratorDriver.Create([new RouteDispatcherGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var source = string.Concat(driver.GetRunResult().GeneratedTrees.Select(static t => t.ToString()));

        // The generated code must compile whenever the generator reports no errors.
        if (!diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error))
        {
            var compileErrors = output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToList();
            Assert.True(compileErrors.Count == 0, string.Join(Environment.NewLine, compileErrors));
        }

        return (diagnostics, source);
    }
}

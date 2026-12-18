using System.Collections;
using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using LaraNet.Generators;
using DefaultHttpContext = Microsoft.AspNetCore.Http.DefaultHttpContext;
using QueryString = Microsoft.AspNetCore.Http.QueryString;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests;

// ---- M6.2 review fixes for [FromQuery]: the non-null guarantee of IFormRequest query objects, required properties,
// ---- strict parsing (NUL, DateTimeOffset), and the allocation test on the production query path.

// Term and Sort are non-nullable: never null in the action. Label keeps its initializer when missing.
public sealed record M62RequiredQuery(string Term, int? Page) : IFormRequest
{
    public static int Validated;

    public string Sort { get; set; } = null!;
    public string Label { get; set; } = "none";
    public string? Note { get; set; }

    // Validate() sees null in Term for a missing key, so it tests before dereferencing.
    public Dictionary<string, string[]>? Validate()
    {
        Interlocked.Increment(ref Validated);
        if (Page is < 0)
            return new() { ["page"] = ["The page may not be negative."] };
        if (Term is { Length: > 10 })
            return new() { ["term"] = ["The term may not be longer than 10 characters."] };
        return null;
    }
}

// A required settable property is bound through the object initializer (CS9035 otherwise).
public class M62PublicQueryBase
{
    public string Scope { get; set; } = "local";
}

public sealed class M62RequiredSetQuery : M62PublicQueryBase
{
    public required string? Name { get; set; }
    internal new string Scope { get; set; } = "local";
    internal bool Hidden { get; set; }
    public bool Archived { get; internal set; }
    public int? Page { get; set; }
}

public sealed class M62NormalizedQuery(string? sort) : IFormRequest
{
    public string Sort { get; } = sort!;
    public string Term { get; set; } = null!;
    public Dictionary<string, string[]>? Validate()
    {
        Term = Term switch { null => "default", "" => null!, _ => Term };
        return null;
    }
}

public sealed class M62ReviewController
{
    private static readonly Response Ok = Response.Text("OK").Freeze();

    [Get("/m62r/required")]
    public Response Required([FromQuery] M62RequiredQuery query)
        => Response.Text($"{query.Term.Length}:{query.Term}|{query.Sort}|{query.Label}|{query.Note ?? "-"}");

    [Get("/m62r/required-set")]
    public Response RequiredSet([FromQuery] M62RequiredSetQuery query) => Response.Text($"{query.Name ?? "-"}|{query.Page}");

    [Get("/m62r/normalize")]
    public Response Normalize([FromQuery] M62NormalizedQuery query) => Response.Text($"{query.Term}|{query.Sort}");

    [Get("/m62r/public")]
    public Response Public([FromQuery] M62RequiredSetQuery query) => Response.Text($"{query.Scope}|{query.Archived}|{query.Hidden}");

    [Get("/m62r/alloc")]
    public Response Alloc([FromQuery] M62Alloc query) => query.Page == 2 ? Ok : Response.Text("unexpected");
}

public sealed class QueryBindingReviewM62Tests(ITestOutputHelper output)
{
    private static Application BuildApp() => Application.Configure()
        .WithServices(s =>
        {
            s.AddSingleton<M62ReviewController>();
            s.AddSingleton<M62QueryController>();
        })
        // M25: these tests pin the binder itself; TrimStrings and ConvertEmptyStringsToNull (on by default) are tested in M25's.
        .WithMiddleware(m => m.Remove<LaraNet.Core.Http.Middleware.TrimStrings>().Remove<LaraNet.Core.Http.Middleware.ConvertEmptyStringsToNull>())
        .WithRoutes(r => r.Map(router =>
        {
            router.Get("/m62r/normalize", GeneratedDispatchers.M62ReviewController_Normalize);
            router.Get("/m62r/public", GeneratedDispatchers.M62ReviewController_Public);
            router.Get("/m62r/required", GeneratedDispatchers.M62ReviewController_Required);
            router.Get("/m62r/required-set", GeneratedDispatchers.M62ReviewController_RequiredSet);
            router.Get("/m62/kinds", GeneratedDispatchers.M62QueryController_Kinds);
        }))
        .Build();

    private static Request Http(string path, string query)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);
        return new Request(context.Request);
    }

    private static async Task<(int Status, string Body)> Get(Application app, string path, string query)
    {
        var response = await app.Kernel.HandleAsync(Http(path, query), CancellationToken.None);
        var context = new DefaultHttpContext();
        var stream = new MemoryStream();
        context.Response.Body = stream;
        await response.WriteToAsync(context.Response, CancellationToken.None);
        return (response.StatusCode, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
    }

    // Review #2: a non-nullable string member of an IFormRequest query object reached the action as null.
    [Fact]
    public async Task NonNullableStringsOfAnIFormRequestQueryAreNeverNullInTheAction()
    {
        await using var app = BuildApp();

        // Both missing members are reported, keyed by their query keys, in member order.
        Assert.Equal((422, """{"errors":{"term":["The term field is required."],"sort":["The sort field is required."]}}"""),
            await Get(app, "/m62r/required", "?page=1"));
        Assert.Equal((422, """{"errors":{"sort":["The sort field is required."]}}"""), await Get(app, "/m62r/required", "?term=x"));
        // An empty value is a value: "" is not null. A settable property with a non-null initializer keeps it.
        Assert.Equal((200, "0:|s|none|-"), await Get(app, "/m62r/required", "?term=&sort=s"));
        Assert.Equal((200, "3:abc|new|tag|n"), await Get(app, "/m62r/required", "?term=abc&sort=new&label=tag&note=n"));
    }

    [Fact]
    public async Task ValidateRunsBeforeTheRequiredCheckAndSeesNullWithoutThrowing()
    {
        await using var app = BuildApp();
        var before = Volatile.Read(ref M62RequiredQuery.Validated);

        // One response: Validate()'s errors first, then the required members it did not report, in member order.
        Assert.Equal((422, """{"errors":{"page":["The page may not be negative."],"term":["The term field is required."],"sort":["The sort field is required."]}}"""),
            await Get(app, "/m62r/required", "?page=-1"));
        // A binding failure: Validate() runs with Term null and Page null and does not throw; the binding error comes
        // first, then the missing members.
        Assert.Equal((422, """{"errors":{"page":["The page field must be a whole number."],"term":["The term field is required."],"sort":["The sort field is required."]}}"""),
            await Get(app, "/m62r/required", "?page=abc"));
        // With every required member present, only Validate()'s error is sent.
        Assert.Equal((422, """{"errors":{"page":["The page may not be negative."]}}"""), await Get(app, "/m62r/required", "?page=-1&term=t&sort=s"));

        Assert.Equal(before + 3, Volatile.Read(ref M62RequiredQuery.Validated));
    }

    [Fact]
    public async Task QueryCannotSetNonPublicPropertiesOrSetters()
    {
        await using var app = BuildApp();
        Assert.Equal((200, "local|False|False"), await Get(app, "/m62r/public", "?scope=remote&archived=true&hidden=true"));
    }

    [Theory]
    [InlineData("?sort=new", 200, "default|new")]
    [InlineData("?sort=new&term=", 422, """{"errors":{"term":["The term field is required."]}}""")]
    [InlineData("?term=x", 422, """{"errors":{"sort":["The sort field is required."]}}""")]
    public async Task RequiredQueryChecksFinalValues(string query, int status, string body)
    {
        await using var app = BuildApp();
        Assert.Equal((status, body), await Get(app, "/m62r/normalize", query));
    }

    // Review #3: a required { get; set; } property generated CS9035.
    [Fact]
    public async Task RequiredSettablePropertyIsBoundThroughTheInitializer()
    {
        await using var app = BuildApp();

        Assert.Equal((200, "ada|2"), await Get(app, "/m62r/required-set", "?name=ada&page=2"));
        Assert.Equal((200, "-|"), await Get(app, "/m62r/required-set", ""));
    }

    // Review #9 and #10: trailing NUL characters were accepted, and DateTimeOffset was laxer than documented.
    [Theory]
    [InlineData("count=5%00", "count", "The count field must be a whole number.")]
    [InlineData("big=5%00%00", "big", "The big field must be a whole number.")]
    [InlineData("price=5%00", "price", "The price field must be a number.")]
    [InlineData("ratio=5%00", "ratio", "The ratio field must be a number.")]
    [InlineData("id=6f9619ff-8b86-d011-b42d-00cf4fc964ff%00", "id", "The id field must be a GUID.")]
    [InlineData("day=2026-12-14%00", "day", "The day field must be a date (yyyy-MM-dd).")]
    [InlineData("at=2026-12-14T10:30:00Z%00", "at", "The at field must be a date and time (yyyy-MM-ddTHH:mm:ssZ).")]
    [InlineData("at=2026-12-14T10:30:00.", "at", "The at field must be a date and time (yyyy-MM-ddTHH:mm:ssZ).")]
    [InlineData("at=2026-12-14T10:30:00%2B0100", "at", "The at field must be a date and time (yyyy-MM-ddTHH:mm:ssZ).")]
    [InlineData("at=2026-12-14T10:30:00%2B01", "at", "The at field must be a date and time (yyyy-MM-ddTHH:mm:ssZ).")]
    [InlineData("at=2026-12-14T10:30:00-01:00Z", "at", "The at field must be a date and time (yyyy-MM-ddTHH:mm:ssZ).")]
    public async Task StrictParsingRejectsWhatTheDocsDoNotList(string query, string key, string message)
    {
        await using var app = BuildApp();

        Assert.Equal((422, $$$"""{"errors":{"{{{key}}}":["{{{message}}}"]}}"""), await Get(app, "/m62/kinds", "?" + query));
    }

    [Theory]
    [InlineData("2026-12-14T10:30:00.5Z", "2026-12-14T10:30:00.5000000+00:00")]
    [InlineData("2026-12-14T10:30:00.1234567-05:00", "2026-12-14T10:30:00.1234567-05:00")]
    [InlineData("2026-12-14T10:30", "2026-12-14T10:30:00.0000000+00:00")]
    public async Task DocumentedDateTimeOffsetFormsStillParse(string value, string expected)
    {
        await using var app = BuildApp();

        var (status, body) = await Get(app, "/m62/kinds", "?at=" + Uri.EscapeDataString(value));
        Assert.Equal(200, status);
        Assert.Contains("|" + expected + "|", body);
    }

    // Review #17: the allocation test went through Request.Create's dictionary, never Raw.Query.
#if DEBUG
    [Fact(Skip = "Debug builds allocate async state machines even for synchronous completion.")]
#else
    [Fact]
#endif
    public void BindingThroughKestrelsQueryCollectionAllocatesOnlyTheQueryObject()
    {
        var app = Application.Configure()
            .WithServices(s => s.AddSingleton<M62ReviewController>())
            .WithRoutes(r => r.Map(router => router.Get("/m62r/alloc", GeneratedDispatchers.M62ReviewController_Alloc)))
            .Build();

        // A DefaultHttpContext-backed request reads request.Raw.Query, the production path. The first access parses
        // the query string once per request, as Kestrel does; the warm-up in Measure does it before measuring.
        var request = Http("/m62r/alloc", "?page=2&q=term&color=red");
        _ = request.Raw!.Query;
        var scope = Measure(() => app.Services.CreateScope().Dispose());
        var dispatch = Measure(() =>
        {
            var result = app.Kernel.HandleAsync(request, default);
            if (!result.IsCompletedSuccessfully || result.Result.TextBody != "OK")
                throw new InvalidOperationException("Expected a synchronous cached response.");
        });
        output.WriteLine($"Scope {scope} B, dispatch with [FromQuery] over Raw.Query {dispatch} B");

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

    // ---- Generator.

    private const string Prelude = """
        using System;
        using System.Collections.Generic;
        using LaraNet.Core.Http;
        using LaraNet.Core.Routing;
        """;

    [Fact]
    public void GeneratedRequiredCheckUsesLiteralMessagesAndTheDispatcherReturn()
    {
        var (diagnostics, source) = RunGenerator("""
            public sealed record Q(string Term) : IFormRequest
            {
                public string Sort { get; set; } = "";
                public Dictionary<string, string[]>? Validate() => null;
            }
            public sealed record Plain(string Term);
            public sealed class C
            {
                [Get("/a")] public Response A([FromQuery] Q query) => Response.Text("ok");
                [Get("/b")] public Response B([FromQuery] Plain query) => Response.Text("ok");
            }
            """);

        Assert.Empty(diagnostics);
        Assert.Contains("if (p0.Term is null || p0.Sort is null)", source);
        Assert.Contains("var p0Missing = global::LaraNet.Core.Localization.LocalizedValidation.ValidateAndMerge(p0, request, p0Errors);", source);

        Assert.Contains("""if (p0.Term is null) global::LaraNet.Core.Http.QueryBinding.AddError(ref p0Missing, "term", global::LaraNet.Core.Localization.LocalizedValidation.Message(request, "The term field is required.", "required", null, "term"));""", source);
        Assert.Contains("""if (p0.Sort is null) global::LaraNet.Core.Http.QueryBinding.AddError(ref p0Missing, "sort", global::LaraNet.Core.Localization.LocalizedValidation.Message(request, "The sort field is required.", "required", null, "sort"));""", source);
        Assert.Contains("return new ValueTask<Response>(global::LaraNet.Core.Http.QueryBinding.Failed(p0Missing));", source);
        // Without IFormRequest there is no check: only C_A's dispatcher has one.
        Assert.Single(source.Split("ValidateAndMerge(").Skip(1));
    }

    [Fact]
    public void RequiredSettablePropertyCompiles()
    {
        var (diagnostics, source) = RunGenerator("""
            public sealed class Q { public required string Name { get; set; } public int? Page { get; set; } }
            public sealed class C { [Get("/a")] public Response A([FromQuery] Q q) => Response.Text(q.Name); }
            """);

        Assert.Empty(diagnostics);
        Assert.Contains("var p0 = new global::Q() { Name = p0m0! };", source);
    }

    // Review #8.
    [Fact]
    public void NaNAndInfinityDefaultsCompile()
    {
        var (diagnostics, source) = RunGenerator("""
            public sealed record Q(double Ratio = double.NaN, double Max = double.PositiveInfinity, double? Min = double.NegativeInfinity);
            public sealed class C { [Get("/a")] public Response A([FromQuery] Q q) => Response.Text("ok"); }
            """);

        Assert.Empty(diagnostics);
        Assert.Contains("double p0m0 = double.NaN;", source);
        Assert.Contains("double p0m1 = double.PositiveInfinity;", source);
        Assert.Contains("double? p0m2 = double.NegativeInfinity;", source);
    }

    // Review #11: an internal constructor was counted as a second public one.
    [Fact]
    public void OnlyPublicConstructorsCountForLN015()
    {
        var (diagnostics, _) = RunGenerator("""
            public sealed class Q { public Q() { } internal Q(int page) { } public int? Page { get; set; } }
            public sealed class C { [Get("/a")] public Response A([FromQuery] Q q) => Response.Text("ok"); }
            """);

        Assert.Empty(diagnostics);

        var (internalOnly, _) = RunGenerator("""
            public sealed class Q { internal Q() { } public int? Page { get; set; } }
            public sealed class C { [Get("/a")] public Response A([FromQuery] Q q) => Response.Text("ok"); }
            """);
        Assert.Contains("it has no public constructor", Assert.Single(internalOnly).GetMessage(CultureInfo.InvariantCulture));
    }

    // Review #12: the second of two properties differing only in case was silently never bound.
    [Fact]
    public void PropertiesDifferingOnlyInCaseAreLN017()
    {
        var (diagnostics, _) = RunGenerator("""
            public sealed class Q { public int? Page { get; set; } public int? PAGE { get; set; } }
            public sealed class C { [Get("/a")] public Response A([FromQuery] Q q) => Response.Text("ok"); }
            """);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("LN017", diagnostic.Id);
        Assert.StartsWith("Members 'Page' and 'PAGE' of 'Q' both read the query key 'page'", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    // Review #13: enum names differing only in case gave an unreachable branch and a repeated name in the message.
    [Fact]
    public void EnumNamesDifferingOnlyInCaseMatchTheFirstDeclared()
    {
        var (diagnostics, source) = RunGenerator("""
            public enum E { A, a, @class }
            public sealed record Q(E? Value);
            public sealed class C { [Get("/a")] public Response A([FromQuery] Q q) => Response.Text("ok"); }
            """);

        Assert.Empty(diagnostics);
        Assert.Contains("""p0m0 = global::E.A;""", source);
        Assert.DoesNotContain("""global::E.a;""", source);
        Assert.Contains("""p0m0 = global::E.@class;""", source);
        Assert.Contains("The value field must be one of: a, class.", source);
    }

    // Review #15: QueryObject held ImmutableArrays, so two equal query types never compared equal between runs.
    [Fact]
    public void QueryModelsHaveValueEquality()
    {
        const string code = """
            public enum E { A, B }
            public sealed record Q(string? Term, [FromQuery(Name = "n")] int? Page, E Mode = E.B)
            {
                public bool? Flag { get; set; }
            }
            public sealed class C { [Get("/a")] public Response A([FromQuery] Q q) => Response.Text("ok"); }
            """;

        var first = ExtractQueryObject(code);
        var second = ExtractQueryObject(code);
        Assert.NotSame(first, second);
        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.NotEqual(first, ExtractQueryObject(code.Replace("\"n\"", "\"page\"")));
    }

    /// <summary>Runs the generator's private ExtractQueryObjects on a fresh compilation of the code.</summary>
    private static object ExtractQueryObject(string code)
    {
        var compilation = Compile(code);
        var tree = compilation.SyntaxTrees.Single();
        var methodSyntax = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single(static m => m.Identifier.Text == "A");
        var method = compilation.GetSemanticModel(tree).GetDeclaredSymbol(methodSyntax)!;

        var generator = typeof(RouteDispatcherGenerator);
        var diagnosticInfo = generator.GetNestedType("DiagnosticInfo", BindingFlags.NonPublic)!;
        var diagnostics = Activator.CreateInstance(typeof(List<>).MakeGenericType(diagnosticInfo))!;
        var extract = generator.GetMethod("ExtractQueryObjects", BindingFlags.NonPublic | BindingFlags.Static)!;
        var result = (IDictionary)extract.Invoke(null,
        [
            method, methodSyntax, "C", "A",
            compilation.GetTypeByMetadataName("LaraNet.Core.Routing.FromBodyAttribute"),
            compilation.GetTypeByMetadataName("LaraNet.Core.Http.IFormRequest"),
            diagnostics
        ])!;
        Assert.Empty((IEnumerable)diagnostics);
        return result[0]!;
    }

    private static CSharpCompilation Compile(string code)
    {
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => TestMetadataReferences.FromFile(a.Location))
            .Append(TestMetadataReferences.FromFile(typeof(Response).Assembly.Location));
        return CSharpCompilation.Create(
            "M62Review",
            [CSharpSyntaxTree.ParseText(Prelude + code, new CSharpParseOptions(LanguageVersion.Latest))],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    private static (ImmutableArray<Diagnostic> Diagnostics, string Source) RunGenerator(string code)
    {
        var compilation = Compile(code);
        var driver = CSharpGeneratorDriver.Create([new RouteDispatcherGenerator().AsSourceGenerator()],
                parseOptions: new CSharpParseOptions(LanguageVersion.Latest))
            .RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);
        var source = string.Concat(driver.GetRunResult().GeneratedTrees.Select(static t => t.ToString()));

        // The generated code must compile whenever the generator reports no errors.
        if (!diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error))
        {
            var compileErrors = outputCompilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToList();
            Assert.True(compileErrors.Count == 0, string.Join(Environment.NewLine, compileErrors));
        }

        return (diagnostics, source);
    }
}

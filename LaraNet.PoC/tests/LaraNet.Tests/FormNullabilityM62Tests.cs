using System.Collections.Immutable;
using System.Text.Json.Serialization;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using LaraNet.Generators;
using DefaultHttpContext = Microsoft.AspNetCore.Http.DefaultHttpContext;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests;

// ---- M6.2: a non-nullable reference-type member of an IFormRequest body is never null in the action.

// Validate() forgets Title. Without the framework check, {} would reach the action with Title == null.
public sealed record M62ForgetfulForm(string Title, string? Note, int Count) : IFormRequest
{
    public Dictionary<string, string[]>? Validate() => null;
}

// Validate() checks Summary only, with its own message; Title is left to the framework.
public sealed record M62SummaryForm(string Title, string Summary) : IFormRequest
{
    public const string SummaryMessage = "Write a summary first.";

    public Dictionary<string, string[]>? Validate()
        => string.IsNullOrWhiteSpace(Summary) ? new() { ["summary"] = [SummaryMessage] } : null;
}

// Read through a source-generated context with a snake_case policy; Reference is renamed by attribute.
public sealed record M62SnakeForm(string DisplayName, [property: JsonPropertyName("ref")] string Reference, string? Comment) : IFormRequest
{
    public Dictionary<string, string[]>? Validate() => null;
}

// Not a form request: no validation, so a missing member still arrives as null (documented).
public sealed record M62PlainBody(string Title);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(M62SnakeForm))]
public sealed partial class M62SnakeJsonContext : JsonSerializerContext;

public sealed class M62Calls
{
    public int Count;
}

public sealed class M62FormsController(M62Calls calls)
{
    [Post("/m62/forgetful")]
    public Response Forgetful([FromBody] M62ForgetfulForm form)
    {
        Interlocked.Increment(ref calls.Count);
        return Response.Text($"title={form.Title.Length}:{form.Title} note={form.Note ?? "-"} count={form.Count}");
    }

    [Post("/m62/summary")]
    public Response Summary([FromBody] M62SummaryForm form)
    {
        Interlocked.Increment(ref calls.Count);
        return Response.Text($"{form.Title}: {form.Summary}");
    }

    [Post("/m62/snake")]
    public Response Snake([FromBody] M62SnakeForm form)
    {
        Interlocked.Increment(ref calls.Count);
        return Response.Text($"{form.DisplayName} {form.Reference}");
    }

    [Post("/m62/plain")]
    public Response Plain([FromBody] M62PlainBody body)
    {
        Interlocked.Increment(ref calls.Count);
        return Response.Text(body.Title is null ? "null title" : body.Title);
    }
}

public sealed class FormNullabilityM62Tests
{
    private static Application BuildApp() => Application.Configure()
        .WithServices(s =>
        {
            GeneratedRouteRegistry.RegisterControllers(s);
            s.AddSingleton<M62Calls>();
        })
        .WithRoutes(r => r.Map(router =>
        {
            router.Post("/m62/forgetful", GeneratedDispatchers.M62FormsController_Forgetful);
            router.Post("/m62/summary", GeneratedDispatchers.M62FormsController_Summary);
            router.Post("/m62/snake", GeneratedDispatchers.M62FormsController_Snake);
            router.Post("/m62/plain", GeneratedDispatchers.M62FormsController_Plain);
        }))
        .Build();

    private static async Task<(int Status, string Body)> Post(Application app, string path, string body)
    {
        var response = await app.Kernel.HandleAsync(Request.Create("POST", path, body), CancellationToken.None);
        var context = new DefaultHttpContext();
        var stream = new MemoryStream();
        context.Response.Body = stream;
        await response.WriteToAsync(context.Response, CancellationToken.None);
        return (response.StatusCode, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
    }

    [Fact]
    public async Task MissingOrNullRequiredMemberIsA422AndTheActionIsNotCalled()
    {
        await using var app = BuildApp();
        var calls = app.Services.GetRequiredService<M62Calls>();
        const string required = """{"errors":{"title":["The title field is required."]}}""";

        // The reflection fallback reads with web defaults, so the key is camelCase.
        Assert.Equal((422, required), await Post(app, "/m62/forgetful", "{}"));
        Assert.Equal((422, required), await Post(app, "/m62/forgetful", """{"title":null,"note":"n","count":3}"""));
        Assert.Equal(0, calls.Count);

        // Nullable and value-type members are not required; an empty string is not null.
        Assert.Equal((200, "title=0: note=- count=0"), await Post(app, "/m62/forgetful", """{"title":""}"""));
        Assert.Equal((200, "title=1:t note=n count=2"), await Post(app, "/m62/forgetful", """{"title":"t","note":"n","count":2}"""));
        Assert.Equal(2, calls.Count);
    }

    [Fact]
    public async Task ValidateRunsFirstAndItsMessagesWin()
    {
        await using var app = BuildApp();
        var calls = app.Services.GetRequiredService<M62Calls>();

        // Both members are missing: only the application's error is returned, not the framework's title entry.
        Assert.Equal((422, """{"errors":{"summary":["Write a summary first."]}}"""), await Post(app, "/m62/summary", "{}"));
        // Validate() passes, so the framework reports the member it ignored.
        Assert.Equal((422, """{"errors":{"title":["The title field is required."]}}"""), await Post(app, "/m62/summary", """{"summary":"s"}"""));
        Assert.Equal((200, "t: s"), await Post(app, "/m62/summary", """{"title":"t","summary":"s"}"""));
        Assert.Equal(1, calls.Count);
    }

    [Fact]
    public async Task KeysAreTheJsonNamesFromTheNamingPolicyAndJsonPropertyName()
    {
        await using var app = BuildApp();
        var calls = app.Services.GetRequiredService<M62Calls>();

        // One entry per null member, in declaration order; the nullable Comment is not required.
        Assert.Equal(
            (422, """{"errors":{"display_name":["The display_name field is required."],"ref":["The ref field is required."]}}"""),
            await Post(app, "/m62/snake", "{}"));
        Assert.Equal(
            (422, """{"errors":{"ref":["The ref field is required."]}}"""),
            await Post(app, "/m62/snake", """{"display_name":"Ada"}"""));
        Assert.Equal((200, "Ada R-1"), await Post(app, "/m62/snake", """{"display_name":"Ada","ref":"R-1"}"""));
        Assert.Equal(1, calls.Count);
    }

    [Fact]
    public async Task BodyThatIsNotAFormRequestIsNotChecked()
    {
        await using var app = BuildApp();
        Assert.Equal((200, "null title"), await Post(app, "/m62/plain", "{}"));
    }

    [Fact]
    public void JsonNamesAreResolvedOnceFromTheOptions()
    {
        var resolutions = 0;
        var members = new FormRequiredMembers(
            () =>
            {
                Interlocked.Increment(ref resolutions);
                return M62SnakeJsonContext.Default.M62SnakeForm.Options;
            },
            ["DisplayName", "Reference"],
            [null, "ref"]);

        var first = members.CreateErrors();
        members.Add(first, 0);
        members.Add(first, 1);
        var second = members.CreateErrors();
        members.Add(second, 1);

        Assert.Equal(["display_name", "ref"], first.Keys);
        Assert.Equal(["The display_name field is required."], first["display_name"]);
        Assert.Same(first["ref"], second["ref"]);
        Assert.Equal(1, resolutions);
    }

    [Fact]
    public void GeneratorChecksOnlyNonNullableReferenceMembersJsonCanSet()
    {
        var (diagnostics, source) = RunGenerator("""
            using System.Collections.Generic;
            using System.Text.Json.Serialization;
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;

            public class FormBase
            {
                public string Tenant { get; set; } = null!;
            }

            public sealed class MixedForm : FormBase, IFormRequest
            {
                public string Title { get; set; } = null!;
                public string? Note { get; set; }
                public int Count { get; set; }
                public int? Rank { get; set; }
                public List<string> Tags { get; init; } = null!;
                [JsonPropertyName("ext_ref")] public string ExternalRef { get; set; } = null!;
                public string Display => Title + Note;
                public string Fixed { get; } = "fixed";
                [JsonIgnore] public string Ignored { get; set; } = null!;
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string WrittenWhenSet { get; set; } = null!;
                public string @event { get; set; } = null!;
            #nullable disable
                public string Oblivious { get; set; }
            #nullable restore
                public Dictionary<string, string[]>? Validate() => null;
            }

            public sealed record PositionalForm(string Name, string? Alias, long Id) : IFormRequest
            {
                public Dictionary<string, string[]>? Validate() => null;
            }

            public sealed record PlainBody(string Name);

            public sealed class FormsController
            {
                [Post("/mixed")]
                public Response Mixed([FromBody] MixedForm form) => Response.Text("ok");

                [Post("/positional")]
                public Response Positional([FromBody] PositionalForm form) => Response.Text("ok");

                [Post("/plain")]
                public Response Plain([FromBody] PlainBody body) => Response.Text("ok");
            }
            """);

        Assert.Empty(diagnostics);

        // Base type first, then declaration order. Skipped: nullable, value types, computed and get-only members,
        // [JsonIgnore] (Always), and the oblivious member.
        Assert.Contains("""
                private static readonly global::LaraNet.Core.Http.FormRequiredMembers FormsController_Mixed_form_RequiredMembers = new(
                    null,
                    new string[] { "Tenant", "Title", "Tags", "ExternalRef", "WrittenWhenSet", "event" },
                    new string?[] { null, null, null, "ext_ref", null, null });
            """.ReplaceLineEndings(), source.ReplaceLineEndings());
        Assert.Contains("""
                    if (FormRequest.Validate(p0) is { } p0Error) return p0Error;
                    if (p0.Tenant is null || p0.Title is null || p0.Tags is null || p0.ExternalRef is null || p0.WrittenWhenSet is null || p0.@event is null)
                    {
                        var p0Missing = FormsController_Mixed_form_RequiredMembers.CreateErrors();
                        if (p0.Tenant is null) FormsController_Mixed_form_RequiredMembers.Add(p0Missing, 0);
            """.ReplaceLineEndings(), source.ReplaceLineEndings());
        Assert.Contains("if (p0.@event is null) FormsController_Mixed_form_RequiredMembers.Add(p0Missing, 5);", source);
        Assert.Contains("return global::LaraNet.Core.Http.Response.ValidationFailed(p0Missing);", source);

        // Record positional properties are covered; the nullable and value-type parameters are not.
        Assert.Contains("new string[] { \"Name\" },", source);
        Assert.Contains("if (p0.Name is null)", source);

        // A body that is not a form request gets no check.
        Assert.DoesNotContain("FormsController_Plain_body_RequiredMembers", source);
    }

    [Fact]
    public void GeneratorReadsTheNamingPolicyFromTheBodysJsonTypeInfo()
    {
        var (diagnostics, source) = RunGenerator("""
            using System.Collections.Generic;
            using System.Text.Json.Serialization;
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;

            public sealed record NamedForm(string Title) : IFormRequest
            {
                public Dictionary<string, string[]>? Validate() => null;
            }

            [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.KebabCaseLower)]
            [JsonSerializable(typeof(NamedForm))]
            public sealed partial class NamedJsonContext : JsonSerializerContext;

            public sealed class FormsController
            {
                [Post("/named")]
                public Response Named([FromBody] NamedForm form) => Response.Text("ok");
            }
            """, compile: false);

        Assert.Empty(diagnostics);
        Assert.Contains("static () => global::NamedJsonContext.Default.NamedForm.Options,", source);
    }

    private static (ImmutableArray<Diagnostic> Diagnostics, string Source) RunGenerator(string code, bool compile = true)
    {
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => MetadataReference.CreateFromFile(a.Location))
            .Append(MetadataReference.CreateFromFile(typeof(Response).Assembly.Location));
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create(
            "M62Forms",
            [CSharpSyntaxTree.ParseText(code, parseOptions)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var driver = CSharpGeneratorDriver.Create([new RouteDispatcherGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var source = string.Concat(driver.GetRunResult().GeneratedTrees.Select(static t => t.ToString()));

        // The generated code must compile. A test with a JsonSerializerContext passes compile: false, because the
        // JSON source generator does not run here and the context's Default property is missing.
        if (compile && !diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error))
        {
            var compileErrors = output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToList();
            Assert.True(compileErrors.Count == 0, string.Join(Environment.NewLine, compileErrors));
        }

        return (diagnostics, source);
    }
}

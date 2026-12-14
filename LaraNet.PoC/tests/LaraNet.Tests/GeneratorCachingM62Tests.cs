using LaraNet.Core.Http;
using LaraNet.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace LaraNet.Tests;

/// <summary>
/// The generator's models compare by value, and the source is built from models without positions, so an edit that
/// only changes or moves code inside a file (typing in an action body) does not re-emit the source. Diagnostics come
/// from a separate output that keeps positions, so they still point at the current code.
/// </summary>
public sealed class GeneratorCachingM62Tests
{
    private const string Controllers = """
        using System.Collections.Generic;
        using System.Text.Json.Serialization;
        using System.Threading;
        using System.Threading.Tasks;
        using LaraNet.Core.Auth;
        using LaraNet.Core.Http;
        using LaraNet.Core.Routing;

        public sealed class User { public int Id { get; set; } }
        public sealed class Issue { public int OwnerId { get; set; } }
        public sealed class IssueBinder : IRouteModelBinder<Issue, int>
        {
            public ValueTask<Issue?> BindAsync(int key, CancellationToken ct = default) => default;
        }
        public sealed class IssuePolicy : IResourcePolicy<User, Issue>
        {
            public PolicyResult Authorize(User user, Issue issue, string ability) => PolicyResult.Allow();
        }
        public sealed record IssueForm(string Title, string? Note) : IFormRequest
        {
            public Dictionary<string, string[]>? Validate() => null;
        }
        public sealed class Auth : IMiddleware
        {
            public ValueTask<Response> HandleAsync(Request request, NextMiddleware next) => next(request);
        }

        public sealed record IssueListQuery(string? Status, [FromQuery(InvalidMessage = "Bad limit.")] int? Limit, IssueState State = IssueState.Open) : IFormRequest
        {
            public Dictionary<string, string[]>? Validate() => null;
        }
        public enum IssueState { Open, Closed }

        [JsonSerializable(typeof(IssueForm))]
        public sealed partial class IssueJsonContext : JsonSerializerContext;

        public sealed class IssueController
        {
            [Put("/issues/{issue:int}")]
            [Middleware<Auth>]
            [Can<User>("update", nameof(issue))]
            public Response Update([FromBody] IssueForm form, Issue issue, [CurrentUser] User user) => Response.Text("BODY");

            [Get("/issues/{id:int}")]
            public Response Show(int id) => Response.Text("ok");

            [Get("/issues")]
            public Response Index([FromQuery] IssueListQuery query) => Response.Text("ok");

        }
        """;

    // LN004: the diagnostic must follow its method when lines are inserted above it.
    private const string Broken = """
        using LaraNet.Core.Http;
        using LaraNet.Core.Routing;

        public sealed class BrokenController
        {
            [Get("/broken")]
            public Response Broken(int missing) => Response.Text("ok");
        }
        """;

    [Fact]
    public void EditThatOnlyMovesCodeLeavesTheSourceCached()
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var controllers = CSharpSyntaxTree.ParseText(Controllers, parseOptions, path: "Controllers.cs");
        var other = CSharpSyntaxTree.ParseText("public static class Other { public static int Value => 1; }", parseOptions, path: "Other.cs");
        var broken = CSharpSyntaxTree.ParseText(Broken, parseOptions, path: "Broken.cs");
        var compilation = CSharpCompilation.Create(
            "M62Caching",
            [controllers, other, broken],
            AppDomain.CurrentDomain.GetAssemblies()
                .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(static a => MetadataReference.CreateFromFile(a.Location))
                .Append(MetadataReference.CreateFromFile(typeof(Response).Assembly.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new RouteDispatcherGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGenerators(compilation);
        var first = driver.GetRunResult().Results[0];
        Assert.Contains(first.Diagnostics, static d => d.Id == "LN004");
        // The [FromQuery] endpoint is generated, so its query model is part of what must stay cached.
        Assert.Contains(first.GeneratedSources, static s => s.SourceText.ToString().Contains("IssueController_Index", StringComparison.Ordinal));

        // Length-changing edits: another file, an action body, a line inserted above the endpoints, and a line
        // inserted above the method with a diagnostic. None of them changes what is generated.
        var edited = compilation
            .ReplaceSyntaxTree(other, other.WithChangedText(other.GetText().Replace(0, other.Length,
                "public static class Other { public static int Value => 12345; }")))
            .ReplaceSyntaxTree(controllers, CSharpSyntaxTree.ParseText(
                Controllers
                    .Replace("Response.Text(\"BODY\")", "Response.Text(\"a much longer body than before\")")
                    .Replace("public sealed class IssueController", "// a new comment line\npublic sealed class IssueController"),
                parseOptions, path: "Controllers.cs"))
            .ReplaceSyntaxTree(broken, CSharpSyntaxTree.ParseText("// one more line\n" + Broken, parseOptions, path: "Broken.cs"));
        driver = driver.RunGenerators(edited);
        var second = driver.GetRunResult().Results[0];

        // The models the source is built from are unchanged...
        var emitInputs = second.TrackedSteps[RouteDispatcherGenerator.TrackingNames.Combined].SelectMany(static s => s.Outputs).ToList();
        Assert.NotEmpty(emitInputs);
        Assert.All(emitInputs, static o => Assert.True(
            o.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged, $"Combined: {o.Reason}"));

        // ...so the output that adds the source is Cached. (The diagnostics output re-runs: it reads positions.)
        var sourceStep = second.TrackedOutputSteps.SelectMany(static kv => kv.Value)
            .Single(static s => s.Inputs.Any(static i => i.Source.Name == RouteDispatcherGenerator.TrackingNames.Combined));
        Assert.All(sourceStep.Outputs, static o => Assert.Equal(IncrementalStepRunReason.Cached, o.Reason));
        Assert.Equal(
            first.GeneratedSources.Select(static s => s.SourceText.ToString()),
            second.GeneratedSources.Select(static s => s.SourceText.ToString()));

        // The diagnostic moved down one line with its method.
        var before = first.Diagnostics.Single(static d => d.Id == "LN004").Location.GetLineSpan().StartLinePosition.Line;
        var after = second.Diagnostics.Single(static d => d.Id == "LN004").Location;
        Assert.Equal(before + 1, after.GetLineSpan().StartLinePosition.Line);
        Assert.True(after.IsInSource, "The diagnostic is reported in source, so #pragma applies to it.");
    }
}

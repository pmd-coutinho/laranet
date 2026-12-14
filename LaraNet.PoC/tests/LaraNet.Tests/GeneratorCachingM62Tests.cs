using LaraNet.Core.Http;
using LaraNet.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace LaraNet.Tests;

/// <summary>
/// The generator's models compare by value, so a rerun on an unchanged declaration reuses every step and does not
/// re-emit the source. (Query objects are not covered yet: their model is converted separately.)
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

    // LN004 in a file that is not edited: a diagnostic's Location stays equal while its file is unchanged.
    // (A diagnostic in an edited file re-runs that file's step, because a SourceLocation names its syntax tree.)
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
    public void RerunOnAnUnrelatedEditIsCached()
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

        // Edit another file, and an action body in the controller file: neither changes what is generated.
        var edited = compilation
            .ReplaceSyntaxTree(other, other.WithChangedText(other.GetText().Replace(0, other.Length,
                "public static class Other { public static int Value => 2; }")))
            .ReplaceSyntaxTree(controllers, controllers.WithChangedText(controllers.GetText().Replace(
                Controllers.IndexOf("BODY", StringComparison.Ordinal), 4, "EDIT")));
        driver = driver.RunGenerators(edited);
        var second = driver.GetRunResult().Results[0];

        foreach (var step in new[]
                 {
                     RouteDispatcherGenerator.TrackingNames.Endpoints,
                     RouteDispatcherGenerator.TrackingNames.JsonContexts,
                     RouteDispatcherGenerator.TrackingNames.ConventionServices,
                     RouteDispatcherGenerator.TrackingNames.Combined,
                 })
        {
            var outputs = second.TrackedSteps[step].SelectMany(static s => s.Outputs).ToList();
            Assert.NotEmpty(outputs);
            Assert.All(outputs, o => Assert.True(
                o.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged,
                $"{step}: {o.Reason} for {o.Value}"));
        }

        var sourceOutputs = second.TrackedOutputSteps.SelectMany(static kv => kv.Value).SelectMany(static s => s.Outputs).ToList();
        Assert.NotEmpty(sourceOutputs);
        Assert.All(sourceOutputs, static o => Assert.Equal(IncrementalStepRunReason.Cached, o.Reason));
        Assert.Equal(
            first.GeneratedSources.Select(static s => s.SourceText.ToString()),
            second.GeneratedSources.Select(static s => s.SourceText.ToString()));
    }
}

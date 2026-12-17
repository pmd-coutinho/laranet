using System.Collections.Immutable;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using LaraNet.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests;

/// <summary>M6: a route parameter renamed in one place must fail at build or startup with a fix-it message.</summary>
public sealed class RouteDiagnosticsM6Tests
{
    private const string Prelude = """
        using System.Threading;
        using System.Threading.Tasks;
        using LaraNet.Core.Http;
        using LaraNet.Core.Routing;
        public sealed class Issue { public int Id { get; set; } }
        public interface IIssues { }
        public sealed class IssueBinder : IRouteModelBinder<Issue, int>
        {
            public ValueTask<Issue?> BindAsync(int key, CancellationToken ct = default) => default;
        }
        """;

    [Fact]
    public void RenamedTemplateParameterIsABuildError()
    {
        var (diagnostics, _) = RunGenerator("""
            public sealed class IssueController
            {
                [Put("/issues/{issueId:int}")]
                public Response Update(int id, IIssues issues) => Response.Text("ok");
            }
            """);

        // One error, no follow-on LN005/LN007 for the same mistake.
        var error = Assert.Single(diagnostics);
        Assert.Equal("LN004", error.Id);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        var message = error.GetMessage();
        Assert.Contains("Parameter 'id' of type 'int' on 'IssueController.Update'", message);
        Assert.Contains("route parameters: {issueId}", message);
        Assert.Contains("Rename the parameter or the template segment", message);
        // The parameter itself is underlined, not the whole method.
        Assert.Equal("id", error.Location.SourceTree!.GetText().ToString(error.Location.SourceSpan));
    }

    [Fact]
    public void RenamedModelParameterIsAnErrorInsteadOfSilentlyResolvingFromDi()
    {
        var (diagnostics, source) = RunGenerator("""
            public sealed class IssueController
            {
                [Get("/issues/{id:int}")]
                public Response Show(Issue issue) => Response.Text("ok");
            }
            """);

        var warning = Assert.Single(diagnostics);
        Assert.Equal("LN005", warning.Id);
        Assert.Equal(DiagnosticSeverity.Error, warning.Severity);
        Assert.Equal(
            "Route parameter '{id}' in '/issues/{id:int}' is not bound by any parameter of 'IssueController.Show'. " +
            "'issue' (Issue) has a route model binder but would be resolved from DI instead. Rename the parameter to 'id' to bind it from the route, or rename the template segment.",
            warning.GetMessage());
        Assert.Contains("GetRequiredService<global::Issue>", source);
    }

    [Fact]
    public void RenamedModelIsAnErrorEvenWhenTheActionTakesTheRequest()
    {
        // The M6 developer's PUT action: a Request for the user, the body, then the renamed model.
        var (diagnostics, _) = RunGenerator("""
            public sealed class IssueController
            {
                [Put("/issues/{issue:int}")]
                public Response Update(Request request, [FromBody] Issue form, Issue issueId, IIssues issues) => Response.Text("ok");
            }
            """);

        var error = Assert.Single(diagnostics);
        Assert.Equal("LN005", error.Id);
        Assert.Contains("'issueId' (Issue) has a route model binder but would be resolved from DI instead. Rename the parameter to 'issue'", error.GetMessage());
    }

    [Fact]
    public void InterfaceTypedModelWithABinderIsCaughtToo()
    {
        var (diagnostics, _) = RunGenerator("""
            public interface IDocument { }
            public sealed class DocumentBinder : IRouteModelBinder<IDocument, int>
            {
                public ValueTask<IDocument?> BindAsync(int key, CancellationToken ct = default) => default;
            }
            public sealed class DocumentController
            {
                [Get("/documents/{id:int}")]
                public Response Show(IDocument document) => Response.Text("ok");
            }
            """);

        var error = Assert.Single(diagnostics);
        Assert.Equal("LN005", error.Id);
        Assert.Contains("'document' (IDocument) has a route model binder", error.GetMessage());
    }

    [Fact]
    public void ServiceAndRequestActionThatReadsTheRouteValueByHandIsAccepted()
    {
        // The review's false positive: a service parameter (no binder) plus a hand-read route value.
        var (diagnostics, _) = RunGenerator("""
            public sealed class AppDb { }
            public sealed class PageController
            {
                [Get("/pages/{slug}")]
                public Response ByHand(Request request, AppDb db) => Response.Text(request.RouteParam("slug")!);
            }
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void RouteValueNoParameterReadsIsOnlyAWarning()
    {
        // {tenant} may be read by middleware: a warning the developer can suppress, never a build break.
        var (diagnostics, _) = RunGenerator("""
            public sealed class TenantIssueController
            {
                [Get("/{tenant}/issues")]
                public Response Index(IIssues issues) => Response.Text("ok");
            }
            """);

        var warning = Assert.Single(diagnostics);
        Assert.Equal("LN007", warning.Id);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal(
            "Route parameter '{tenant}' in '/{tenant}/issues' is not bound by any parameter of 'TenantIssueController.Index'. " +
            "Add a parameter named 'tenant', take a Request parameter and read request.RouteParam(\"tenant\"), or suppress LN007 if middleware reads it.",
            warning.GetMessage());
    }

    [Fact]
    public void RouteAttributesThatBindDifferentlyAreRejected()
    {
        var (diagnostics, source) = RunGenerator("""
            public sealed class IssueController
            {
                [Get("/issues/{issue:int}")]
                [Get("/issues/by-slug/{issue}")]
                public Response Show(Issue issue) => Response.Text("ok");
            }
            """);

        var error = Assert.Single(diagnostics);
        Assert.Equal("LN008", error.Id);
        Assert.Contains("'IssueController.Show' bind its parameters differently ('/issues/{issue:int}' and '/issues/by-slug/{issue}')", error.GetMessage());
        Assert.DoesNotContain("/issues/by-slug/{issue}\", GeneratedDispatchers", source);
    }

    [Fact]
    public void RouteAttributesThatBindTheSameWayShareTheDispatcher()
    {
        var (diagnostics, source) = RunGenerator("""
            public sealed class IssueController
            {
                [Get("/issues/{id:int}")]
                [Get("/tickets/{id:int}")]
                public Response Show(int id) => Response.Text("ok");
            }
            """);

        Assert.Empty(diagnostics);
        Assert.Contains("\"/tickets/{id:int}\", GeneratedDispatchers.IssueController_Show", source);
    }

    [Fact]
    public void ProjectWithoutRoutesEmitsNoRegistry()
    {
        var (diagnostics, source) = RunGenerator("public sealed class NotAController { public Response Get() => Response.Text(\"x\"); }");

        Assert.Empty(diagnostics);
        Assert.DoesNotContain("GeneratedRouteRegistry", source);
    }

    [Fact]
    public void GeneratedTypesAreInternal()
    {
        var (_, source) = RunGenerator("""
            public sealed class IssueController { [Get("/issues")] public Response Index() => Response.Text("ok"); }
            """);

        Assert.Contains("internal static class GeneratedDispatchers", source);
        Assert.Contains("internal static class GeneratedRouteRegistry", source);
    }

    [Fact]
    public void MissingServiceRegistrationsFailAtStartupWithFixIts()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Application.Configure()
            .WithRoutes(routes => routes.Map(r => r.Get("/posts/{post}", GeneratedDispatchers.Phase2Controller_ShowBySlug)))
            .Build());

        Assert.Contains("GET /posts/{post} (Phase2Controller.ShowBySlug): parameter 'post' needs a route model binder", ex.Message);
        Assert.Contains("services.AddRouteModelBinder<TestPost, string, YourBinder>()", ex.Message);
        Assert.Contains("controller Phase2Controller is not registered. Call GeneratedRouteRegistry.RegisterControllers(services)", ex.Message);
    }

    [Fact]
    public void ActionThatReadsTheRequestCanLeaveRouteValuesUnbound()
    {
        var (diagnostics, _) = RunGenerator("""
            public sealed class IssueController
            {
                [Get("/issues/{id:int}")]
                public Response Show(Request request) => Response.Text(request.RouteParam("id")!);
            }
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ValidActionsEmitBindingMetadataAndSafeParsing()
    {
        var (diagnostics, source) = RunGenerator("""
            public sealed class IssueController
            {
                [Get("/issues/{id:int}")]
                public Response Show(int id, IIssues issues) => Response.Text("ok");

                [Get("/issues/{ISSUE:int}/raw")]
                public Task<Response> Raw(Issue issue, CancellationToken ct) => Task.FromResult(Response.Text("ok"));
            }
            """);

        Assert.Empty(diagnostics);
        Assert.Contains("[global::LaraNet.Core.Routing.RouteValueBinding(\"id\", \"IssueController.Show\", \"/issues/{id:int}\")]", source);
        Assert.Contains("[global::LaraNet.Core.Routing.RouteValueBinding(\"issue\", \"IssueController.Raw\", \"/issues/{ISSUE:int}/raw\", ModelType = typeof(global::Issue))]", source);
        Assert.Contains("if (!request.RouteValues.TryGetInt(\"id\", out var p0)) return new ValueTask<Response>(MissingModel);", source);
        Assert.Contains("if (!request.RouteValues.TryGetInt(\"issue\", out var p0Key)) return MissingModel;", source);
    }

    [Fact]
    public void OverloadedActionsAreRejectedInsteadOfSharingADispatcher()
    {
        var (diagnostics, source) = RunGenerator("""
            public sealed class IssueController
            {
                [Get("/issues")]
                public Response Show() => Response.Text("all");

                [Get("/issues/{id:int}")]
                public Response Show(int id) => Response.Text("one");
            }
            """);

        var error = Assert.Single(diagnostics);
        Assert.Equal("LN006", error.Id);
        Assert.Equal(
            "Action 'IssueController.Show(int)' would generate dispatcher 'GeneratedDispatchers.IssueController_Show', which already belongs to 'IssueController.Show()'. " +
            "Rename the controller class or the action; overloaded actions and same-named controllers are not supported.",
            error.GetMessage());
        Assert.DoesNotContain("\"/issues/{id:int}\", GeneratedDispatchers.IssueController_Show", source);
        Assert.Contains("\"/issues\", GeneratedDispatchers.IssueController_Show", source);
    }

    [Fact]
    public void SameNamedControllersInDifferentNamespacesAreRejected()
    {
        var (diagnostics, _) = RunGenerator("""
            namespace Admin { public sealed class UsersController { [Get("/admin/users")] public Response Index() => Response.Text("a"); } }
            namespace Api { public sealed class UsersController { [Get("/api/users")] public Response Index() => Response.Text("b"); } }
            """);

        var error = Assert.Single(diagnostics);
        Assert.Equal("LN006", error.Id);
        Assert.Contains("'Api.UsersController.Index()' would generate dispatcher 'GeneratedDispatchers.UsersController_Index', which already belongs to 'Admin.UsersController.Index()'", error.GetMessage());
    }

    [Fact]
    public void ExplicitMapWithRenamedParameterFailsAtStartup()
    {
        var router = new RadixRouter();

        var error = Assert.Throws<InvalidOperationException>(() =>
            router.Put("/items/{itemId:int}", GeneratedDispatchers.SampleGeneratedController_GetItem));

        Assert.Equal(
            "Route 'PUT /items/{itemId:int}' cannot bind 'id' for SampleGeneratedController.GetItem: it declares {itemId}. " +
            "The action reads '{id}' (its attribute template is '/items/{id:int}'). " +
            "Rename the route parameter to '{id}', or rename it in the action's attribute and parameter as well.",
            error.Message);
        Assert.Empty(router.Endpoints);
    }

    [Fact]
    public void ExplicitMapsThatSupplyTheValueAreAccepted()
    {
        var router = new RadixRouter();

        router.Prefix("api").Group(api => api.Get("things/{ID}", GeneratedDispatchers.SampleGeneratedController_GetItem));
        router.Get("/plain/{anything}", static (_, _) => ValueTask.FromResult(Response.Text("lambda")));

        Assert.Equal(2, router.Endpoints.Count);
        Assert.Throws<InvalidOperationException>(() =>
            router.Get("/none", GeneratedDispatchers.SampleGeneratedController_GetItem));
    }

    [Fact]
    public async Task UnparseableRouteValueOnAnUnconstrainedTemplateIs404Not500()
    {
        await using var app = Application.Configure()
            .WithServices(s =>
            {
                GeneratedRouteRegistry.RegisterControllers(s);
                s.AddScoped<ITestRepo, InMemoryTestRepo>();
            })
            .WithRoutes(r => r.Map(router => router.Get("/loose/{id}", GeneratedDispatchers.SampleGeneratedController_GetItem)))
            .Build();

        var miss = await app.Kernel.HandleAsync(Request.Create("GET", "/loose/abc"), CancellationToken.None);
        var overflow = await app.Kernel.HandleAsync(Request.Create("GET", "/loose/99999999999"), CancellationToken.None);
        var hit = await app.Kernel.HandleAsync(Request.Create("GET", "/loose/5"), CancellationToken.None);

        Assert.Equal(404, miss.StatusCode);
        Assert.Equal(404, overflow.StatusCode);
        Assert.Equal(200, hit.StatusCode);
    }

    [Fact]
    public async Task ExplicitMapKeepsTheActionsAttributeMiddleware()
    {
        // M6 round 2: an explicit map used to drop [Middleware<T>], letting anonymous writes reach the action.
        await using var app = Application.Configure()
            .WithServices(s =>
            {
                GeneratedRouteRegistry.RegisterControllers(s);
                s.AddScoped<ITestRepo, InMemoryTestRepo>();
            })
            .WithRoutes(r => r.Map(router => router.Post("/explicit-items", GeneratedDispatchers.SampleGeneratedController_CreateItem)))
            .Build();

        var denied = await app.Kernel.HandleAsync(
            Request.Create("POST", "/explicit-items", """{"title":"x"}""", new Dictionary<string, string> { ["X-Api-Key"] = "deny" }),
            CancellationToken.None);
        var allowed = await app.Kernel.HandleAsync(
            Request.Create("POST", "/explicit-items", """{"title":"x"}"""), CancellationToken.None);

        Assert.Equal(401, denied.StatusCode);
        Assert.Equal(201, allowed.StatusCode);
        Assert.Equal("ok", allowed.GetHeader("X-Auth"));
    }

    internal static (ImmutableArray<Diagnostic> Diagnostics, string Source) RunGenerator(string code)
    {
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => TestMetadataReferences.FromFile(a.Location))
            .Append(TestMetadataReferences.FromFile(typeof(Response).Assembly.Location));
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create(
            "M6Diagnostics",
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

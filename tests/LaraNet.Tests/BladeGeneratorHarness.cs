using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using LaraNet.Core.Views;
using LaraNet.Generators.Views;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace LaraNet.Tests;

/// <summary>Runs the Blade view generator in memory over templates given as strings.</summary>
internal static class BladeGeneratorHarness
{
    public const string Root = "/app/Views/";

    public static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Latest);

    public const string DefaultModels = """
        namespace LaraNet.Generated
        {
            public sealed class Item
            {
                public string Title { get; set; } = "";
                public int Count { get; set; }
                public Item? Child { get; set; }
            }
        }
        """;

    /// <param name="withTestTypes">Whether the test assembly is referenced, for its view models. It maps routes itself, so
    /// it turns LN110 off (see <see cref="RunWithoutTestTypes"/>).</param>
    public static CSharpCompilation Compilation(string csharp = DefaultModels, bool withTestTypes = true) => CSharpCompilation.Create(
        "BladeViews",
        [CSharpSyntaxTree.ParseText(csharp, ParseOptions, path: "/app/Models.cs")],
        AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location) && !IsApplication(a, withTestTypes))
            .Select(static a => MetadataReference.CreateFromFile(a.Location))
            .Append(MetadataReference.CreateFromFile(typeof(Template).Assembly.Location)),
        // Release, as published apps are: the generator writes UTF-8 literals. A Debug build writes string literals
        // for hot reload (BladeHotReloadM10Tests).
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable,
            optimizationLevel: OptimizationLevel.Release));

    // Assemblies that map routes (the PoC app, the tests): a compilation referencing one may take route names from it,
    // which turns LN110 off (BladeSemanticCheck.RouteNames).
    private static bool IsApplication(Assembly assembly, bool withTestTypes)
        => assembly.GetName().Name is not ("LaraNet.Core" or "LaraNet.Data")
            && !(withTestTypes && assembly == typeof(BladeGeneratorHarness).Assembly)
            && assembly.GetReferencedAssemblies().Any(static r => r.Name == "LaraNet.Core");

    /// <summary>The lang folder of the in-memory project (M14).</summary>
    public const string LangRoot = "/app/lang/";

    /// <summary>Templates by view name; a name ending in <c>.json</c> is a translation file under <see cref="LangRoot"/>
    /// (<c>en/messages.json</c>, <c>pt.json</c>).</summary>
    public static ImmutableArray<AdditionalText> Templates(params (string Name, string Text)[] templates)
        => [.. templates.Select(static t => (AdditionalText)(t.Name.EndsWith(".json", StringComparison.Ordinal)
            ? new InMemoryText(LangRoot + t.Name, t.Text)
            : new InMemoryText(Root + t.Name.Replace('.', '/') + ".blade.html", t.Text)))];

    public static GeneratorDriver Driver(ImmutableArray<AdditionalText> templates) => CSharpGeneratorDriver.Create(
        [new BladeViewGenerator().AsSourceGenerator()],
        additionalTexts: templates,
        parseOptions: ParseOptions,
        driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));

    /// <summary>Generator diagnostics and the errors of the compilation with the generated sources.</summary>
    public static Result Run(string csharp, params (string Name, string Text)[] templates) => Run(Compilation(csharp), templates);

    /// <summary><see cref="Run(string, ValueTuple{string, string}[])"/> without the test assembly referenced, so that
    /// the route names in <paramref name="csharp"/> are the only ones (LN110).</summary>
    public static Result RunWithoutTestTypes(string csharp, params (string Name, string Text)[] templates)
        => Run(Compilation(csharp, withTestTypes: false), templates);

    public static Result Run(CSharpCompilation compilation, params (string Name, string Text)[] templates)
    {
        var driver = Driver(Templates(templates)).RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);
        var compileErrors = output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray();
        var sources = driver.GetRunResult().Results[0].GeneratedSources.ToDictionary(static s => s.HintName, static s => s.SourceText.ToString());
        return new Result(generatorDiagnostics, compileErrors, sources);
    }

    public static Result Run(params (string Name, string Text)[] templates) => Run(DefaultModels, templates);

    /// <summary>Generates, compiles and loads the templates; fails the test on any diagnostic or compile error.</summary>
    public static Assembly Compile(string csharp, params (string Name, string Text)[] templates)
    {
        var compilation = Compilation(csharp);
        Driver(Templates(templates)).RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        Assert.Empty(diagnostics);
        using var stream = new MemoryStream();
        var emitted = output.Emit(stream);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error)));
        stream.Position = 0;
        return new AssemblyLoadContext("blade-views", isCollectible: true).LoadFromStream(stream);
    }

    public static Assembly Compile(params (string Name, string Text)[] templates) => Compile(DefaultModels, templates);

    /// <summary>A view of the compiled assembly, created with its model (or null for a view without one).</summary>
    public static Template View(Assembly assembly, string className, object? model)
        => (Template)Activator.CreateInstance(assembly.GetType("LaraNet.Generated." + className, throwOnError: true)!, [model])!;

    /// <summary>Compiles the templates and renders the view <c>page</c> with <paramref name="model"/>.</summary>
    public static string RenderPage(object? model, params (string Name, string Text)[] templates)
        => ViewRenderer.RenderToString(View(Compile(templates), "Views_Page", model));

    public sealed record Result(ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<Diagnostic> CompileErrors, Dictionary<string, string> Sources);

    public sealed class InMemoryText(string path, string text) : AdditionalText
    {
        public override string Path { get; } = path;

        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(text);
    }
}

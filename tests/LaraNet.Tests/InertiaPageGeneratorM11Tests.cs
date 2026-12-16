extern alias Sample;

using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using LaraNet.Core.Inertia;
using LaraNet.Generators.Inertia;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using Xunit.Abstractions;
using AppInertiaMiddleware = Sample::Publishing.App.App.Http.InertiaPages.AppInertiaMiddleware;

namespace LaraNet.Tests;

/// <summary>
/// M11: the Inertia page generator. It implements <see cref="IInertiaPage"/> for <c>[InertiaPage]</c> classes and
/// writes the TypeScript of their props; the publishing app's Vue pages import that file, so a renamed C# prop fails
/// <c>vue-tsc</c> (shown here against the real pages).
/// </summary>
public sealed class InertiaPageGeneratorM11Tests(ITestOutputHelper output)
{
    private static readonly CSharpParseOptions Parse = new(LanguageVersion.Latest);

    private static CSharpCompilation Compilation(string source) => CSharpCompilation.Create(
        "InertiaPages",
        [CSharpSyntaxTree.ParseText(source, Parse, path: "/app/Pages.cs")],
        AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => MetadataReference.CreateFromFile(a.Location)),
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    private sealed record Result(ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<Diagnostic> CompileErrors, Compilation Output, string? TypeScript);

    private static Result Run(string source) => Run(Compilation(source));

    private static Result Run(CSharpCompilation compilation, IEnumerable<AdditionalText>? additionalTexts = null)
    {
        CSharpGeneratorDriver.Create([new InertiaPageGenerator().AsSourceGenerator()], additionalTexts, parseOptions: Parse)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var errors = output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray();
        return new Result(diagnostics, errors, output, TypeScriptOf(output));
    }

    /// <summary>The value of the generated <c>InertiaTypeScript.Source</c> constant.</summary>
    private static string? TypeScriptOf(Compilation output)
    {
        foreach (var tree in output.SyntaxTrees)
        {
            if (!tree.FilePath.EndsWith("LaraNet.Inertia.TypeScript.g.cs", StringComparison.Ordinal))
                continue;
            var field = tree.GetRoot().DescendantNodes().OfType<VariableDeclaratorSyntax>().Single(static v => v.Identifier.Text == "Source");
            return ((LiteralExpressionSyntax)field.Initializer!.Value).Token.ValueText;
        }
        return null;
    }

    private const string Models = """
        using System;
        using System.Collections.Generic;
        using System.Text.Json.Serialization;
        using LaraNet.Core.Inertia;

        namespace Shop
        {
            [JsonConverter(typeof(JsonStringEnumConverter<Status>))]
            public enum Status { Draft, Live }

            public enum Level { Low, High }

            public sealed record Product(int Id, string Name, decimal? Price, Status Status, Level Level, Product? Parent);

            public sealed class Filters
            {
                [JsonPropertyName("q")] public string? Query { get; init; }
                [JsonIgnore] public string Secret { get; init; } = "";
                public string[] Tags { get; init; } = [];
                public Dictionary<string, int> Counts { get; init; } = new();
                public DateTimeOffset At { get; init; }
                public Guid Id { get; init; }
                public IReadOnlyList<int?> Ratings { get; init; } = [];
            }

            [InertiaPage("Products/Index")]
            public sealed partial class ProductsPage
            {
                public required IReadOnlyList<Product> Products { get; init; }
                public required Filters Filters { get; init; }
                public required DeferProp<List<Product>> Related { get; init; }
                public required OptionalProp<int> Total { get; init; }
                public required InertiaProp<string> Lazy { get; init; }
                public string? URLSlug { get; init; }
                public object? Anything { get; init; }
                public static string Ignored => "";
                private string Hidden => "";
            }

            [InertiaProps]
            public sealed partial class Pagination
            {
                public int Page { get; init; }
            }

            [InertiaSharedProps]
            public sealed partial class Shared
            {
                public required string AppName { get; init; }
            }

            [InertiaFlashData]
            public sealed class Flash
            {
                public string? Toast { get; init; }
            }
        }
        """;

    private const string ExpectedTypeScript = """
        // <laranet-inertia-types>
        // Generated by LaraNet from the C# Inertia models ([InertiaPage], [InertiaProps], [InertiaSharedProps],
        // [InertiaFlashData]). Do not edit: change the C# types and rebuild.
        import '@inertiajs/core'

        export interface Filters {
          q: string | null
          tags: string[]
          counts: Record<string, number>
          at: string
          id: string
          ratings: (number | null)[]
        }

        export interface Flash {
          toast?: string | null
        }

        export interface Pagination {
          page: number
        }

        export interface Product {
          id: number
          name: string
          price: number | null
          status: 'Draft' | 'Live'
          level: number
          parent: Product | null
        }

        /** The props of the 'Products/Index' page. */
        export interface ProductsPage {
          products: Product[]
          filters: Filters
          related?: Product[]
          total?: number
          lazy: string
          urlSlug: string | null
          anything: unknown | null
        }

        export interface Shared {
          appName: string
        }

        /** Each page component and the type of its props. */
        export interface InertiaPages {
          'Products/Index': ProductsPage
        }

        declare module '@inertiajs/core' {
          export interface InertiaConfig {
            sharedPageProps: Shared
            flashDataType: Flash
          }
        }
        // </laranet-inertia-types>

        """;

    [Fact]
    public void TypeScript_FollowsSystemTextJson()
    {
        var result = Run(Models);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.CompileErrors);
        Assert.Equal(ExpectedTypeScript.ReplaceLineEndings("\n"), result.TypeScript);
    }

    [Fact]
    public void GeneratedPage_AddsItsPropsInDeclarationOrder_UnderTheJsonNames()
    {
        var result = Run(Models);
        using var stream = new MemoryStream();
        var emitted = result.Output.Emit(stream);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        stream.Position = 0;
        var context = new AssemblyLoadContext("inertia-pages", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(stream);
            var type = assembly.GetType("Shop.ProductsPage", throwOnError: true)!;
            var page = (IInertiaPage)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
            Assert.Equal("Products/Index", page.InertiaComponent);
            var props = new InertiaProps();
            page.AddInertiaProps(props);
            Assert.Equal(["products", "filters", "related", "total", "lazy", "urlSlug", "anything"], props.Select(static p => p.Key));
            Assert.True(typeof(IInertiaProps).IsAssignableFrom(assembly.GetType("Shop.Shared")));
            Assert.False(typeof(IInertiaProps).IsAssignableFrom(assembly.GetType("Shop.Flash")));
            var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(static a => a.Key == InertiaPageGenerator.TypeScriptMetadataKey);
            Assert.Equal(result.TypeScript, metadata.Value);
        }
        finally
        {
            context.Unload();
        }
    }

    [Theory]
    [InlineData("[InertiaPage(\"A\")] public sealed class A { }", "LN120", "must be declared partial")]
    [InlineData("[InertiaPage(\"A\")] public sealed partial class A { } [InertiaPage(\"A\")] public sealed partial class B { }", "LN121", "rendered by both")]
    [InlineData("public partial class Outer { [InertiaPage(\"A\")] public sealed partial class A { } }", "LN122", "nested inside another type")]
    [InlineData("[InertiaPage(\"A\")] public sealed partial class A<T> { }", "LN122", "generic")]
    [InlineData("[InertiaPage(\"\")] public sealed partial class A { }", "LN122", "needs the component name")]
    [InlineData("[InertiaSharedProps] public sealed partial class A { } [InertiaSharedProps] public sealed partial class B { }", "LN123", "Only one class")]
    public void Diagnostics(string declarations, string id, string message)
    {
        var result = Run("using LaraNet.Core.Inertia;\nnamespace Shop {\n" + declarations + "\n}");
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(id, diagnostic.Id);
        Assert.Contains(message, diagnostic.GetMessage());
    }

    // ------------------------------------------------------------------------------------------ the publishing app

    private static string RepositoryPath(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LaraNet.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return Path.Combine([directory!.FullName, .. parts]);
    }

    private static readonly string AppDirectory = RepositoryPath("samples", "Publishing", "Publishing.App");
    private static readonly string TypesFile = Path.Combine(AppDirectory, "resources", "js", "types", "inertia.generated.d.ts");
    private static readonly string ModelsFile = Path.Combine(AppDirectory, "App", "Http", "InertiaPages", "InertiaPageModels.cs");
    private static readonly string ViewModelsFile = Path.Combine(AppDirectory, "App", "Http", "Views", "ViewModels.cs");

    [Fact]
    public void TheCommittedTypes_MatchTheAppsModels()
    {
        var embedded = typeof(AppInertiaMiddleware).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(static a => a.Key == InertiaPageGenerator.TypeScriptMetadataKey).Value;
        Assert.Equal(embedded, File.ReadAllText(TypesFile));
    }

    /// <summary>The TypeScript the generator writes for the app's page models after <paramref name="edit"/>.</summary>
    private static string AppTypeScript(Func<string, string> edit)
    {
        // The page models and the view models they use, compiled without the app assembly (which has them too).
        var compilation = CSharpCompilation.Create(
            "AppInertiaPages",
            [
                CSharpSyntaxTree.ParseText(edit(File.ReadAllText(ModelsFile)), Parse, path: ModelsFile),
                CSharpSyntaxTree.ParseText(File.ReadAllText(ViewModelsFile), Parse, path: ViewModelsFile),
                // The app's implicit usings.
                CSharpSyntaxTree.ParseText("global using System; global using System.Collections.Generic; global using System.Linq; global using System.Threading; global using System.Threading.Tasks;", Parse),
            ],
            AppDomain.CurrentDomain.GetAssemblies()
                .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location) && a != typeof(AppInertiaMiddleware).Assembly)
                .Select(static a => MetadataReference.CreateFromFile(a.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        // M14: the app's line files, for the TranslationKey union of its [ShareTranslations] prop.
        var lang = Directory.GetFiles(Path.Combine(AppDirectory, "lang"), "*.json", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(static f => (AdditionalText)new BladeGeneratorHarness.InMemoryText(f, File.ReadAllText(f)));
        var result = Run(compilation, lang);
        Assert.Empty(result.Diagnostics);
        return result.TypeScript!;
    }

    /// <summary>A fact that is reported as skipped (not passed) when <c>LARANET_SKIP_NODE_TESTS=1</c>.</summary>
    public sealed class NodeFactAttribute : FactAttribute
    {
        public NodeFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("LARANET_SKIP_NODE_TESTS") == "1")
                Skip = "LARANET_SKIP_NODE_TESTS=1: the vue-tsc check needs Node and samples/Publishing/Publishing.App/node_modules.";
        }
    }

    /// <summary>The node that runs vue-tsc: <c>LARANET_NODE</c>, or <c>node</c> on the PATH. The record pins Node 22.</summary>
    private static string Node => Environment.GetEnvironmentVariable("LARANET_NODE") ?? "node";

    [NodeFact]
    public void ARenamedProp_FailsVueTsc_OnThePagesThatReadIt()
    {
        var version = NodeVersion();
        output.WriteLine($"vue-tsc runs on {Node} {version}" + (version.StartsWith("v22.", StringComparison.Ordinal)
            ? "" : " (the pinned toolchain is Node 22: set LARANET_NODE to its node to match it)"));
        var nodeModules = Path.Combine(AppDirectory, "node_modules");
        Assert.True(Directory.Exists(Path.Combine(nodeModules, "vue-tsc")),
            $"The Vue pages' type check needs the npm packages: run `npm ci` in {AppDirectory} (Node 22), or set LARANET_SKIP_NODE_TESTS=1.");

        // Positive control: the generator's output for the unchanged models is the committed file, and it passes.
        var unchanged = AppTypeScript(static s => s);
        Assert.Equal(File.ReadAllText(TypesFile), unchanged);
        var (passed, passOutput) = VueTsc(nodeModules, unchanged);
        Assert.True(passed, passOutput);

        // HomePage.Framework renamed to Product: Home.vue still reads props.framework.
        var renamed = AppTypeScript(static s => ReplaceOnce(s, "public required string Framework { get; init; }", "public required string Product { get; init; }"));
        Assert.Contains("  product: string\n", renamed);
        var (failed, failedOutput) = VueTsc(nodeModules, renamed);
        Assert.False(failed, "vue-tsc accepted a page that reads a renamed prop:\n" + failedOutput);
        Assert.Contains("Home.vue", failedOutput);
        Assert.Contains("'framework' does not exist", failedOutput);

        // A changed prop type: Posts/Index reads stats.published as a number.
        var retyped = AppTypeScript(static s => ReplaceOnce(s, "public sealed record PostStats(int Published,", "public sealed record PostStats(string[] Published,"));
        var (retypedPassed, retypedOutput) = VueTsc(nodeModules, retyped);
        // M14: the page passes stats.published to transChoice, which takes a number, so the new type fails there.
        Assert.False(retypedPassed, "vue-tsc accepted a string[] count:\n" + retypedOutput);
        Assert.Contains("Index.vue", retypedOutput);
        var removed = AppTypeScript(static s => ReplaceOnce(s, "    public required bool CanPublish { get; init; }\n", ""));
        var (removedPassed, removedOutput) = VueTsc(nodeModules, removed);
        Assert.False(removedPassed);
        Assert.Contains("Edit.vue", removedOutput);
    }

    private static string ReplaceOnce(string text, string find, string replacement)
    {
        var normalized = text.ReplaceLineEndings("\n");
        Assert.Equal(1, CountOf(normalized, find));
        return normalized.Replace(find, replacement, StringComparison.Ordinal);
    }

    private static int CountOf(string text, string find)
    {
        var count = 0;
        for (var i = text.IndexOf(find, StringComparison.Ordinal); i >= 0; i = text.IndexOf(find, i + 1, StringComparison.Ordinal))
            count++;
        return count;
    }

    /// <summary>Copies the app's Vue sources with <paramref name="types"/> as the generated file and runs vue-tsc on them.</summary>
    private static (bool Passed, string Output) VueTsc(string nodeModules, string types)
    {
        var work = Directory.CreateTempSubdirectory("laranet-vue-tsc-").FullName;
        try
        {
            CopyDirectory(Path.Combine(AppDirectory, "resources"), Path.Combine(work, "resources"));
            File.Copy(Path.Combine(AppDirectory, "tsconfig.json"), Path.Combine(work, "tsconfig.json"));
            File.Copy(Path.Combine(AppDirectory, "vite.config.ts"), Path.Combine(work, "vite.config.ts"));
            File.WriteAllText(Path.Combine(work, "resources", "js", "types", "inertia.generated.d.ts"), types);
            Directory.CreateSymbolicLink(Path.Combine(work, "node_modules"), nodeModules);

            var start = new ProcessStartInfo(Node)
            {
                WorkingDirectory = work,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in new[] { Path.Combine(nodeModules, "vue-tsc", "bin", "vue-tsc.js"), "--noEmit", "-p", "tsconfig.json" })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            Assert.True(process.WaitForExit(TimeSpan.FromMinutes(3)), "vue-tsc did not finish");
            return (process.ExitCode == 0, stdout.Result + stderr.Result);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static string NodeVersion()
    {
        var start = new ProcessStartInfo(Node, "--version") { RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start)!;
        var version = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return version;
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var directory in Directory.GetDirectories(from))
            CopyDirectory(directory, Path.Combine(to, Path.GetFileName(directory)));
    }
}

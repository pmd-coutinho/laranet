using System.Runtime.Loader;
using LaraNet.Core.Views;
using Microsoft.CodeAnalysis;
using Xunit;
using static LaraNet.Tests.BladeGeneratorHarness;

namespace LaraNet.Tests;

/// <summary>
/// M10 phase 2, developer loop: under dotnet watch, the second edit of a template's text failed to apply ("The
/// assembly update failed") and the process then ignored every later change, because each edited "..."u8 literal
/// adds a data field. A Debug build now writes the text as string literals, which hot reload applies; Release keeps
/// the UTF-8 literals.
/// </summary>
public sealed class BladeHotReloadM10Tests
{
    private const string Template = "@model(string)\n<p class=\"a\" @checked(true)>Hello {{ Model }}</p>";

    private static (Dictionary<string, string> Sources, string Html) Generate(OptimizationLevel level)
    {
        var compilation = Compilation();
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(level));
        var driver = Driver(Templates(("page", Template))).RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        Assert.Empty(diagnostics);
        using var stream = new MemoryStream();
        var emitted = output.Emit(stream);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        stream.Position = 0;
        var assembly = new AssemblyLoadContext("hot-reload-" + level, isCollectible: true).LoadFromStream(stream);
        var sources = driver.GetRunResult().Results[0].GeneratedSources.ToDictionary(static s => s.HintName, static s => s.SourceText.ToString());
        return (sources, ViewRenderer.RenderToString(View(assembly, "Views_Page", "<you>")));
    }

    [Fact]
    public void DebugWritesStringLiterals_ReleaseWritesUtf8Literals_TheOutputIsTheSame()
    {
        var debug = Generate(OptimizationLevel.Debug);
        var release = Generate(OptimizationLevel.Release);
        var debugPage = debug.Sources["Views_Page.g.cs"];
        var releasePage = release.Sources["Views_Page.g.cs"];
        Assert.DoesNotContain("\"u8", debugPage);
        Assert.Contains("global::System.Text.Encoding.UTF8.GetBytes(\"<p class=\\\"a\\\" \")", debugPage);
        Assert.Contains("\"<p class=\\\"a\\\" \"u8", releasePage);
        Assert.Contains("WriteBooleanAttribute(\"checked\"u8", releasePage);
        Assert.Equal("<p class=\"a\" checked>Hello &lt;you&gt;</p>", release.Html);
        Assert.Equal(release.Html, debug.Html);
    }
}

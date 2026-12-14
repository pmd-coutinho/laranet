using LaraNet.Generators.Views;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using static LaraNet.Tests.BladeGeneratorHarness;

namespace LaraNet.Tests;

/// <summary>
/// M10: the view generator's steps compare by value. A C# edit leaves every template's source cached (only the
/// semantic check re-runs, with an unchanged result), and editing one template's body re-generates only that template.
/// </summary>
public sealed class BladeGeneratorCachingM10Tests
{
    private const string Layout = "<html>@yield('content')</html>";
    private const string Card = "@props(string title)\n<div>{{ title }}{{ Slot }}</div>";
    private const string Page = "@model(Item)\n@extends('layouts.app')\n@section('content')<x-card :title=\"Model.Title\">{{ Model.Count }}</x-card>@endsection";

    private static readonly (string, string)[] Templates =
    [
        ("layouts.app", Layout),
        ("components.card", Card),
        ("posts.show", Page),
    ];

    private static bool IsCached(IncrementalStepRunReason reason)
        => reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged;

    private static IEnumerable<(string View, IncrementalStepRunReason Reason)> Generated(GeneratorRunResult result)
        => result.TrackedSteps[BladeViewGenerator.TrackingNames.Generated]
            .SelectMany(static s => s.Outputs)
            .Select(static o => (View: ViewOf(o.Value), o.Reason));

    // The step values are internal records; their text starts with the path.
    private static string ViewOf(object value)
    {
        var text = value.ToString()!;
        foreach (var (name, _) in Templates)
        {
            if (text.Contains(name.Replace('.', '/') + ".blade.html", StringComparison.Ordinal))
                return name;
        }
        return text;
    }

    private static IEnumerable<IncrementalStepRunReason> SourceOutputs(GeneratorRunResult result)
        => result.TrackedOutputSteps.SelectMany(static kv => kv.Value).SelectMany(static s => s.Outputs).Select(static o => o.Reason);

    [Fact]
    public void ACSharpEditLeavesEveryTemplateCached()
    {
        var compilation = Compilation();
        var driver = Driver(BladeGeneratorHarness.Templates(Templates)).RunGenerators(compilation);
        var first = driver.GetRunResult().Results[0];
        Assert.Empty(first.Diagnostics);
        Assert.Equal(3, first.GeneratedSources.Length);

        var models = compilation.SyntaxTrees.Single();
        var edited = compilation.ReplaceSyntaxTree(models, CSharpSyntaxTree.ParseText(
            "// an edit that moves every line down\n" + DefaultModels + "\npublic static class Other { public static int Value => 2; }",
            BladeGeneratorHarness.ParseOptions, path: models.FilePath));
        driver = driver.RunGenerators(edited);
        var second = driver.GetRunResult().Results[0];

        Assert.All(Generated(second), static g => Assert.True(IsCached(g.Reason), $"{g.View}: {g.Reason}"));
        // The check re-binds the classes against the new compilation and finds the same (no) diagnostics.
        Assert.All(second.TrackedSteps[BladeViewGenerator.TrackingNames.SemanticCheck].SelectMany(static s => s.Outputs),
            static o => Assert.Equal(IncrementalStepRunReason.Unchanged, o.Reason));
        Assert.All(SourceOutputs(second), static r => Assert.Equal(IncrementalStepRunReason.Cached, r));
        Assert.Equal(
            first.GeneratedSources.Select(static s => s.SourceText.ToString()),
            second.GeneratedSources.Select(static s => s.SourceText.ToString()));
    }

    [Fact]
    public void EditingOneTemplateBodyRegeneratesOnlyThatTemplate()
    {
        var compilation = Compilation();
        var texts = BladeGeneratorHarness.Templates(Templates);
        var driver = Driver(texts).RunGenerators(compilation);
        var first = driver.GetRunResult().Results[0];

        var page = texts.Single(static t => t.Path.EndsWith("posts/show.blade.html", StringComparison.Ordinal));
        var editedPage = new InMemoryText(page.Path, Page.Replace("{{ Model.Count }}", "Count: {{ Model.Count + 1 }}"));
        driver = driver.ReplaceAdditionalText(page, editedPage).RunGenerators(compilation);
        var second = driver.GetRunResult().Results[0];

        // The signatures (names, models, props) did not change...
        Assert.All(second.TrackedSteps[BladeViewGenerator.TrackingNames.Signatures].SelectMany(static s => s.Outputs),
            static o => Assert.True(IsCached(o.Reason), o.Reason.ToString()));
        // ...so the layout and the component are not generated again.
        var generated = Generated(second).ToList();
        Assert.Equal(3, generated.Count);
        Assert.All(generated.Where(static g => g.View != "posts.show"), static g => Assert.True(IsCached(g.Reason), $"{g.View}: {g.Reason}"));
        Assert.Equal(IncrementalStepRunReason.Modified, generated.Single(static g => g.View == "posts.show").Reason);
        Assert.Equal(2, SourceOutputs(second).Count(static r => r == IncrementalStepRunReason.Cached));
        Assert.Contains("Model.Count + 1", second.GeneratedSources.Single(static s => s.HintName.StartsWith("Views_Posts_Show", StringComparison.Ordinal)).SourceText.ToString());
        Assert.Equal(
            first.GeneratedSources.Where(static s => !s.HintName.StartsWith("Views_Posts_Show", StringComparison.Ordinal)).Select(static s => s.SourceText.ToString()),
            second.GeneratedSources.Where(static s => !s.HintName.StartsWith("Views_Posts_Show", StringComparison.Ordinal)).Select(static s => s.SourceText.ToString()));
    }

    [Fact]
    public void ChangingAComponentsPropsRegeneratesItsCallers()
    {
        var compilation = Compilation();
        var texts = BladeGeneratorHarness.Templates(Templates);
        var driver = Driver(texts).RunGenerators(compilation);

        var card = texts.Single(static t => t.Path.EndsWith("components/card.blade.html", StringComparison.Ordinal));
        driver = driver.ReplaceAdditionalText(card, new InMemoryText(card.Path, Card.Replace("string title", "string title, int size")))
            .RunGenerators(compilation);
        var second = driver.GetRunResult().Results[0];

        // The page now misses the required prop 'size': the caller is checked against the new signature.
        var error = Assert.Single(second.Diagnostics);
        Assert.Equal("LN105", error.Id);
        Assert.EndsWith("posts/show.blade.html", error.Location.GetLineSpan().Path, StringComparison.Ordinal);
    }
}

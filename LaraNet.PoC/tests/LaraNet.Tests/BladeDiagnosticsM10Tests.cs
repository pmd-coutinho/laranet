using Microsoft.CodeAnalysis;
using Xunit;
using static LaraNet.Tests.BladeGeneratorHarness;

namespace LaraNet.Tests;

/// <summary>
/// M10: a template mistake fails the build with a LaraNet diagnostic at the template's file, line and column, and
/// a C# error inside a template expression is reported by the compiler at the template through #line.
/// </summary>
public sealed class BladeDiagnosticsM10Tests
{
    /// <summary>The single error, its id and its 1-based line and column in the template.</summary>
    private static Diagnostic Single(Result result, string id, string template, int line, int column)
    {
        var error = Assert.Single(result.Diagnostics);
        Assert.Equal(id, error.Id);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        var span = error.Location.GetLineSpan();
        Assert.Equal(Root + template.Replace('.', '/') + ".blade.html", span.Path);
        Assert.Equal((line, column), (span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1));
        // The template with the error is emitted as a stub, so the compiler adds nothing.
        Assert.Empty(result.CompileErrors);
        return error;
    }

    [Fact]
    public void UnclosedEcho()
    {
        var error = Single(Run(("page", "<p>\n  {{ Model\n</p>")), "LN100", "page", 2, 3);
        Assert.Contains("not closed", error.GetMessage());
    }

    [Fact]
    public void UnclosedBlock()
    {
        var error = Single(Run(("page", "<ul>\n@foreach (var i in new[] { 1 })\n<li>{{ i }}</li>\n</ul>")), "LN100", "page", 2, 1);
        Assert.Equal("@foreach is not closed", error.GetMessage());
    }

    [Fact]
    public void StrayClosingDirective()
        => Single(Run(("page", "<p>a</p>\n  @endif\n")), "LN100", "page", 2, 3);

    [Fact]
    public void MalformedForeachHeader()
        => Single(Run(("page", "@foreach ($posts as $post)\n@endforeach")), "LN100", "page", 1, 11);

    [Fact]
    public void UnknownDirective()
    {
        var error = Single(Run(("page", "<p>\n   @foo(1)</p>")), "LN101", "page", 2, 4);
        Assert.Contains("Unknown directive '@foo'", error.GetMessage());
    }

    [Fact]
    public void BladeDirectiveLeftForPhaseTwo()
    {
        var error = Single(Run(("page", "<form>@csrf</form>")), "LN101", "page", 1, 7);
        Assert.Contains("second phase of M10", error.GetMessage());
    }

    [Fact]
    public void UnknownView()
    {
        var error = Single(Run(("page", "<div>\n@include('partials.missing')</div>")), "LN102", "page", 2, 10);
        Assert.Contains("Unknown view 'partials.missing'", error.GetMessage());
    }

    [Fact]
    public void UnknownLayout()
        => Single(Run(("page", "@extends('layouts.nope')\n@section('content')<p>x</p>@endsection")), "LN102", "page", 1, 10);

    [Fact]
    public void UnknownComponent()
    {
        var error = Single(Run(("page", "<div>\n  <x-missing class=\"a\" /></div>")), "LN103", "page", 2, 4);
        Assert.Contains("components/missing.blade.html", error.GetMessage());
    }

    [Fact]
    public void UnknownModelMember()
    {
        var error = Single(Run(("page", "@model(Item)\n<p>{{ Model.Titel }}</p>")), "LN104", "page", 2, 13);
        Assert.Contains("'Item' does not contain a definition for 'Titel'", error.GetMessage());
    }

    [Fact]
    public void UnknownMemberOfALoopVariableAndANestedModelMember()
    {
        var result = Run(("page", "@model(Item)\n@foreach (var c in new[] { Model })\n{{ c.Child?.Nope }}\n@endforeach"));
        Single(result, "LN104", "page", 3, 13);
    }

    [Fact]
    public void MembersOfPartialTypesAreLeftToTheCompiler()
    {
        // Another generator (here, none) may add Default: the compiler reports it, still at the template.
        var result = Run(DefaultModels + "\nnamespace LaraNet.Generated { public partial class Ctx { } }", ("page", "<p>{{ Ctx.Default }}</p>"));
        Assert.Empty(result.Diagnostics);
        var error = Assert.Single(result.CompileErrors);
        Assert.Equal("CS0117", error.Id);
        var span = error.Location.GetMappedLineSpan();
        Assert.Equal(Root + "page.blade.html", span.Path);
        // The compiler underlines "Default".
        Assert.Equal((1, 11), (span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1));
    }

    [Fact]
    public void MissingRequiredProp()
    {
        var result = Run(
            ("components.card", "@props(string title)\n<div>{{ title }}</div>"),
            ("page", "<main>\n  <x-card /></main>"));
        var error = Single(result, "LN105", "page", 2, 4);
        Assert.Contains("requires the prop 'title'", error.GetMessage());
    }

    [Fact]
    public void StaticValueForANonStringProp()
    {
        var result = Run(
            ("components.counter", "@props(int count)\n{{ count }}"),
            ("page", "<x-counter count=\"5\" />"));
        var error = Single(result, "LN105", "page", 1, 12);
        Assert.Contains("write :count=\"...\"", error.GetMessage());
    }

    [Fact]
    public void UnknownSlot()
    {
        var result = Run(
            ("components.panel", "<div>{{ Slot }}</div>"),
            ("page", "<x-panel>\n    <x-slot:footer>f</x-slot>\n</x-panel>"));
        var error = Single(result, "LN105", "page", 2, 13);
        Assert.Contains("no slot named 'footer'", error.GetMessage());
    }

    [Fact]
    public void ContentOutsideSectionsOfAnExtendingView()
    {
        var result = Run(
            ("layouts.app", "<body>@yield('content')</body>"),
            ("page", "@extends('layouts.app')\n\n  <p>lost</p>\n@section('content')<p>ok</p>@endsection"));
        var error = Single(result, "LN106", "page", 3, 3);
        Assert.Contains("only @section and @push blocks are rendered", error.GetMessage());
    }

    [Fact]
    public void PropsInAView()
        => Single(Run(("page", "@props(string a)\n<p></p>")), "LN106", "page", 1, 1);

    [Fact]
    public void ParentOutsideASection()
        => Single(Run(("page", "<p>\n @parent</p>")), "LN106", "page", 2, 2);

    [Fact]
    public void TwoTemplatesWithTheSameClassName()
    {
        var result = Run(("post-card", "a"), ("post_card", "b"));
        Assert.Equal(2, result.Diagnostics.Length);
        Assert.All(result.Diagnostics, static d => Assert.Equal("LN107", d.Id));
        Assert.Empty(result.CompileErrors);
    }

    [Fact]
    public void UnknownModelType()
    {
        var error = Single(Run(("page", "@model(Models.Missing)\n<p>{{ Model }}</p>")), "LN108", "page", 1, 8);
        Assert.Contains("Add @use(Namespace)", error.GetMessage());
    }

    [Fact]
    public void CSharpErrorsInExpressionsArePointedAtTheTemplate()
    {
        var result = Run(("page", "@model(Item)\n<ul>\n  <li>{{ Model.Count * \"x\" }}</li>\n</ul>"));
        Assert.Empty(result.Diagnostics);
        var error = Assert.Single(result.CompileErrors);
        Assert.Equal("CS0019", error.Id);
        var span = error.Location.GetMappedLineSpan();
        Assert.Equal(Root + "page.blade.html", span.Path);
        Assert.Equal((3, 10), (span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1));
    }

    [Fact]
    public void CSharpErrorsInDirectiveArgumentsArePointedAtTheTemplate()
    {
        var result = Run(("page", "@model(Item)\n@if (Model.Count)\nx\n@endif"));
        var error = Assert.Single(result.CompileErrors);
        Assert.Equal("CS0029", error.Id);
        var span = error.Location.GetMappedLineSpan();
        Assert.Equal((2, 6), (span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1));
    }

    [Fact]
    public void JsonWithoutMetadataExplainsTheFix()
    {
        var result = Run(("page", "@model(Item)\n<script>var x = @json(Model);</script>"));
        Assert.Empty(result.Diagnostics);
        var error = Assert.Single(result.CompileErrors);
        Assert.Equal("CS0619", error.Id);
        Assert.Contains("@json(value, AppJsonContext.Default.TypeName)", error.GetMessage());
        Assert.Equal(2, error.Location.GetMappedLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void IncompatibleModelForAnIncludeIsReportedAtTheInclude()
    {
        var result = Run(
            ("partials.row", "@model(int)\n<li>{{ Model }}</li>"),
            ("page", "@model(Item)\n<ul>\n@include('partials.row', Model.Title)\n</ul>"));
        var error = Assert.Single(result.CompileErrors);
        Assert.Equal("CS1503", error.Id);
        var span = error.Location.GetMappedLineSpan();
        Assert.Equal((3, 26), (span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1));
    }

    [Fact]
    public void ALayoutWithAModelReceivesTheViewsModelAndAMismatchIsReportedAtExtends()
    {
        var result = Run(
            ("layouts.app", "@model(int)\n<b>{{ Model }}</b>@yield('content')"),
            ("page", "@model(Item)\n\n@extends('layouts.app')\n@section('content')<p>x</p>@endsection"));
        Assert.Empty(result.Diagnostics);
        var error = Assert.Single(result.CompileErrors);
        Assert.Equal("CS1503", error.Id);
        Assert.Equal((3, 10), (error.Location.GetMappedLineSpan().StartLinePosition.Line + 1, error.Location.GetMappedLineSpan().StartLinePosition.Character + 1));
    }

    [Fact]
    public void ValidTemplatesProduceNoDiagnostics()
    {
        var result = Run(
            ("layouts.app", "<title>@yield('title', \"x\")</title>@yield('content')@stack('scripts')"),
            ("components.badge", "@props(string label, int count = 0)\n<span {{ Attributes }}>{{ label }} {{ count }}</span>"),
            ("page", "@model(Item)\n@extends('layouts.app')\n@section('content')<x-badge label=\"a {{ Model.Title }}\" :count=\"Model.Count\" id=\"b\" />@endsection"));
        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.CompileErrors);
    }
}

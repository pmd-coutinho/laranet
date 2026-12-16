using LaraNet.Core.Views;
using Microsoft.CodeAnalysis;
using Xunit;
using static LaraNet.Tests.BladeGeneratorHarness;

namespace LaraNet.Tests;

/// <summary>
/// M10 phase 1 re-review (the "Verification" section of docs/evidence/m10-review/phase1-findings.md): one regression
/// test per new finding, each built from the reviewer's scenario.
/// </summary>
public sealed class BladeReviewVerificationM10Tests
{
    private const string Attack = "a onmouseover=alert(1) b";
    private const string EncodedJson = "&quot;a onmouseover=alert(1) b&quot;";

    /// <summary>All generator diagnostics are LN109, there are <paramref name="count"/>, and the compiler adds none.</summary>
    private static IReadOnlyList<Diagnostic> Unsafe(Result result, int count = 1)
    {
        Assert.Equal(count, result.Diagnostics.Length);
        Assert.All(result.Diagnostics, static d => Assert.Equal("LN109", d.Id));
        Assert.Empty(result.CompileErrors);
        return result.Diagnostics;
    }

    private static (int Line, int Column) Position(Diagnostic diagnostic)
    {
        var span = diagnostic.Location.GetLineSpan();
        return (span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1);
    }

    private static void AssertNoBreakout(string html)
    {
        Assert.Contains(EncodedJson, html);
        Assert.DoesNotContain("\"a onmouseover", html);
        Assert.DoesNotContain("'a onmouseover", html);
        Assert.DoesNotContain("=a onmouseover", html);
    }

    // ------------------------------------------------------------------------------------------ N1: the reviewer's rows

    [Fact]
    public void N1_YieldInAQuotedAttributeEncodesTheSectionsJson()
        => Assert.Equal("<body x-data=\"{ name: " + EncodedJson + " }\">x</body>", RenderPage(Attack,
            ("layouts.l", "<body x-data=\"@yield('alpine')\">x</body>"),
            ("page", "@model(string)\n@extends('layouts.l')\n@section('alpine'){ name: @json(Model) }@endsection")));

    [Fact]
    public void N1_IncludeInAQuotedAttributeEncodesThePartialsJson()
        => Assert.Equal("<div x-data=\"{ name: " + EncodedJson + " }\">x</div>", RenderPage(Attack,
            ("partials.data", "@model(string)\n{ name: @json(Model) }"),
            ("page", "@model(string)\n<div x-data=\"@include('partials.data')\">x</div>")));

    [Fact]
    public void N1_SlotInAQuotedAttributeEncodesTheCallersJson()
        => Assert.Equal("<div x-data=\"{ name: " + EncodedJson + " }\">x</div>", RenderPage(Attack,
            ("components.c", "<div x-data=\"{{ Slot }}\">x</div>"),
            ("page", "@model(string)\n<x-c>{ name: @json(Model) }</x-c>")));

    [Fact]
    public void N1_StackInAnAttributeIsABuildError()
    {
        var error = Unsafe(Run(("page", "@model(string)\n<div x-data=\"@stack('d')\">x</div>\n@push('d'){ n: @json(Model) }@endpush")))[0];
        Assert.Equal((2, 14), Position(error));
        Assert.Contains("@stack", error.GetMessage());
    }

    [Fact]
    public void N1_YieldBetweenAttributesOrAsAnUnquotedValueIsABuildError()
    {
        var errors = Unsafe(Run(
            ("layouts.l", "<div @yield('attrs')>x</div><p class=@yield('cls')>y</p>"),
            ("page", "@model(string)\n@extends('layouts.l')\n@section('attrs'){{ Model }}@endsection\n@section('cls'){{ Model }}@endsection")), count: 2);
        Assert.Equal((1, 6), Position(errors[0]));
        Assert.Equal((1, 38), Position(errors[1]));
    }

    // ------------------------------------------------------------------------------------------ N1: every construct in every tag context

    public static TheoryData<string, string> QuotedAttributes => new()
    {
        { "yield", "<i title=\"@yield('s')\"></i>" },
        { "yield", "<i title='@yield('s')'></i>" },
        { "show", "<i title=\"@section('s'){ n: @json(Model) }@show\"></i>" },
        { "include", "<i title=\"@include('partials.p')\"></i>" },
        { "include", "<i title='@include('partials.p')'></i>" },
        { "slot", "<x-c>{ n: @json(Model) }</x-c>" },
        { "slot", "<x-sq>{ n: @json(Model) }</x-sq>" },
    };

    [Theory]
    [MemberData(nameof(QuotedAttributes))]
    public void N1_InsertedMarkupInAQuotedAttributeIsEncoded(string construct, string body)
    {
        var page = construct == "yield"
            ? $"@model(string)\n@extends('layouts.q')\n@section('s'){{ n: @json(Model) }}@endsection"
            : "@model(string)\n" + body;
        var html = RenderPage(Attack,
            ("layouts.q", "@model(string)\n" + body),
            ("partials.p", "@model(string)\n{ n: @json(Model) }"),
            ("components.c", "<i title=\"{{ Slot }}\"></i>"),
            ("components.sq", "<i title='{{ Slot }}'></i>"),
            ("page", page));
        AssertNoBreakout(html);
    }

    [Theory]
    [InlineData("<i @yield('s')></i>")]
    [InlineData("<i title=@yield('s')></i>")]
    [InlineData("<i @include('partials.p')></i>")]
    [InlineData("<i title=@include('partials.p')></i>")]
    [InlineData("<i @stack('s')></i>")]
    [InlineData("<i title=@stack('s')></i>")]
    [InlineData("<i title=\"@stack('s')\"></i>")]
    [InlineData("<i title='@stack('s')'></i>")]
    [InlineData("<i @section('s')x@show></i>")]
    [InlineData("<i title=@section('s')x@show></i>")]
    [InlineData("<i title={{ Slot }}></i>")]
    [InlineData("<i title=\"<x-c />\"></i>")]
    [InlineData("<i <x-c />></i>")]
    public void N1_InsertedMarkupBetweenAttributesOrUnquotedIsABuildError(string template)
    {
        var result = Run(
            ("partials.p", "x"),
            ("components.c", "x"),
            ("components.t", template));
        var error = Unsafe(result)[0];
        Assert.EndsWith("components/t.blade.html", error.Location.GetLineSpan().Path);
    }

    [Fact]
    public void N1_ASlotBetweenAttributesDoesNotCompile()
    {
        // Between attributes {{ }} only accepts an AttributeBag (M1), so a slot there is a compile error.
        var result = Run(("components.c", "<i {{ Slot }}></i>"), ("page", "<x-c>a</x-c>"));
        Assert.Empty(result.Diagnostics);
        Assert.Equal("CS0619", Assert.Single(result.CompileErrors).Id);
    }

    [Fact]
    public void N1_AnAttributeBagCannotBeWrittenIntoAnAttributeThroughASlot()
    {
        var view = View(Compile(
            ("components.c", "<i title=\"{{ Slot }}\"></i>"),
            ("components.b", "<b {{ Attributes }}></b>"),
            ("page", "<x-c><x-b data-x=\"1\" /></x-c>")), "Views_Page", null);
        var error = Assert.Throws<InvalidOperationException>(() => ViewRenderer.RenderToString(view));
        Assert.Contains("inside an attribute value", error.Message);
    }

    [Theory]
    [InlineData("@section('s')<i title=\"@endsection", "@section")]
    [InlineData("@push('s')<i @endpush", "@push")]
    [InlineData("<x-c><i title=\"</x-c>", "<x-c>")]
    public void N1_ABodyThatEndsInsideATagIsABuildError(string body, string what)
    {
        var error = Unsafe(Run(("components.c", "{{ Slot }}"), ("page", body + "\n@stack('s')")))[0];
        Assert.Contains($"The {what} content ends", error.GetMessage());
    }

    [Fact]
    public void N1_ATemplateThatEndsInsideATagIsABuildError()
    {
        var error = Unsafe(Run(("partials.open", "<div x-data=\""), ("page", "@include('partials.open'){ n: 1 }\">")))[0];
        Assert.EndsWith("partials/open.blade.html", error.Location.GetLineSpan().Path);
        Assert.Contains("The template ends in an attribute value", error.GetMessage());
    }

    [Fact]
    public void N1_SectionAndSlotBodiesAreTrackedAsText()
    {
        // The body of a slot written inside a tag of the caller starts in text, so its @json is plain JSON in a
        // script, and its own quoted attribute is still encoded.
        var html = RenderPage(Attack,
            ("components.c", "<div>{{ Slot }}</div>"),
            ("page", "@model(string)\n<x-c><script>var n = @json(Model);</script><i title=\"@json(Model)\"></i></x-c>"));
        Assert.Equal("<div><script>var n = \"a onmouseover=alert(1) b\";</script><i title=\"" + EncodedJson + "\"></i></div>", html);
    }

    // ------------------------------------------------------------------------------------------ N2: comment states

    [Theory]
    [InlineData("<!--><div x-data=\"{ n: @json(Model) }\">1</div>")]
    [InlineData("<!---><div x-data=\"{ n: @json(Model) }\">1</div>")]
    [InlineData("<!-- a --!><div x-data=\"{ n: @json(Model) }\">2</div><!-- -->")]
    public void N2_AbruptlyClosedCommentsEndTheComment(string template)
        => AssertNoBreakout(RenderPage(Attack, ("page", "@model(string)\n" + template)));

    [Fact]
    public void N2_JsonInsideARealCommentIsStillPlain()
        => Assert.Equal("<!-- \"a onmouseover=alert(1) b\" -->", RenderPage(Attack, ("page", "@model(string)\n<!-- @json(Model) -->")));

    // ------------------------------------------------------------------------------------------ N3: script types

    [Theory]
    [InlineData("text/x-template")]
    [InlineData("text/html")]
    [InlineData("TEXT/X-TEMPLATE")]
    public void N3_AScriptThatHoldsMarkupIsTrackedAsHtml(string type)
        => AssertNoBreakout(RenderPage(Attack, ("page",
            $"@model(string)\n<script type=\"{type}\"><div x-data=\"@json(Model)\"></div></script>")));

    [Theory]
    [InlineData("<script>")]
    [InlineData("<script type=\"module\">")]
    [InlineData("<script type=\"text/javascript\">")]
    [InlineData("<script type='application/json'>")]
    public void N3_JavaScriptAndJsonScriptsKeepPlainJson(string open)
        => Assert.Equal(open + "var n = \"a onmouseover=alert(1) b\";</script>",
            RenderPage(Attack, ("page", "@model(string)\n" + open + "var n = @json(Model);</script>")));

    // ------------------------------------------------------------------------------------------ N4: branches

    [Fact]
    public void N4_BranchesThatEndInDifferentContextsAreABuildError()
    {
        var error = Unsafe(Run(("page", "@model(string)\n@if (true)<div x-data=\"@else<p>@endif{ n: @json(Model) }\">x</div>")))[0];
        Assert.Equal((2, 32), Position(error));
        Assert.Contains("branches of @if", error.GetMessage());
    }

    [Fact]
    public void N4_AnIfWithoutElseMustEndWhereItStarted()
        => Unsafe(Run(("page", "@model(string)\n@if (true)<div title=\"@endif{{ Model }}\">")));

    [Fact]
    public void N4_ALoopBodyMustEndWhereItStarted()
        => Unsafe(Run(("page", "@foreach (var i in new[] { 1 })<div title=\"@endforeach\">")));

    [Fact]
    public void N4_EachBranchStartsFromTheContextBeforeTheIf()
    {
        // The @else branch starts inside the tag, like the @if branch, so its @json is in the quoted attribute.
        var html = RenderPage(Attack, ("page", "@model(string)\n<i @if (false) a=\"1\" @else b=\"@json(Model)\" @endif></i>"));
        Assert.Equal("<i  b=\"" + EncodedJson + "\" ></i>", html);
    }

    [Fact]
    public void N4_ConditionalAttributesStillCompile()
        => Assert.Equal("<input  checked >", RenderPage(null, ("page", "<input @if (true) checked @endif>")));
}

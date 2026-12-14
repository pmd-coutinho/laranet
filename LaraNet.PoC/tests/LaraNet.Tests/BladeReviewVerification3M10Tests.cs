using Xunit;
using static LaraNet.Tests.BladeGeneratorHarness;

namespace LaraNet.Tests;

/// <summary>
/// M10 phase 1, third re-review ("Verification 3" in docs/evidence/m10-review/phase1-findings.md): stacks and pushes
/// reached from content inserted into an attribute, and <c>@parent</c> written inside an attribute (found by
/// <see cref="BladeAttributeMatrixM10Tests"/>). The property matrix covers these too; these are the exact scenarios.
/// </summary>
public sealed class BladeReviewVerification3M10Tests
{
    private const string Attack = "a onmouseover=alert(1) b";

    // ------------------------------------------------------------------------------------------ V3-1

    [Fact]
    public void V3_1_AStackInASectionYieldedIntoAnAttributeThrows()
    {
        var error = Assert.Throws<InvalidOperationException>(() => RenderPage(Attack,
            ("layouts.l", "<div data-tip=\"@yield('tip')\">x</div>"),
            ("page", "@model(string)\n@extends('layouts.l')\n@section('tip')@stack('s')@endsection\n@push('s')<b title=\"{{ Model }}\">hi</b>@endpush")));
        Assert.Contains("@stack('s') cannot be written inside an attribute value", error.Message);
    }

    [Fact]
    public void V3_1_AStackInAPartialIncludedIntoAnAttributeThrows()
        => Assert.Throws<InvalidOperationException>(() => RenderPage(Attack,
            ("partials.p", "@stack('s')"),
            ("page", "@model(string)\n@push('s')<b title=\"{{ Model }}\">hi</b>@endpush\n<div data-tip=\"@include('partials.p')\">x</div>")));

    [Fact]
    public void V3_1_AStackInASlotWrittenIntoAnAttributeThrows()
        => Assert.Throws<InvalidOperationException>(() => RenderPage(Attack,
            ("components.c", "<div title=\"{{ Slot }}\">x</div>"),
            ("page", "@model(string)\n@push('s')<b title=\"{{ Model }}\">hi</b>@endpush\n<x-c>@stack('s')</x-c>")));

    [Fact]
    public void V3_1_TheSameStackInTextStillRenders()
        => Assert.Equal("<div><b title=\"a onmouseover=alert(1) b\">hi</b></div>", RenderPage(Attack,
            ("layouts.l", "<div>@yield('tip')</div>"),
            ("page", "@model(string)\n@extends('layouts.l')\n@section('tip')@stack('s')@endsection\n@push('s')<b title=\"{{ Model }}\">hi</b>@endpush")));

    // ------------------------------------------------------------------------------------------ V3-2

    [Fact]
    public void V3_2_APushInASectionYieldedIntoAnAttributeIsWrittenAsScript()
        => Assert.Equal("<div data-tip=\"tip \">x</div><script>if (a < b && c) { go(\"x\"); }</script>", RenderPage(null,
            ("layouts.l", "<div data-tip=\"@yield('tip')\">x</div><script>@stack('js')</script>"),
            ("page", "@extends('layouts.l')\n@section('tip')tip @push('js')if (a < b && c) { go(\"x\"); }@endpush@endsection")));

    [Fact]
    public void V3_2_APrependInAPartialIncludedIntoAnAttributeIsWrittenAsMarkup()
        => Assert.Equal("<i title=\"&lt;u&gt;ok&lt;/u&gt;\"></i><ul><li class=\"a\">a onmouseover=alert(1) b</li></ul>", RenderPage(Attack,
            ("partials.p", "@model(string)\n<u>ok</u>@prepend('items')<li class=\"a\">{{ Model }}</li>@endprepend"),
            ("page", "@model(string)\n<i title=\"@include('partials.p')\"></i><ul>@stack('items')</ul>")));

    [Fact]
    public void V3_2_TheAttributeModeResumesAfterThePush()
        => Assert.Equal("<div data-tip=\"&lt;a&gt;&lt;b&gt;\">x</div><p>pushed</p>", RenderPage(null,
            ("layouts.l", "<div data-tip=\"@yield('tip')\">x</div>@stack('s')"),
            ("page", "@extends('layouts.l')\n@section('tip')<a>@push('s')<p>pushed</p>@endpush<b>@endsection")));

    // ------------------------------------------------------------------------------------------ found by the matrix

    [Fact]
    public void V3_3_ParentInAQuotedAttributeIsEncoded()
    {
        var html = RenderPage(Attack,
            ("layouts.l", "@model(string)\n@section('s')<b title=\"{{ Model }}\">hi</b>@show"),
            ("page", "@model(string)\n@extends('layouts.l', Model)\n@section('s')<div data-x=\"@parent\">x</div>@endsection"));
        Assert.Equal("<div data-x=\"&lt;b title=&quot;a onmouseover=alert(1) b&quot;&gt;hi&lt;/b&gt;\">x</div>", html);
    }

    [Fact]
    public void V3_3_ParentBetweenAttributesOrUnquotedIsABuildError()
    {
        var result = Run(
            ("layouts.l", "@section('s')x@show"),
            ("page", "@extends('layouts.l')\n@section('s')<div @parent>x</div><p class=@parent>y</p>@endsection"));
        var errors = result.Diagnostics.Where(static d => d.Id == "LN109").ToArray();
        Assert.Equal(2, errors.Length);
        Assert.All(errors, static e => Assert.Contains("@parent", e.GetMessage()));
    }
}

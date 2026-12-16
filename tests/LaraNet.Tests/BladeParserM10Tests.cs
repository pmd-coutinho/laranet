using LaraNet.Generators.Views;
using Xunit;

namespace LaraNet.Tests;

/// <summary>M10: the dialect's lexer and block structure, through the parser's outline (BladeSyntaxDump).</summary>
public sealed class BladeParserM10Tests
{
    private static string Dump(string template) => BladeSyntaxDump.Dump(template).Replace("\r", string.Empty);

    [Fact]
    public void EchoesKeepTheirExpressionAndOffset()
        => Assert.Equal("""
            text "<p>"
            echo Model.Title @6
            text " "
            raw Model.Html @25
            text "</p>"

            """, Dump("<p>{{ Model.Title }} {!! Model.Html !!}</p>"));

    [Fact]
    public void EchoEndsAtTheFirstClosingBracesOutsideStringsAndBraces()
        => Assert.Equal("""
            echo "}}" + new { A = 1 }.A @3

            """, Dump("{{ \"}}\" + new { A = 1 }.A }}"));

    [Fact]
    public void CommentsEscapesAndVerbatimAreText()
        => Assert.Equal("""
            text "a "
            text " {{ x }} {!! y !!} @if @@ b@c.d team@json.org "
            text "{{ raw }} @if(x)\n"
            text "e"

            """, Dump("a {{-- hidden {{ }} --}} @{{ x }} @{!! y !!} @@if @@ b@c.d team@json.org @verbatim\n{{ raw }} @if(x)\n@endverbatim\ne"));

    [Fact]
    public void AlpineAndVueAttributesAndCssAtRulesAreText()
        => Assert.Equal("""
            text "<b @click=\"x\" @keyup.enter=\"y\" @update:v=\"z\"></b><style>@media print {}</style>"

            """, Dump("<b @click=\"x\" @keyup.enter=\"y\" @update:v=\"z\"></b><style>@media print {}</style>"));

    [Fact]
    public void ADirectiveSwallowsOneNewline()
        => Assert.Equal("""
            conditional
              if Model.A
                text "a\n"
              elseif Model.B
                text "b\n"
              else
                text "c\n"
            text "\n"

            """, Dump("@if (Model.A)\na\n@elseif (Model.B)\nb\n@else\nc\n@endif\n\n"));

    [Fact]
    public void DirectiveArgumentsMayContainParenthesesInStrings()
        => Assert.Equal("""
            @json(Model.Label(")") + '(')

            """, Dump("@json(Model.Label(\")\") + '(')"));

    [Fact]
    public void LoopsAndForelse()
        => Assert.Equal("""
            foreach var p in Model.Posts
              text "x"
              @break(loop.Index > 2)
            forelse var t in Model.Tags
              text "t"
            empty
              text " none"
            for var i = 0; i < 3; i++
              @continue
              text " "
            while Model.Next()
              text "w"

            """, Dump("@foreach (var p in Model.Posts)x@break(loop.Index > 2)@endforeach@forelse (var t in Model.Tags)t@empty none@endforelse@for (var i = 0; i < 3; i++)@continue @endfor@while (Model.Next())w@endwhile"));

    [Fact]
    public void LayoutDirectives()
        => Assert.Equal("""
            model PostPage
            extends 'layouts.app', Model.Layout
            use App.Models
            section title = "Posts"
            section sidebar
              @parent
              text " more"
            section menu show
              text "m "
            push scripts
              text "<script></script>"
            prepend scripts
              text "<meta>"
            @yield('content', "none")
            @stack('scripts')
            @include('partials.row', Model.Row)

            """, Dump("@model(PostPage)@use(App.Models)@extends('layouts.app', Model.Layout)@section('title', \"Posts\")@section('sidebar')@parent more@endsection@section('menu')m @show@push('scripts')<script></script>@endpush@prepend('scripts')<meta>@endprepend@yield('content', \"none\")@stack('scripts')@include('partials.row', Model.Row)"));

    [Fact]
    public void ComponentsWithAttributesAndSlots()
        => Assert.Equal("""
            component alert type=[error] :message=[Model.Error] ?dismissible class=[mt-{{ Model.Gap }}] :x-on:click=[open]
              text "Body "
              slot title class=[bold]
                text "T"
              slot footer
                text "F"
              component icon name=[x]

            """, Dump("<x-alert type=\"error\" :message=\"Model.Error\" dismissible class=\"mt-{{ Model.Gap }}\" ::x-on:click=\"open\">Body <x-slot:title class=\"bold\">T</x-slot><x-slot name=\"footer\">F</x-slot:footer><x-icon name='x' /></x-alert>"));

    [Fact]
    public void HelpersAreSimpleDirectives()
        => Assert.Equal("""
            text "<input "
            @class(["a", ("b", Model.B)])
            text " "
            @checked(Model.On)
            text " "
            @disabled(true)
            text ">"

            """, Dump("<input @class([\"a\", (\"b\", Model.B)]) @checked(Model.On) @disabled(true)>"));

    [Fact]
    public void ErrorsHaveOffsets()
    {
        // @endif closes the @if, so the component inside it is the block left open.
        var dump = Dump("@if (a)\n<x-card>\n@endif\n</x-card>\n@foo\n{{ }}");
        Assert.Contains("error Syntax @8+8: <x-card> is not closed", dump);
        Assert.Contains("error Syntax @24+9: </x-card> without an open <x-card>", dump);
        Assert.Contains("error UnknownDirective @34+4: Unknown directive '@foo'", dump);
        Assert.Contains("error Syntax @39+5: The echo {{ }} is empty", dump);
    }

    [Fact]
    public void DeclarationsMustBeAtTheTopLevel()
        => Assert.Contains("'@model' must be at the top level", Dump("@if (true)@model(int)@endif"));

    [Fact]
    public void EmptyIsOnlyASeparatorOfForelse()
        => Assert.Contains("'@empty' is only valid inside @forelse", Dump("@foreach (var a in b)@empty @endforeach"));

    [Fact]
    public void BreakOutsideALoopIsReported()
        => Assert.Contains("'@break' is only valid inside a loop", Dump("@break"));
}

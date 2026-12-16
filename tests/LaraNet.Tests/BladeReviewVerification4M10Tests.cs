using Microsoft.CodeAnalysis;
using Xunit;
using static LaraNet.Tests.BladeGeneratorHarness;

namespace LaraNet.Tests;

/// <summary>
/// M10 phase 1, fourth re-review ("Verification 4" in docs/evidence/m10-review/phase1-findings.md): directives that
/// write a whole attribute are only valid between a tag's attributes. Plus the comment-end lexing defect found by
/// <see cref="BladeOutputContextMatrixM10Tests"/>.
/// </summary>
public sealed class BladeReviewVerification4M10Tests
{
    private static Diagnostic[] Unsafe(BladeGeneratorHarness.Result result, int count)
    {
        var errors = result.Diagnostics.Where(static d => d.Id == "LN109").ToArray();
        Assert.Equal(count, errors.Length);
        return errors;
    }

    private static (int Line, int Column) Position(Diagnostic diagnostic)
    {
        var start = diagnostic.Location.GetLineSpan().StartLinePosition;
        return (start.Line + 1, start.Character + 1);
    }

    // ------------------------------------------------------------------------------------------ V4-1

    [Fact]
    public void V4_1_ClassInAQuotedOrUnquotedAttributeValueIsABuildError()
    {
        // The reviewer's scenario: with Model = "x onmouseover=alert(1) y" both rendered an onmouseover attribute.
        var errors = Unsafe(Run(("page", "@model(string)\n<div title=\"@class([Model])\">x</div>\n<div title=@class([Model])>x</div>")), count: 2);
        Assert.Equal((2, 13), Position(errors[0]));
        Assert.Equal((3, 12), Position(errors[1]));
        Assert.All(errors, static e => Assert.Contains("@class writes an attribute", e.GetMessage()));
    }

    [Fact]
    public void V4_1_StyleInAnAttributeValueIsABuildError()
    {
        var errors = Unsafe(Run(("page", "@model(string)\n<div title=\"@style([Model])\" data-a='@style([Model])'>x</div>")), count: 2);
        Assert.All(errors, static e => Assert.Contains("@style writes an attribute", e.GetMessage()));
    }

    [Theory]
    [InlineData("checked")]
    [InlineData("selected")]
    [InlineData("disabled")]
    [InlineData("readonly")]
    [InlineData("required")]
    public void V4_1_BooleanAttributeDirectivesOutsideATagAreABuildError(string name)
        => Unsafe(Run(("page", $"@model(string)\n<input title=\"@{name}(true)\"><p>@{name}(true)</p><script>@{name}(true)</script>")), count: 3);

    [Fact]
    public void V4_1_ClassAndStyleInTextScriptOrCommentAreABuildError()
        => Unsafe(Run(("page", "@model(string)\n<p>@class([Model])</p><script>@style([Model])</script><!-- @class([Model]) -->")), count: 3);

    [Fact]
    public void V4_1_BetweenAttributesTheyStillRender()
        => Assert.Equal("<input class=\"x onmouseover=alert(1) y on\" style=\"x onmouseover=alert(1) y;\" checked disabled >",
            RenderPage("x onmouseover=alert(1) y",
                ("page", "@model(string)\n<input @class([Model, (\"on\", true)]) @style([Model]) @checked(true) @disabled(true) @required(false)>")));

    // ------------------------------------------------------------------------------------------ found by the matrix

    [Fact]
    public void V4_2_ADirectiveRightBeforeACommentEndIsStillADirective()
        => Assert.Equal("<!--<i>x</i>--><!--y-->", RenderPage(null,
            ("page", "<!--@if(true)<i>x</i>@endif--><!--@section('s')y@show-->")));

    [Fact]
    public void V4_2_AlpineAndVueAttributesWithADashStayText()
        => Assert.Equal("<div @custom-event=\"go\" @if-x=\"y\"></div>", RenderPage(null,
            ("page", "<div @custom-event=\"go\" @if-x=\"y\"></div>")));
}

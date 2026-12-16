using AngleSharp.Html.Parser;
using Microsoft.CodeAnalysis;
using Xunit;
using static LaraNet.Tests.BladeGeneratorHarness;

namespace LaraNet.Tests;

/// <summary>
/// M10 phase 1, fifth re-review ("Verification 5" in docs/evidence/m10-review/phase1-findings.md): title, style,
/// script and textarea inside SVG or MathML are markup, not raw text, as the HTML standard's foreign-content rules say.
/// </summary>
public sealed class BladeReviewVerification5M10Tests
{
    private const string Attack = "x onmouseover=alert(1) y";

    private static Diagnostic[] Unsafe(BladeGeneratorHarness.Result result, int count)
    {
        var errors = result.Diagnostics.Where(static d => d.Id == "LN109").ToArray();
        Assert.Equal(count, errors.Length);
        Assert.Empty(result.CompileErrors);
        return errors;
    }

    // ------------------------------------------------------------------------------------------ the reviewer's scenarios

    [Theory]
    // SVG's title is an HTML integration point: the <a> in it is HTML, and x= is an unquoted value.
    [InlineData("<svg><title><a href=\"#\" x={{ Model }}>t</a></title></svg>")]
    // SVG's style and script are SVG elements: their content is markup.
    [InlineData("<svg><style><rect width=10 class={{ Model }}></rect></style></svg>")]
    [InlineData("<svg><script><a x={{ Model }}>t</a></script></svg>")]
    [InlineData("<math><style><mi x={{ Model }}>t</mi></style></math>")]
    public void V5_1_MarkupInsideForeignTitleStyleOrScriptIsTrackedAsMarkup(string template)
        => Unsafe(Run(("page", "@model(string)\n" + template)), count: 1);

    [Fact]
    public void V5_1_JsonInAnAttributeInsideSvgTitleIsEncoded()
    {
        var html = RenderPage(Attack, ("page", "@model(string)\n<svg><title>Close<a href=\"#\" title=\"@json(Model)\">x</a></title></svg>"));
        var link = Assert.Single(new HtmlParser().ParseDocument(html).QuerySelectorAll("a"));
        Assert.Equal(["href", "title"], link.Attributes.Select(static a => a.Name));
        Assert.Equal("\"x onmouseover=alert(1) y\"", link.GetAttribute("title"));
    }

    // ------------------------------------------------------------------------------------------ what still works

    [Fact]
    public void V5_1_TextInAnSvgTitleIsEncoded()
    {
        var html = RenderPage("<b>&\"", ("page", "@model(string)\n<svg><title>Icon {{ Model }}</title><path d=\"M0 0\"/></svg>"));
        Assert.Equal("<svg><title>Icon &lt;b&gt;&amp;&quot;</title><path d=\"M0 0\"/></svg>", html);
        Assert.Equal("Icon <b>&\"", new HtmlParser().ParseDocument(html).QuerySelector("title")!.TextContent);
    }

    [Theory]
    // foreignObject is an HTML integration point: a style in it is HTML raw text again.
    [InlineData("<svg><foreignObject><style>a<b {{ Model }}</style></foreignObject></svg>")]
    // A <p> leaves foreign content (the HTML standard's breakout tags), so the style after it is HTML.
    [InlineData("<svg><p>x</p><style>a<b {{ Model }}</style></svg>")]
    // A self-closing <svg/> opens nothing.
    [InlineData("<svg/><style>a<b {{ Model }}</style>")]
    // After </svg>, HTML rules again.
    [InlineData("<svg><g></g></svg><style>a<b {{ Model }}</style>")]
    public void V5_1_HtmlRulesReturnWhereTheStandardSaysSo(string template)
    {
        var result = Run(("page", "@model(string)\n" + template));
        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.CompileErrors);
    }

    [Fact]
    public void V5_1_ATemplateThatEndsInsideSvgIsABuildError()
    {
        var error = Unsafe(Run(("page", "@model(string)\n<svg><g>{{ Model }}</g>")), count: 1)[0];
        Assert.Contains("inside <svg>", error.GetMessage());
    }

    [Fact]
    public void V5_1_BranchesThatEndInDifferentNamespacesAreABuildError()
        => Unsafe(Run(("page", "@model(string)\n@if (Model.Length > 0)<svg>@endif<title>{{ Model }}</title>@if (Model.Length > 0)</svg>@endif")), count: 2);
}

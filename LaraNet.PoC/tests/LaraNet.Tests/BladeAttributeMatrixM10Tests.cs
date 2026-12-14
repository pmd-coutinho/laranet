using System.Collections.Concurrent;
using System.Reflection;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using LaraNet.Core.Views;
using Xunit;
using static LaraNet.Tests.BladeGeneratorHarness;

namespace LaraNet.Tests;

/// <summary>
/// M10 phase 1, "Verification 3": a property-style matrix over every way markup from another template can reach an
/// attribute value. Each insertion construct is placed in a double-quoted attribute, a single-quoted attribute, text,
/// an unquoted attribute value and between attributes, and rendered with hostile payloads. The output is parsed with
/// a real HTML parser (AngleSharp, test-only).
/// </summary>
/// <remarks>
/// <para>The properties, for each construct, style and payload:</para>
/// <list type="bullet">
/// <item>Quoted attribute: the outer element has exactly its own attributes (<c>id</c>, <c>data-x</c>) and its own text,
/// the page has no other element, and the decoded attribute value is exactly the inserted content rendered as text
/// with each <c>{{ }}</c> value unencoded (the same content written inline with <c>{!! !!}</c>), so each value is
/// encoded once and only inside the attribute. Or, for a construct that cannot be encoded (<c>@stack</c>), the render
/// throws by design.</item>
/// <item>Text: the output is byte-identical to the same content written inline in a page, so inserting markup in text
/// is unchanged, and the payload stays text.</item>
/// <item>Unquoted attribute value, or between attributes: the build fails.</item>
/// </list>
/// <para>The expected value is derived from an inline render, not written by hand, so a new construct added to
/// <see cref="Constructs"/> is checked without writing its expected output.</para>
/// </remarks>
public sealed class BladeAttributeMatrixM10Tests
{
    // ------------------------------------------------------------------------------------------ the matrix's axes

    /// <summary>Hostile values for the model. None contains "[[" or "]]", which mark the inserted content in text.</summary>
    public static readonly string[] Payloads =
    [
        "x\" onmouseover=\"alert(1)",
        "x' onmouseover='alert(1)",
        "a onmouseover=alert(1) b",
        "\"><img src=x onerror=alert(1)>",
        "</script><script>alert(1)</script>",
        "Tom & Jerry &amp; &lt;b&gt;",
        "<b title=\"q'q\" onclick='x'>n</b>",
    ];

    /// <summary>
    /// The inserted content: literal markup with its own double and single quotes, an apostrophe, an entity, and the
    /// model in an attribute of each quote style, in text and as <c>@json</c>.
    /// </summary>
    private const string Inner = "<i class=\"in\" title=\"{{ Model }}\" data-s='{{ Model }}'>{{ Model }} it's \"q\" &amp; @json(Model)</i>";

    /// <summary>Literal default content of a layout section, for <c>@parent</c>.</summary>
    private const string ParentDefault = "<u title=\"p'p\">p &amp; q</u>";

    /// <summary>The markup a wrapping component writes around its slot.</summary>
    private const string WrapOpen = "<span class=\"w\" title=\"w'w\">";

    public enum Style { DoubleQuoted, SingleQuoted, Text, Unquoted, BetweenAttributes }

    /// <summary>Where the construct is placed: the text before and after it in its tag.</summary>
    private static (string Open, string Close) Place(Style style) => style switch
    {
        Style.DoubleQuoted => ("<div id=\"t\" data-x=\"", "\">x</div>"),
        Style.SingleQuoted => ("<div id=\"t\" data-x='", "'>x</div>"),
        Style.Text => ("<div id=\"t\">[[", "]]</div>"),
        Style.Unquoted => ("<div id=\"t\" data-x=", ">x</div>"),
        _ => ("<div id=\"t\" ", ">x</div>"),
    };

    /// <summary>
    /// An insertion construct: the templates that place <paramref name="Inner"/>-like content at (Open, Close), the
    /// same content written inline, and whether it cannot be written into an attribute value (it throws instead).
    /// </summary>
    public sealed record Construct(
        string Name,
        Func<string, string, string, (string Name, string Text)[]> Templates,
        Func<string, string> Inline,
        bool ThrowsInAttribute = false)
    {
        public override string ToString() => Name;
    }

    private const string Page = "@model(string)\n";
    private const string Extends = "@model(string)\n@extends('layouts.l')\n";

    public static readonly Construct[] Constructs =
    [
        new("yield",
            (open, close, inner) => [("layouts.l", open + "@yield('s')" + close), ("page", Extends + "@section('s')" + inner + "@endsection")],
            inner => inner),
        new("show",
            (open, close, inner) => [("page", Page + open + "@section('s')" + inner + "@show" + close)],
            inner => inner),
        new("parent",
            (open, close, inner) => [("layouts.l", open + "@section('s')" + ParentDefault + "@show" + close), ("page", Extends + "@section('s')@parent" + inner + "@endsection")],
            inner => ParentDefault + inner),
        new("parent in an attribute",
            (open, close, inner) => [("layouts.l", Page + "@section('s')" + inner + "@show"), ("page", "@model(string)\n@extends('layouts.l', Model)\n@section('s')" + open + "@parent" + close + "@endsection")],
            inner => inner),
        new("include of a view with a layout",
            (open, close, inner) => [("layouts.z", "@yield('z')"), ("partials.p", "@model(string)\n@extends('layouts.z')\n@section('z')" + inner + "@endsection"), ("page", Page + open + "@include('partials.p')" + close)],
            inner => inner),
        new("yield through a layout chain",
            (open, close, inner) =>
            [
                ("layouts.l", open + "@yield('outer')" + close),
                ("layouts.m", "@extends('layouts.l')\n@section('outer')@yield('s')@endsection"),
                ("page", "@model(string)\n@extends('layouts.m')\n@section('s')" + inner + "@endsection"),
            ],
            inner => inner),
        new("include",
            (open, close, inner) => [("partials.p", Page + inner), ("page", Page + open + "@include('partials.p')" + close)],
            inner => inner),
        new("nested include",
            (open, close, inner) => [("partials.q", Page + inner), ("partials.p", Page + "@include('partials.q')"), ("page", Page + open + "@include('partials.p')" + close)],
            inner => inner),
        new("include in a yielded section",
            (open, close, inner) => [("partials.p", Page + inner), ("layouts.l", open + "@yield('s')" + close), ("page", Extends + "@section('s')@include('partials.p')@endsection")],
            inner => inner),
        new("slot",
            (open, close, inner) => [("components.c", open + "{{ Slot }}" + close), ("page", Page + "<x-c>" + inner + "</x-c>")],
            inner => inner),
        new("component in a slot",
            (open, close, inner) => [("components.c", open + "{{ Slot }}" + close), ("components.w", WrapOpen + "{{ Slot }}</span>"), ("page", Page + "<x-c><x-w>" + inner + "</x-w></x-c>")],
            inner => WrapOpen + inner + "</span>"),
        new("include in a slot",
            (open, close, inner) => [("components.c", open + "{{ Slot }}" + close), ("partials.p", Page + inner), ("page", Page + "<x-c>@include('partials.p')</x-c>")],
            inner => inner),
        new("component in a yielded section",
            (open, close, inner) => [("components.w", WrapOpen + "{{ Slot }}</span>"), ("layouts.l", open + "@yield('s')" + close), ("page", Extends + "@section('s')<x-w>" + inner + "</x-w>@endsection")],
            inner => WrapOpen + inner + "</span>"),
        new("stack in a yielded section",
            (open, close, inner) => [("layouts.l", open + "@yield('s')" + close), ("page", Extends + "@section('s')@stack('st')@endsection\n@push('st')" + inner + "@endpush")],
            inner => inner, ThrowsInAttribute: true),
        new("stack in an included partial",
            (open, close, inner) => [("partials.p", "@stack('st')"), ("page", Page + "@push('st')" + inner + "@endpush\n" + open + "@include('partials.p')" + close)],
            inner => inner, ThrowsInAttribute: true),
        new("stack in a slot",
            (open, close, inner) => [("components.c", open + "{{ Slot }}" + close), ("page", Page + "@push('st')" + inner + "@endpush\n<x-c>@stack('st')</x-c>")],
            inner => inner, ThrowsInAttribute: true),
    ];

    public static TheoryData<string, Style> RenderedCases()
    {
        var data = new TheoryData<string, Style>();
        foreach (var construct in Constructs)
            foreach (var style in new[] { Style.DoubleQuoted, Style.SingleQuoted, Style.Text })
                data.Add(construct.Name, style);
        return data;
    }

    public static TheoryData<string, Style> RejectedCases()
    {
        var data = new TheoryData<string, Style>();
        foreach (var construct in Constructs)
            foreach (var style in new[] { Style.Unquoted, Style.BetweenAttributes })
                data.Add(construct.Name, style);
        return data;
    }

    // ------------------------------------------------------------------------------------------ the properties

    [Theory]
    [MemberData(nameof(RenderedCases))]
    public void InsertedMarkupStaysInItsContext(string name, Style style)
    {
        var construct = Constructs.Single(c => c.Name == name);
        var (open, close) = Place(style);
        var assembly = Compiled(construct.Templates(open, close, Inner));
        foreach (var payload in Payloads)
        {
            if (style == Style.Text)
            {
                var html = Render(assembly, payload);
                // Inserting in text is the same as writing the content inline.
                Assert.Equal(InlineText(construct, payload, raw: false), Between(html, "[[", "]]"));
                AssertPayloadIsText(Parse(html), payload, construct);
                continue;
            }
            if (construct.ThrowsInAttribute)
            {
                var error = Assert.Throws<InvalidOperationException>(() => Render(assembly, payload));
                Assert.Contains("attribute value", error.Message);
                continue;
            }
            var output = Render(assembly, payload);
            var document = Parse(output);
            var target = Assert.Single(document.Body!.Children);
            Assert.Equal("t", target.Id);
            Assert.Equal(["id", "data-x"], target.Attributes.Select(static a => a.Name));
            Assert.Equal("x", target.TextContent);
            AssertNoEventHandlers(document, construct, payload);
            // Decoded by the parser, the attribute is the content as text with each value as given: encoded once.
            Assert.Equal(InlineText(construct, payload, raw: true), target.GetAttribute("data-x"));
        }
    }

    [Theory]
    [MemberData(nameof(RejectedCases))]
    public void InsertedMarkupInAnUnquotedValueOrBetweenAttributesDoesNotBuild(string name, Style style)
    {
        var construct = Constructs.Single(c => c.Name == name);
        var (open, close) = Place(style);
        var result = Run(construct.Templates(open, close, Inner));
        // A slot between attributes is a value for WriteAttributes<T>, which is obsolete-as-error (CS0619); every other
        // construct is rejected by the generator (LN109).
        var id = style == Style.BetweenAttributes && construct.Templates(open, close, Inner).Any(static t => t.Name == "components.c" && t.Text.Contains("{{ Slot }}")) ? "CS0619" : "LN109";
        BladeOutputContextMatrixM10Tests.AssertBuildError(result, id, $"{construct.Name} ({style})");
    }

    /// <summary>
    /// V3-2 as a property: a <c>@push</c> inside content inserted into an attribute is written where the stack is, as
    /// text, exactly as the same <c>@push</c> outside an attribute; the attribute gets only the section's own text.
    /// </summary>
    [Theory]
    [InlineData(Style.DoubleQuoted)]
    [InlineData(Style.SingleQuoted)]
    [InlineData(Style.Text)]
    public void APushInInsertedContentIsWrittenWhereTheStackIs(Style style)
    {
        var (open, close) = Place(style);
        var assembly = Compiled(
        [
            ("layouts.l", open + "@yield('s')" + close + "<section id=\"st\">{@stack('js')}</section>"),
            ("page", Extends + "@section('s')ok &amp; it's@push('js')" + Inner + "@endpush@endsection"),
        ]);
        foreach (var payload in Payloads)
        {
            var html = Render(assembly, payload);
            Assert.Equal(InlineText(Constructs[0], payload, raw: false), Between(html, "<section id=\"st\">{", "}</section>"));
            var document = Parse(html);
            AssertPayloadIsText(document, payload, Constructs[0]);
            var target = document.GetElementById("t")!;
            if (style == Style.Text)
                Assert.Equal("[[ok & it's]]", target.TextContent);
            else
                Assert.Equal("ok &amp; it's", target.GetAttribute("data-x"));
        }
    }

    [Fact]
    public void TheMatrixCoversEveryInsertionConstruct()
    {
        // The constructs that write markup from another template or body: if one is added, add it here and above.
        var names = Constructs.Select(static c => c.Name).ToHashSet();
        foreach (var required in new[] { "yield", "show", "parent", "parent in an attribute", "include", "nested include", "slot", "component in a slot", "stack in a yielded section", "stack in an included partial" })
            Assert.Contains(required, names);
        Assert.Equal(7, Payloads.Length);
    }

    // ------------------------------------------------------------------------------------------ helpers

    private static readonly ConcurrentDictionary<string, Assembly> Cache = new();
    private static readonly HtmlParser Parser = new();

    private static Assembly Compiled((string Name, string Text)[] templates)
        => Cache.GetOrAdd(string.Join("\u0001", templates.Select(static t => t.Name + "\u0002" + t.Text)), _ => Compile(templates));

    private static string Render(Assembly assembly, string model)
        => ViewRenderer.RenderToString(View(assembly, "Views_Page", model));

    private static IDocument Parse(string html) => Parser.ParseDocument(html);

    /// <summary>The construct's content written inline in a page and rendered; with <paramref name="raw"/>, its values unencoded.</summary>
    private static string InlineText(Construct construct, string payload, bool raw)
    {
        var inner = construct.Inline(Inner);
        if (raw)
            inner = inner.Replace("{{ Model }}", "{!! Model !!}", StringComparison.Ordinal);
        return Between(Render(Compiled([("page", Page + "[[" + inner + "]]")]), payload), "[[", "]]");
    }

    private static string Between(string html, string start, string end)
    {
        var from = html.IndexOf(start, StringComparison.Ordinal);
        var to = html.LastIndexOf(end, StringComparison.Ordinal);
        Assert.True(from >= 0 && to > from, $"No {start}...{end} in: {html}");
        return html[(from + start.Length)..to];
    }

    /// <summary>In text, the payload is the value of the content's own attributes and nothing else.</summary>
    private static void AssertPayloadIsText(IDocument document, string payload, Construct construct)
    {
        AssertNoEventHandlers(document, construct, payload);
        Assert.Empty(document.QuerySelectorAll("script, img, b"));
        var inner = Assert.Single(document.QuerySelectorAll("i.in"));
        Assert.Equal(["class", "title", "data-s"], inner.Attributes.Select(static a => a.Name));
        Assert.Equal(payload, inner.GetAttribute("title"));
        Assert.Equal(payload, inner.GetAttribute("data-s"));
        Assert.StartsWith(payload + " it's \"q\" & ", inner.TextContent, StringComparison.Ordinal);
    }

    private static void AssertNoEventHandlers(IDocument document, Construct construct, string payload)
    {
        foreach (var element in document.All)
        {
            foreach (var attribute in element.Attributes)
                Assert.False(attribute.Name.StartsWith("on", StringComparison.Ordinal), $"{construct.Name} with {payload}: <{element.LocalName} {attribute.Name}>");
        }
    }
}

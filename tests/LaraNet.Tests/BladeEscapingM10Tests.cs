using System.Buffers;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using LaraNet.Core.Views;
using Xunit;
using static LaraNet.Tests.BladeGeneratorHarness;

namespace LaraNet.Tests;

/// <summary>
/// M10: {{ }} encodes in text and attribute contexts, and {!! !!} is the only way a template writes raw text.
/// </summary>
public sealed class BladeEscapingM10Tests
{
    private static string Render(Action<HtmlWriter> write)
    {
        var output = new ArrayBufferWriter<byte>();
        using var context = new ViewContext(output);
        write(context.Writer);
        context.Complete();
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }

    [Theory]
    [InlineData("<script>alert(1)</script>", "&lt;script&gt;alert(1)&lt;/script&gt;")]
    [InlineData("\" onmouseover=\"x", "&quot; onmouseover=&quot;x")]
    [InlineData("' onmouseover='x", "&#039; onmouseover=&#039;x")]
    [InlineData("a & b &amp;", "a &amp; b &amp;amp;")]
    [InlineData("café 😀 ünïcode", "café 😀 ünïcode")]
    [InlineData("", "")]
    public void StringsAreEncodedForTextAndQuotedAttributes(string value, string expected)
        => Assert.Equal(expected, Render(w => w.Write(value)));

    [Fact]
    public void LongStringsWithASurrogatePairAtTheChunkBoundaryRoundTrip()
    {
        var value = new string('a', 2047) + "😀<" + new string('b', 5000);
        Assert.Equal(value.Replace("<", "&lt;"), Render(w => w.Write(value)));
    }

    [Fact]
    public void OtherValuesAreEncodedToo()
    {
        Assert.Equal("&lt;b&gt;", Render(w => w.Write(new HtmlLookalike())));
        Assert.Equal("&lt;formatted&gt;", Render(w => w.Write(new Utf8Lookalike())));
        Assert.Equal("1.5|-3|true|", Render(w =>
        {
            w.Write(1.5);
            w.WriteLiteral("|"u8);
            w.Write(-3L);
            w.WriteLiteral("|"u8);
            w.Write(true);
            w.WriteLiteral("|"u8);
            w.Write<string?>(null);
        }));
    }

    [Fact]
    public void RawWritesTheTextUnchanged()
        => Assert.Equal("<b>&amp;</b><i>", Render(w =>
        {
            w.WriteRaw("<b>&amp;</b>");
            w.WriteRaw(new HtmlLookalike2());
        }));

    [Fact]
    public void AttributeBagsEncodeNamesAndValues()
    {
        var bag = new AttributeBag(("title", "\"><script>"), ("data-x", "a'b"), ("required", true), ("hidden", false), ("id", (string?)null));
        Assert.Equal("title=\"&quot;&gt;&lt;script&gt;\" data-x=\"a&#039;b\" required", Render(w => w.Write(bag)));
        Assert.Equal("class=\"base extra\" title=\"t\"", Render(w => w.Write(new AttributeBag(("class", "extra"), ("title", "t")).Merge(("class", "base"), ("title", "default")))));
        Assert.Equal("class=\"p-4 on\"", Render(w => w.Write(AttributeBag.Empty.Class("p-4", ("on", true), ("off", false)))));
        Assert.Equal("a=\"1\"", Render(w => w.Write(new AttributeBag(("a", "1"), ("b", "2")).Only("a"))));
        Assert.Equal("b=\"2\"", Render(w => w.Write(new AttributeBag(("a", "1"), ("b", "2")).Except("a"))));
    }

    [Fact]
    public void JsonIsSafeInsideScripts()
    {
        var json = Render(w => w.WriteJson("</script><b>'&\""));
        Assert.Equal("\"\\u003C/script\\u003E\\u003Cb\\u003E\\u0027\\u0026\\u0022\"", json);
        Assert.Equal("null", Render(w => w.WriteJson((string?)null)));
        Assert.Equal("2.5", Render(w => w.WriteJson(2.5m)));
    }

    [Fact]
    public void ApplicationCodeCannotMakeTrustedHtml()
    {
        // HtmlContent is the only type {{ }} writes without encoding. Its constructor is private protected, so no
        // other assembly can derive from it, and its subclasses are sealed. M14's TranslatedHtml (__html) has only an
        // internal constructor: application code cannot build one from a string.
        var constructor = Assert.Single(typeof(HtmlContent).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic));
        Assert.True(constructor.IsFamilyAndAssembly);
        Assert.True(typeof(Slot).IsSealed);
        Assert.True(typeof(AttributeBag).IsSealed);
        Assert.True(typeof(TranslatedHtml).IsSealed);
        Assert.Empty(typeof(TranslatedHtml).GetConstructors());
        var subclasses = typeof(HtmlContent).Assembly.GetTypes().Where(static t => t.IsSubclassOf(typeof(HtmlContent))).ToList();
        // M23's PaginationLinks (a paginator's Links()) is internal and sealed: it renders a compiled pagination view,
        // which encodes every value it writes.
        Assert.Equal(["AttributeBag", "PaginationLinks", "Slot", "TranslatedHtml"], subclasses.Select(static t => t.Name).Order());
        var links = subclasses.Single(static t => t.Name == "PaginationLinks");
        Assert.True(links.IsSealed);
        Assert.False(links.IsVisible); // no other assembly can name it, let alone construct one
    }

    [Fact]
    public void OnlyRawEchoesCompileToRawWrites()
    {
        var everything = """
            @model(Item)
            <a title="{{ Model.Title }}" @class(["a", ("b", true)]) @style(["c"]) @checked(true) @selected(true) @disabled(false) @readonly(false) @required(true)>
            {{ Model.Title }} {!! Model.Title !!} @{{ x }} @{!! y !!}
            @if (true) {{ 1 }} @elseif (false) {{ 2 }} @else {{ 3 }} @endif
            @unless (false) a @endunless @isset(Model.Child) b @endisset
            @foreach (var c in new[] { 1 }) {{ c }} {{ loop.Index }} @endforeach
            @forelse (var c in new int[0]) {{ c }} @empty none @endforelse
            @for (var i = 0; i < 1; i++) {{ i }} @endfor
            @push('s') {{ Model.Title }} {!! Model.Title !!} @endpush @stack('s')
            <x-box label="{{ Model.Title }}" :count="Model.Count" data-a="{{ Model.Title }}">{{ Model.Title }}<x-slot:footer>{{ Model.Title }}</x-slot></x-box>
            <script>var j = @json(Model.Title);</script>
            </a>
            """;
        var result = Run(
            ("components.box", "@props(string label, int count, Slot? footer = null)\n<div {{ Attributes }}>{{ label }}{{ count }}{{ Slot }}{{ footer }}</div>"),
            ("page", everything));
        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.CompileErrors);
        var page = result.Sources.Single(static s => s.Key.StartsWith("Views_Page", StringComparison.Ordinal)).Value;
        var box = result.Sources.Single(static s => s.Key.StartsWith("Views_Components_Box", StringComparison.Ordinal)).Value;
        // Two {!! !!} in the page, none in the component; every other output is Write/WriteLiteral/helpers.
        Assert.Equal(2, Regex.Matches(page, @"\bWriteRaw\(").Count);
        Assert.Empty(Regex.Matches(box, @"\bWriteRaw\("));
        Assert.Equal(2, Regex.Matches(page, @"__w\.WriteRaw\(Model\.Title\);").Count);
    }

    private sealed class HtmlLookalike
    {
        public override string ToString() => "<b>";
    }

    private sealed class HtmlLookalike2
    {
        public override string ToString() => "<i>";
    }

    private readonly struct Utf8Lookalike : IUtf8SpanFormattable
    {
        public bool TryFormat(Span<byte> utf8Destination, out int bytesWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
        {
            "<formatted>"u8.CopyTo(utf8Destination);
            bytesWritten = "<formatted>".Length;
            return true;
        }
    }
}

using System.Buffers;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using LaraNet.Core.Views;
using Xunit;
using static LaraNet.Tests.BladeGeneratorHarness;

namespace LaraNet.Tests;

/// <summary>
/// M10 phase 1, second re-review ("Verification 2" in docs/evidence/m10-review/phase1-findings.md): markup inserted
/// into a quoted attribute stays inside it, and the attribute-value mode never outlives an exception.
/// </summary>
public sealed class BladeReviewVerification2M10Tests
{
    private const string Attack = "a onmouseover=alert(1) b";

    /// <summary>The value of the one attribute named <paramref name="name"/>, as a browser decodes it.</summary>
    private static string DecodedAttribute(string html, string name, char quote = '"')
    {
        var match = Assert.Single(Regex.Matches(html, $"{name}={quote}([^{quote}]*){quote}"));
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    // ------------------------------------------------------------------------------------------ V2-1

    [Fact]
    public void V2_1_SectionMarkupWithDoubleQuotesStaysInsideTheAttribute()
    {
        var html = RenderPage(Attack,
            ("layouts.l", "<div data-tip=\"@yield('tip')\">x</div>"),
            ("page", "@model(string)\n@extends('layouts.l')\n@section('tip')<b title=\"{{ Model }}\">hi</b>@endsection"));
        Assert.Equal("<div data-tip=\"&lt;b title=&quot;a onmouseover=alert(1) b&quot;&gt;hi&lt;/b&gt;\">x</div>", html);
        // The browser sees one attribute; its value is the section's markup as text, with the data in it once.
        Assert.Equal("<b title=\"a onmouseover=alert(1) b\">hi</b>", DecodedAttribute(html, "data-tip"));
    }

    [Fact]
    public void V2_1_SectionTextWithAnApostropheStaysInsideASingleQuotedAttribute()
    {
        var html = RenderPage(Attack,
            ("layouts.l", "<div data-tip='@yield(\"tip\")'>x</div>"),
            ("page", "@model(string)\n@extends('layouts.l')\n@section('tip')It's <i>{{ Model }}</i>@endsection"));
        Assert.Equal("<div data-tip='It&#039;s &lt;i&gt;a onmouseover=alert(1) b&lt;/i&gt;'>x</div>", html);
        Assert.Equal("It's <i>a onmouseover=alert(1) b</i>", DecodedAttribute(html, "data-tip", '\''));
    }

    [Fact]
    public void V2_1_AComponentInASlotStaysInsideTheAttribute()
    {
        var html = RenderPage(Attack,
            ("components.badge", "<span class=\"badge\">{{ Slot }}</span>"),
            ("components.c", "<div title=\"{{ Slot }}\">x</div>"),
            ("page", "@model(string)\n<x-c><x-badge>{{ Model }}</x-badge></x-c>"));
        Assert.Equal("<div title=\"&lt;span class=&quot;badge&quot;&gt;a onmouseover=alert(1) b&lt;/span&gt;\">x</div>", html);
        Assert.Equal("<span class=\"badge\">a onmouseover=alert(1) b</span>", DecodedAttribute(html, "title"));
    }

    [Fact]
    public void V2_1_IncludedMarkupWithAmpersandsIsEncodedOnceForTheAttribute()
    {
        // The partial's literal &amp; is template text, so in an attribute it reads as "&amp;" (what the author
        // wrote). The {{ }} value is encoded once: decoded, it is the model's text again.
        var html = RenderPage("a&b\"c'd",
            ("partials.p", "@model(string)\nTom &amp; 'Jerry' <b>{{ Model }}</b>"),
            ("page", "@model(string)\n<i title=\"@include('partials.p')\"></i>"));
        Assert.Equal("<i title=\"Tom &amp;amp; &#039;Jerry&#039; &lt;b&gt;a&amp;b&quot;c&#039;d&lt;/b&gt;\"></i>", html);
        Assert.Equal("Tom &amp; 'Jerry' <b>a&b\"c'd</b>", DecodedAttribute(html, "title"));
    }

    [Fact]
    public void V2_1_PlainTextSectionsAreEncodedOnlyOnce()
        => Assert.Equal("<html lang=\"Tom &amp; Jerry &quot;x&quot;\"></html>", RenderPage("Tom & Jerry \"x\"",
            ("layouts.l", "<html lang=\"@yield('lang')\"></html>"),
            ("page", "@model(string)\n@extends('layouts.l')\n@section('lang', Model)")));

    [Fact]
    public void V2_1_BooleanAttributesAndJsonInInsertedMarkupStayEncoded()
    {
        var html = RenderPage(Attack,
            ("layouts.l", "<div data-tip=\"@yield('tip')\">x</div>"),
            ("page", "@model(string)\n@extends('layouts.l')\n@section('tip')<input @checked(true) data-x=\"@json(Model)\">@endsection"));
        Assert.Equal("<input checked data-x=\"\"a onmouseover=alert(1) b\"\">", DecodedAttribute(html, "data-tip"));
        Assert.DoesNotContain("\"a onmouseover", html);
    }

    [Fact]
    public void V2_1_OnlyRawOutputBypassesTheAttributeEncoding()
    {
        // Every non-raw write of HtmlWriter, called in attribute-value mode, writes no quote, '<' or '>'.
        var output = new ArrayBufferWriter<byte>();
        using (var context = new ViewContext(output))
        {
            var w = context.Writer;
            w.BeginAttributeValue();
            w.WriteLiteral("<b title=\"x\">'&</b>"u8);
            w.Write("\"'<>&");
            w.Write(-1);
            w.Write(2L);
            w.Write(true);
            w.Write<object>(new Uri("http://x/?a=\"b\"&c='d'"));
            w.Write(1.5m);
            w.WriteAttributeValue("\"'<>");
            w.WriteAttributeValue<object>("\"'<>");
            w.WriteBooleanAttribute("checked"u8, true);
            w.WriteJson("\"'<>");
            w.WriteJson(true);
            w.WriteJson(3);
            w.WriteJson(4L);
            w.WriteJson(5.5);
            w.WriteJson(6.5m);
            w.WriteJsonAttribute("x");
            w.EndAttributeValue();
        }
        var text = Encoding.UTF8.GetString(output.WrittenSpan);
        Assert.DoesNotContain("\"", text);
        Assert.DoesNotContain("'", text);
        Assert.DoesNotContain("<", text);
        Assert.DoesNotContain(">", text);
        Assert.StartsWith("&lt;b title=&quot;x&quot;&gt;&#039;&amp;&lt;/b&gt;&quot;&#039;&lt;&gt;&amp;-12true", text);

        // {!! !!} is the explicit raw opt-in, in attribute-value mode too.
        var raw = new ArrayBufferWriter<byte>();
        using (var context = new ViewContext(raw))
        {
            context.Writer.BeginAttributeValue();
            context.Writer.WriteRaw("\" onclick=\"x");
            context.Writer.EndAttributeValue();
        }
        Assert.Equal("\" onclick=\"x", Encoding.UTF8.GetString(raw.WrittenSpan));
    }

    // ------------------------------------------------------------------------------------------ V2-2

    [Fact]
    public void V2_2_AnExceptionInsideAnAttributeDoesNotLeaveTheModeOn()
    {
        var assembly = Compile("""
            namespace LaraNet.Generated
            {
                public sealed class BoomModel
                {
                    public string Boom() => throw new System.InvalidOperationException("boom");
                }
            }
            """,
            ("partials.boom", "@model(BoomModel)\n{{ Model.Boom() }}"),
            ("page", "@model(BoomModel)\n<div title=\"@include('partials.boom')\">x</div>"),
            ("json", "@model(string)\n<script>var x = @json(Model);</script><p @class([\"a\"])></p>"));
        var boom = Activator.CreateInstance(assembly.GetType("LaraNet.Generated.BoomModel")!);
        var output = new ArrayBufferWriter<byte>();
        using var context = new ViewContext(output);
        Assert.Throws<InvalidOperationException>(() => View(assembly, "Views_Page", boom).Execute(context));

        output.Clear();
        View(assembly, "Views_Json", "x").Execute(context);
        context.Complete();
        Assert.Equal("<script>var x = \"x\";</script><p class=\"a\"></p>", Encoding.UTF8.GetString(output.WrittenSpan));
    }

    [Fact]
    public void V2_2_AnExceptionFromASlotInsideAnAttributeDoesNotLeaveTheModeOn()
    {
        var output = new ArrayBufferWriter<byte>();
        using var context = new ViewContext(output);
        var slot = new Slot(static () => throw new InvalidOperationException("boom"), isEmpty: false, AttributeBag.Empty);
        Assert.Throws<InvalidOperationException>(() => context.Writer.WriteAttributeValue(slot));
        context.Writer.WriteLiteral("<b>"u8);
        Assert.Equal("<b>", Encoding.UTF8.GetString(output.WrittenSpan));
    }
}

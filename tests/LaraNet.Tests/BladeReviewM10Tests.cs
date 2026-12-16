using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LaraNet.Core.Hosting;
using LaraNet.Core.Views;
using LaraNet.Tests.ViewModels;
using Microsoft.CodeAnalysis;
using Xunit;
using static LaraNet.Tests.BladeGeneratorHarness;

namespace LaraNet.Tests;

/// <summary>
/// M10 phase 1 review (docs/evidence/m10-review/phase1-findings.md): one regression test per finding, each built
/// from the reviewer's scenario.
/// </summary>
public sealed class BladeReviewM10Tests
{
    private const string Attack = "a onmouseover=alert(document.domain) b";

    /// <summary>Every generator diagnostic has <paramref name="id"/>; the first is at the 1-based line and column.</summary>
    private static IReadOnlyList<Diagnostic> Errors(Result result, string id, int line, int column, int count = 1)
    {
        Assert.Equal(count, result.Diagnostics.Length);
        Assert.All(result.Diagnostics, d => Assert.Equal(id, d.Id));
        var span = result.Diagnostics[0].Location.GetLineSpan();
        Assert.Equal((line, column), (span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1));
        // The template is emitted as a stub, so the compiler adds no follow-on errors.
        Assert.Empty(result.CompileErrors);
        return result.Diagnostics;
    }

    // ------------------------------------------------------------------------------------------ C1: @json in attributes

    [Fact]
    public void C1_JsonInQuotedAttributesIsHtmlEncodedAndInScriptsStaysPlain()
    {
        var html = RenderPage(Attack, ("page", """
            @model(string)
            <div x-data="{ name: @json(Model) }">x</div>
            <div data-name="@json(Model)">y</div>
            <div data-name='@json(Model)'>z</div>
            <script>var n = @json(Model);</script>
            """));
        Assert.Equal("""
            <div x-data="{ name: &quot;a onmouseover=alert(document.domain) b&quot; }">x</div>
            <div data-name="&quot;a onmouseover=alert(document.domain) b&quot;">y</div>
            <div data-name='&quot;a onmouseover=alert(document.domain) b&quot;'>z</div>
            <script>var n = "a onmouseover=alert(document.domain) b";</script>
            """, html);
        // What a browser hands to Alpine or Vue: the attribute value, decoded, is the plain JSON.
        Assert.Equal(Attack, JsonSerializer.Deserialize<string>(WebUtility.HtmlDecode("&quot;a onmouseover=alert(document.domain) b&quot;")));
    }

    [Fact]
    public void C1_JsonWithMetadataInAnAttributeCannotCloseIt()
    {
        var output = new ArrayBufferWriter<byte>();
        using (var context = new ViewContext(output))
            context.Writer.WriteJsonAttribute(new EscapingItem("x\" onclick=\"y"), EscapingJsonContext.Default.EscapingItem);
        var value = Encoding.UTF8.GetString(output.WrittenSpan);
        Assert.Equal("{&quot;Name&quot;:&quot;x\\u0022 onclick=\\u0022y&quot;}", value);
        Assert.DoesNotContain("\"", value);
        Assert.Equal("x\" onclick=\"y", JsonSerializer.Deserialize(WebUtility.HtmlDecode(value), EscapingJsonContext.Default.EscapingItem)!.Name);
    }

    [Fact]
    public void C1_JsonOutsideAQuotedValueInsideATagIsABuildError()
    {
        var error = Errors(Run(("page", "@model(string)\n<div data-x=@json(Model)>x</div>")), "LN109", 2, 13)[0];
        Assert.Contains("quoted attribute value", error.GetMessage());
        Errors(Run(("page", "@model(string)\n<div @json(Model)>x</div>")), "LN109", 2, 6);
    }

    // ------------------------------------------------------------------------------------------ M1: unquoted attributes

    [Theory]
    [InlineData("<div class={{ Model }}>x</div>", 12)]
    [InlineData("<div class = {{ Model }}>x</div>", 14)]
    [InlineData("<a href=/x/{{ Model }}>x</a>", 12)]
    public void M1_EchoInAnUnquotedAttributeValueIsABuildError(string line, int column)
    {
        var error = Errors(Run(("page", "@model(string)\n" + line)), "LN109", 2, column)[0];
        Assert.Contains("Quote the value", error.GetMessage());
    }

    [Fact]
    public void M1_BetweenAttributesOnlyAnAttributeBagCompiles()
    {
        var result = Run(("page", "@model(string)\n<div {{ Model }}>x</div>"));
        Assert.Empty(result.Diagnostics);
        var error = Assert.Single(result.CompileErrors);
        Assert.Equal("CS0619", error.Id);
        Assert.Contains("only accepts an AttributeBag", error.GetMessage());
        var span = error.Location.GetMappedLineSpan();
        Assert.EndsWith("page.blade.html", span.Path);
        Assert.Equal((2, 9), (span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1));

        // Quoted values and bags still work, and the quoted value is encoded.
        var html = RenderPage(Attack, ("page", "@model(string)\n<div class=\"{{ Model }}\" {{ new LaraNet.Core.Views.AttributeBag((\"id\", Model)) }}>x</div>"));
        Assert.Equal("<div class=\"a onmouseover=alert(document.domain) b\" id=\"a onmouseover=alert(document.domain) b\">x</div>", html);
    }

    // ------------------------------------------------------------------------------------------ M2: attribute bag names

    [Theory]
    [InlineData("data-x onmouseover=alert(1) data-y")]
    [InlineData("a=b")]
    [InlineData("a\"b")]
    [InlineData("a'b")]
    [InlineData("a>b")]
    [InlineData("a<b")]
    [InlineData("a/b")]
    [InlineData("a\tb")]
    [InlineData("a\u0000b")]
    [InlineData("")]
    public void M2_AttributeBagRejectsNamesThatCouldAddAttributes(string name)
    {
        Assert.ThrowsAny<ArgumentException>(() => new AttributeBag((name, "v")));
        Assert.ThrowsAny<ArgumentException>(() => AttributeBag.Empty.Merge((name, "v")));
    }

    [Fact]
    public void M2_ValidNamesStillWork()
    {
        var output = new ArrayBufferWriter<byte>();
        using (var context = new ViewContext(output))
            context.Writer.Write(new AttributeBag(("data-x", "1"), (":class", "c"), ("@click.prevent", "go"), ("x-on:keyup.enter", "k")));
        Assert.Equal("data-x=\"1\" :class=\"c\" @click.prevent=\"go\" x-on:keyup.enter=\"k\"", Encoding.UTF8.GetString(output.WrittenSpan));
    }

    [Fact]
    public void M2_AnInvalidComponentAttributeNameIsABuildError()
        => Errors(Run(
            ("components.c", "<i {{ Attributes }}></i>"),
            ("page", "<x-c a/b=\"1\" />")), "LN100", 1, 6);

    // ------------------------------------------------------------------------------------------ m1: expressions only

    [Fact]
    public void m1_AnEchoThatClosesTheGeneratedCallIsABuildError()
    {
        var error = Errors(Run(("page", "@model(string)\n<p>{{ 1); __w.WriteRaw(Model); __w.Write(2 }}</p>")), "LN100", 2, 8)[0];
        Assert.Contains("{{ }} must be one C# expression", error.GetMessage());
    }

    [Theory]
    [InlineData("<p>{{ ((System.Func<int>)(() => { __w.WriteRaw(Model); return 1; }))() }}</p>", 35)]
    [InlineData("@if (((System.Func<bool>)(() => { __w.WriteRaw(Model); return true; }))())x@endif", 35)]
    [InlineData("<p>{{ __ctx }}</p>", 7)]
    public void m1_TemplateCodeCannotReachTheGeneratedWriter(string line, int column)
    {
        var error = Errors(Run(("page", "@model(string)\n" + line)), "LN100", 2, column)[0];
        Assert.Contains("reserved for the generated code", error.GetMessage());
    }

    // ------------------------------------------------------------------------------------------ m2: comments

    [Fact]
    public void m2_ALineCommentInAnExpressionIsOneDiagnostic()
    {
        var error = Errors(Run(("page", "@model(string)\n<p>{{ Model // trailing comment }}</p>")), "LN100", 2, 13)[0];
        Assert.Contains("// comment", error.GetMessage());
    }

    [Fact]
    public void m2_ABlockCommentMayContainClosingBraces()
        => Assert.Equal("<p>hi</p>\n<p>2</p>", RenderPage("hi", ("page", "@model(string)\n<p>{{ Model /* a }} b */ }}</p>\n<p>{{ Model.Length }}</p>")));

    // ------------------------------------------------------------------------------------------ m3: invalid @model

    [Theory]
    [InlineData("@model('a')\n<p>x</p>", 8)]
    [InlineData("@model(int a = 1)\n<p>{{ Model }}</p>", 8)]
    [InlineData("@model(string // c\n)\n<p>x</p>", 15)]
    public void m3_AnInvalidModelIsOneDiagnosticWithoutCompilerErrors(string template, int column)
        => Errors(Run(("page", template)), "LN100", 1, column);

    [Fact]
    public void m3_AnInvalidUseIsOneDiagnosticWithoutCompilerErrors()
        => Errors(Run(("page", "@use(1 + 1)\n<p>x</p>")), "LN100", 1, 6);

    // ------------------------------------------------------------------------------------------ m4: @extends cycles

    [Fact]
    public void m4_AnExtendsCycleIsABuildError()
    {
        var errors = Errors(Run(
            ("layouts.a", "@extends('layouts.b')\n@section('x')a@endsection"),
            ("layouts.b", "@extends('layouts.a')\n@section('y')b@endsection")), "LN106", 1, 10, count: 2);
        Assert.Contains(errors, static e => e.GetMessage().Contains("layouts.a extends layouts.b extends layouts.a", StringComparison.Ordinal));
        Assert.Contains(errors, static e => e.GetMessage().Contains("layouts.b extends layouts.a extends layouts.b", StringComparison.Ordinal));
    }

    [Fact]
    public void m4_AViewThatExtendsItselfIsABuildError()
        => Errors(Run(("page", "@extends('page')\n@section('x')a@endsection")), "LN106", 1, 10);

    [Fact]
    public void m4_IncludeRecursionIsStillAllowed()
        => Assert.Equal("3 2 1 ", ViewRenderer.RenderToString(View(Compile(
            ("tree", "@model(int)\n{{ Model }} @if (Model > 1)@include('tree', Model - 1)@endif")), "Views_Tree", 3)));

    // ------------------------------------------------------------------------------------------ m5: sections

    [Fact]
    public void m5_ASectionCanUseAVariableOfTheEnclosingIf()
        => Assert.Equal("<b>kid</b>", RenderPage(
            new LaraNet.Tests.ViewModels.Post("kid", "a", false),
            ("layouts.l", "<b>@yield('a')</b>"),
            ("page", "@model(LaraNet.Tests.ViewModels.Post)\n@extends('layouts.l')\n@if (Model.Title is { Length: > 0 } title)\n@section('a'){{ title }}@endsection\n@endif")));

    [Fact]
    public void m5_ASectionInsideALoopIsABuildError()
    {
        var error = Errors(Run(
            ("layouts.l", "@yield('a')"),
            ("page", "@extends('layouts.l')\n@foreach (var i in new[] { 1, 2 })\n@section('a'){{ i }}@endsection\n@endforeach")), "LN106", 3, 1)[0];
        Assert.Contains("inside a loop", error.GetMessage());
    }

    [Fact]
    public void m5_ANestedSectionIsABuildError()
    {
        var error = Errors(Run(
            ("layouts.l", "<b>@yield('inner')</b><a>@yield('outer')</a>"),
            ("page", "@extends('layouts.l')\n@section('outer')O[@section('inner')I@endsection]@endsection")), "LN106", 2, 20)[0];
        Assert.Contains("inside another @section", error.GetMessage());
    }

    [Fact]
    public void m5_PushesInsideASectionRunWhenTheLayoutYieldsIt()
        // Documented difference from Blade (which renders sections first and would give J1J0).
        => Assert.Equal("<h></h>C<f>J0J1</f>", RenderPage(null,
            ("layouts.l", "<h>@stack('css')</h>@yield('c')<f>@stack('js')</f>"),
            ("page", "@extends('layouts.l')\n@section('c')C@push('js')J1@endpush@endsection\n@push('js')J0@endpush")));

    // ------------------------------------------------------------------------------------------ m6: concurrent renders

    [Fact]
    public void m6_OneViewInstanceRendersCorrectlyOnManyThreadsAtOnce()
    {
        var assembly = Compile(("page", """
            @model(int[])
            @foreach (var a in Model)
            @foreach (var b in Model)
            {{ loop.Parent!.Index }}.{{ loop.Index }}{{ loop.Last ? ";" : "," }}
            @endforeach
            @endforeach
            """));
        var shared = View(assembly, "Views_Page", new[] { 1, 2, 3, 4, 5, 6, 7, 8 });
        var expected = ViewRenderer.RenderToString(shared);
        Assert.StartsWith("0.0,\n0.1,\n", expected, StringComparison.Ordinal);
        var wrong = 0;
        Parallel.For(0, 4000, new ParallelOptions { MaxDegreeOfParallelism = 4 }, _ =>
        {
            if (ViewRenderer.RenderToString(shared) != expected)
                Interlocked.Increment(ref wrong);
        });
        Assert.Equal(0, wrong);
    }

    // ------------------------------------------------------------------------------------------ m7: buffered, clean 500

    [Fact]
    public async Task m7_AnExceptionMidRenderGivesAnEmpty500OverKestrel()
    {
        var assembly = Compile("""
            namespace LaraNet.Generated
            {
                public sealed class BoomPage
                {
                    public string Boom() => throw new System.InvalidOperationException("secret-db-password=hunter2");
                }
            }
            """, ("page", "@model(BoomPage)\n@for (var i = 0; i < 5000; i++)\n<p>row {{ i }} of a long page</p>\n@endfor\n{{ Model.Boom() }}"));
        var view = View(assembly, "Views_Page", Activator.CreateInstance(assembly.GetType("LaraNet.Generated.BoomPage")!));

        var port = FreePort();
        var app = Application.Configure()
            .WithRoutes(routes => routes.Map(router => router.Get("/", (_, _) => ValueTask.FromResult(ViewRenderer.ToResponse(view)))))
            .Build();
        using var stop = new CancellationTokenSource();
        var server = app.RunAsync(port, stop.Token);
        try
        {
            using var client = new HttpClient();
            HttpResponseMessage? response = null;
            for (var attempt = 0; attempt < 100 && response is null; attempt++)
            {
                try
                {
                    response = await client.GetAsync($"http://127.0.0.1:{port}/");
                }
                catch (HttpRequestException)
                {
                    await Task.Delay(20);
                }
            }
            Assert.NotNull(response);
            using (response)
            {
                Assert.Equal(HttpStatusCode.InternalServerError, response!.StatusCode);
                var body = await response.Content.ReadAsStringAsync();
                Assert.Equal(string.Empty, body);
            }
        }
        finally
        {
            stop.Cancel();
            await server;
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    // ------------------------------------------------------------------------------------------ m8: component attributes

    [Fact]
    public void m8_EscapedEchoesAndCommentsWorkInComponentAttributes()
        => Assert.Equal("<i data-v=\"{{ a }}\">{{ vueVar }}|x</i>", RenderPage(null,
            ("components.c", "@props(string title, string note)\n<i {{ Attributes }}>{{ title }}|{{ note }}</i>"),
            ("page", "<x-c title=\"@{{ vueVar }}\" note=\"{{-- c --}}x\" data-v=\"@{{ a }}\" />")));

    // ------------------------------------------------------------------------------------------ found while fixing n3

    [Theory]
    [InlineData("<p>{{ 1 + nope }}</p>", 1, 11)]
    [InlineData("<p>{{ nope }}</p>", 1, 7)]
    [InlineData("@if (true && nope)x@endif", 1, 14)]
    public void CompilerErrorsInsideAnExpressionMapToTheirExactColumn(string template, int line, int column)
    {
        var error = Assert.Single(Run(("page", template)).CompileErrors);
        Assert.Equal("CS0103", error.Id);
        var span = error.Location.GetMappedLineSpan();
        Assert.Equal((line, column), (span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1));
    }

    // ------------------------------------------------------------------------------------------ nits

    [Fact]
    public void n1_StackInsidePushIsABuildError()
        => Errors(Run(("page", "@push('js')@stack('other')@endpush\n@stack('js')")), "LN106", 1, 12);

    [Fact]
    public void n3_AWrongClassEntryIsReportedAsAConversionOnThatEntry()
    {
        var result = Run(("page", "@model(string)\n<p @class([\"a\", (\"b\", Model)])>x</p>"));
        Assert.Empty(result.Diagnostics);
        var error = Assert.Single(result.CompileErrors);
        Assert.Equal("CS0029", error.Id);
        Assert.Contains("ClassEntry", error.GetMessage());
        var span = error.Location.GetMappedLineSpan();
        Assert.Equal((2, 17), (span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1));
    }
}

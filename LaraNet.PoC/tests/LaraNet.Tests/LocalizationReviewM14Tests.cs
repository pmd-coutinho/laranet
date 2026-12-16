using System.Collections.ObjectModel;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.CodeAnalysis;
using Xunit;
using static LaraNet.Tests.BladeGeneratorHarness;

namespace LaraNet.Tests;

/// <summary>A controller that chooses the locale itself and then fails: its error page must keep that locale (review n5).</summary>
public sealed class M14ReviewController
{
    [Get("/m14/conflict")]
    public Response Conflict(Request request)
    {
        request.SetLocale("pt");
        return Response.Error("The draft changed.", 409);
    }
}

/// <summary>
/// The M14 review (<c>docs/evidence/m14-review/findings.md</c>): one test per finding, each failing without its fix.
/// The expected values come from Laravel 12, Symfony and ICU, as recorded in <c>conformance/m14-laravel</c>.
/// </summary>
public sealed class LocalizationReviewM14Tests
{
    private const string Nbsp = "\u00A0";

    // ------------------------------------------------------------------------------------------ m1 percentage

    [Theory]
    [InlineData(2.5, 0, null, "en", "2%")]
    [InlineData(0.125, 0, 2, "en", "0.12%")]
    [InlineData(12.345, 2, null, "en", "12.34%")]
    [InlineData(0.12345, 4, null, "en", "0.1235%")] // Laravel divides by 100 first: 0.0012345000000000001
    [InlineData(1.005, 2, null, "en", "1.00%")]
    [InlineData(0.125, 0, 2, "pt", "0,12%")]
    [InlineData(2.5, 0, null, "de", "2\u00A0%")]
    public void M1_PercentageRoundsHalfToEvenAsIcuDoes(double number, int precision, int? maxPrecision, string locale, string expected)
        => Assert.Equal(expected, Number.Percentage(number, precision, maxPrecision, locale));

    // ------------------------------------------------------------------------------------------ m2 currency symbols

    [Theory]
    [InlineData(12.5, "USD", "pt", "US$" + Nbsp + "12,50")]
    [InlineData(-3.5, "USD", "pt", "-US$" + Nbsp + "3,50")]
    [InlineData(1234, "JPY", "pt", "JP¥" + Nbsp + "1.234")]
    [InlineData(12.5, "USD", "es", "12,50" + Nbsp + "US$")]
    [InlineData(12.5, "GBP", "es", "12,50" + Nbsp + "GBP")]
    [InlineData(12.5, "BRL", "es", "12,50" + Nbsp + "BRL")]
    [InlineData(12.5, "GBP", "fr", "12,50" + Nbsp + "£GB")]
    [InlineData(12.5, "USD", "fr", "12,50" + Nbsp + "$US")]
    [InlineData(12.5, "CHF", "en", "CHF" + Nbsp + "12.50")]
    [InlineData(12.5, "USD", "en", "$12.50")]
    [InlineData(12.5, "BRL", "pt", "R$" + Nbsp + "12,50")]
    public void M2_AForeignCurrencyHasIcusSymbolForTheLanguage(double number, string currency, string locale, string expected)
        => Assert.Equal(expected, Number.Currency(number, currency, locale));

    [Fact]
    public void M2_TheDefaultCurrencyInPortugueseIsWrittenAsLaravelWritesIt()
    {
        var lang = new Lang(new TranslatorOptions().Build(), "pt", new TranslatorOptions());
        Assert.Equal("US$" + Nbsp + "12,50", lang.Number.Currency(12.5));
    }

    // ------------------------------------------------------------------------------------------ m3 custom precedence

    /// <summary>
    /// FormatsMessages::getCustomMessageFromTranslator walks its keys in order and tries the wildcard search for each
    /// key before the next one:
    /// <code>
    /// foreach (Arr::wrap($keys) as $key) {          // [custom.email.max.string, custom.email.max]
    ///     if (($message = $this->translator->get($key)) !== $key) return $message;
    ///     $message = $this->getWildcardCustomMessages(Arr::dot((array) $this->translator->get('validation.custom')), $shortKey, $key);
    ///     if ($message !== $key) return $message;
    /// }
    /// </code>
    /// so a typed wildcard (<c>*.max.string</c>) beats an untyped exact line (<c>email.max</c>).
    /// </summary>
    [Fact]
    public void M3_ATypedWildcardCustomMessageBeatsAnUntypedExactOne()
    {
        var translator = Translator("validation", """
            {
              "max": { "string": "The :attribute field must not be greater than :max characters." },
              "custom": {
                "email": { "max": "E-mail too long (untyped exact)" },
                "*": { "max": { "string": "Any string too long (typed wildcard)" } }
              }
            }
            """);
        var messages = new ValidationMessages(translator, "en");
        Assert.Equal("Any string too long (typed wildcard)", messages.Get("max", "email", ("max", 3)));
        // Without a typed line anywhere, the untyped exact line still wins over Laravel's default.
        Assert.Equal("E-mail too long (untyped exact)", messages.Get("max", "email", ValidationAttributeType.Numeric, ("max", 3)));
    }

    // ------------------------------------------------------------------------------------------ m4 float text

    [Fact]
    public void M4_FloatsPrintWithPhpsFourteenSignificantDigits()
    {
        var translator = Translator("messages", """{ "apples": "{0} none|[1,*] :count apples" }""");
        Assert.Equal("3.3 apples", translator.Choice("messages.apples", 1.1 + 2.2));
        Assert.Equal("0.3", translator.MakeReplacements(":g", [("g", 0.1 + 0.2)]));
        Assert.Equal("1.0E+15 1.0E-5 -2.5", translator.MakeReplacements(":a :b :c", [("a", 1e15), ("b", 0.00001), ("c", -2.5)]));
        Assert.Equal("1.2345678901235E+17", translator.MakeReplacements(":x", [("x", 123456789012345678.0)]));
    }

    // ------------------------------------------------------------------------------------------ m5 LN112 without replacements

    [Fact]
    public void M5_AColonInALineIsNotAPlaceholderWhenNoReplacementIsGiven()
    {
        var result = Run(("page", "<p>@lang('messages.thanks')</p><p>{{ __(\"messages.hover\") }}</p>"),
            ("en/messages.json", """{ "thanks": "Thanks :D", "hover": "Style :hover and :root" }"""));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void M5_WithAReplacementGiven_AnUnfilledPlaceholderIsStillLN112()
    {
        var result = Run(("page", "<p>@lang('messages.pair', (\"a\", 1))</p>"),
            ("en/messages.json", """{ "pair": ":a and :b" }"""));
        var diagnostic = Assert.Single(result.Diagnostics, static d => d.Id == "LN112");
        Assert.Contains(":b", diagnostic.GetMessage());
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    // ------------------------------------------------------------------------------------------ m6 a local named lang

    private const string CallsRenderWithAModel = DefaultModels + """
        namespace LaraNet.Generated { public static class Caller { public static LaraNet.Core.Http.Response Go() => Views_Page.Render(new[] { "en", "pt" }); } }
        """;

    [Theory]
    [InlineData("@foreach (var lang in Model)<p>{{ lang }}</p>@endforeach")]
    [InlineData("@forelse (var lang in Model)<p>{{ lang.ToUpperInvariant() }}</p>@empty none @endforelse")]
    [InlineData("<p>{{ string.Join(\",\", Model.Select(lang => lang.ToUpperInvariant())) }}</p>")]
    [InlineData("<p>{{ string.Join(\",\", from lang in Model select lang) }}</p>")]
    [InlineData("@for (var lang = 0; lang < Model.Length; lang++)<i>{{ lang }}</i>@endfor")]
    public void M6_ATemplateLocalNamedLangShadowsTheHelper_AndRenderWithAModelStays(string body)
    {
        var result = Run(CallsRenderWithAModel, ("page", "@use(System.Linq)\n@model(string[])\n" + body));
        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.CompileErrors);
    }

    [Theory]
    [InlineData("<html lang=\"{{ lang.HtmlLang }}\"></html>")]
    [InlineData("@foreach (var code in Model)<p>{{ lang.IsLocale(code) }}</p>@endforeach")]
    [InlineData("@foreach (var lang in Model)<p>{{ lang }}</p>@endforeach<b>{{ lang.Locale }}</b>")]
    public void M6_TheLangHelperOutsideALocalsScopeStillReadsTheRequest(string body)
    {
        var result = Run(CallsRenderWithAModel, ("page", "@model(string[])\n" + body));
        Assert.Empty(result.Diagnostics);
        Assert.Equal("CS0619", Assert.Single(result.CompileErrors).Id);
    }

    [Fact]
    public void M6_ALoopVariableNamedLangRendersWithoutARequest()
    {
        var html = RenderPage(new[] { "en", "pt" }, ("page", "@model(string[])\n@foreach (var lang in Model)<p>{{ lang }}</p>@endforeach"));
        Assert.Equal("<p>en</p><p>pt</p>", html);
    }

    // ------------------------------------------------------------------------------------------ m7 __html

    private const string MarkupLines = """
        { "intro": "Hello <b>:name</b>, read <a href=\"/guide\">the guide</a>.", "shout": "<i>:NAME</i> and <u>:Name</u>" }
        """;

    private static string RenderLocalized(string page, object? model, params (string Name, string Text)[] files)
    {
        var assembly = Compile([("page", page), .. files]);
        var translator = Translator(files.Where(static f => f.Name.EndsWith(".json", StringComparison.Ordinal))
            .Select(static f => (f.Name, f.Text)).ToArray());
        return LocalizedViews.RenderToString(View(assembly, "Views_Page", model), translator, "en");
    }

    [Fact]
    public void M7_HtmlHelperKeepsTheLinesMarkupAndEncodesTheReplacements()
    {
        var html = RenderLocalized("@model(string)\n<p>{{ __html(\"messages.intro\", (\"name\", Model)) }}</p>",
            "</b><script>alert(1)</script>", ("en/messages.json", MarkupLines));
        Assert.Equal("<p>Hello <b>&lt;/b&gt;&lt;script&gt;alert(1)&lt;/script&gt;</b>, read <a href=\"/guide\">the guide</a>.</p>", html);
    }

    [Fact]
    public void M7_HtmlHelperEncodesAfterTheCaseForms()
    {
        var html = RenderLocalized("@model(string)\n<p>{{ __html(\"messages.shout\", (\"name\", Model)) }}</p>", "<x&y>", ("en/messages.json", MarkupLines));
        Assert.Equal("<p><i>&lt;X&amp;Y&gt;</i> and <u>&lt;x&amp;y&gt;</u></p>", html);
    }

    [Fact]
    public void M7_HtmlHelperInAQuotedAttributeEncodesEverything()
    {
        var html = RenderLocalized("@model(string)\n<a title=\"{{ __html(\"messages.intro\", (\"name\", Model)) }}\">x</a>", "\"q\"", ("en/messages.json", MarkupLines));
        Assert.Equal("<a title=\"Hello &lt;b&gt;&quot;q&quot;&lt;/b&gt;, read &lt;a href=&quot;/guide&quot;&gt;the guide&lt;/a&gt;.\">x</a>", html);
    }

    [Fact]
    public void M7_RawEchoOfATranslationStaysRawForLaravelParity()
    {
        var html = RenderLocalized("@model(string)\n<p>{!! __(\"messages.intro\", (\"name\", Model)) !!}</p>", "<em>x</em>", ("en/messages.json", MarkupLines));
        Assert.Equal("<p>Hello <b><em>x</em></b>, read <a href=\"/guide\">the guide</a>.</p>", html);
    }

    [Fact]
    public void M7_HtmlHelperKeysAreCheckedAtBuildTime()
    {
        var result = Run(("page", "<p>{{ __html(\"messages.nope\") }}</p>"), ("en/messages.json", MarkupLines));
        Assert.Equal("LN111", Assert.Single(result.Diagnostics).Id);
    }

    [Fact]
    public void M7_AMissingKeyIsEncodedWhole()
    {
        var translator = Translator("messages", MarkupLines);
        var lang = new Lang(translator, "en", null);
        Assert.Equal("&lt;b&gt;.nope", lang.GetHtml("<b>.nope").Html);
    }

    // ------------------------------------------------------------------------------------------ m8 Accept-Language case

    [Theory]
    [InlineData("PT", "pt")]
    [InlineData("ZH", "zh_Hant")]
    [InlineData("Pt-br", "pt")]
    [InlineData("zh-hant-tw", "zh_Hant")]
    [InlineData("EN-us", "en")]
    public void M8_LanguageTagsAreCaseInsensitiveAsInSymfony(string header, string expected)
        => Assert.Equal(expected, SetLocale.PreferredLanguage(header, ["en", "pt", "zh_Hant"]));

    [Fact]
    public void M8_LanguagesUseSymfonysForm()
    {
        Assert.Equal(["zh_Hant_TW", "pt_BR", "pt"], SetLocale.Languages("ZH-HANT-tw, PT-br;q=0.8, pt;q=0.5, pt;q=0.4"));
        // The supported locales are formatted too: pt-br in the app's list matches pt_BR.
        Assert.Equal("pt-br", SetLocale.PreferredLanguage("pt-BR", ["en", "pt-br"]));
    }

    // ------------------------------------------------------------------------------------------ m9 ordinals

    [Theory]
    [InlineData(1, "es", "1.º")]
    [InlineData(21, "es", "21.º")]
    [InlineData(1, "fr", "1er")]
    [InlineData(2, "fr", "2e")]
    [InlineData(1, "nl", "1e")]
    [InlineData(1, "pt", "1º")]
    [InlineData(1, "de", "1.")]
    public void M9_OrdinalsMatchIcu(long number, string locale, string expected)
        => Assert.Equal(expected, Number.Ordinal(number, locale));

    // ------------------------------------------------------------------------------------------ n1 LN111 false negatives

    [Fact]
    public void N1_ADottedKeyBelowTheTopLevelCannotBeReached_SoItIsLN111()
    {
        var result = Run(("page", "<p>{{ __(\"messages.a.b.c\") }}</p><p>{{ __(\"messages.x.y\") }}</p>"),
            ("en/messages.json", """{ "a": { "b.c": "nested dotted" }, "x.y": "top dotted" }"""));
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("LN111", diagnostic.Id);
        Assert.Contains("'messages.a.b.c'", diagnostic.GetMessage());
    }

    [Fact]
    public void N1_ANamedKeyArgumentIsChecked()
    {
        var result = Run(("page", "<p>{{ __(key: \"messages.missing_named\") }}</p>"), ("en/messages.json", """{ "x": "y" }"""));
        Assert.Equal("LN111", Assert.Single(result.Diagnostics).Id);
    }

    [Fact]
    public void N1_AnEmptyGroupIsLN111()
    {
        var result = Run(("page", "<p>{{ __(\"messages.empty\") }}</p>"), ("en/messages.json", """{ "empty": {} }"""));
        Assert.Equal("LN111", Assert.Single(result.Diagnostics).Id);
    }

    // ------------------------------------------------------------------------------------------ n2 empty group

    [Fact]
    public void N2_AnEmptyGroupIsAMissingKey()
    {
        var missing = new List<string>();
        var options = new TranslatorOptions { IncludeFrameworkLines = false }.HandleMissingKeysUsing((key, _, _, _) =>
        {
            missing.Add(key);
            return null;
        });
        var translator = Translator(options, ("en/messages.json", """{ "empty": {}, "list": [], "full": { "a": "b" } }"""));
        Assert.False(translator.Has("messages.empty"));
        Assert.False(translator.Has("messages.list"));
        Assert.True(translator.Has("messages.full"));
        Assert.Equal("messages.empty", translator.Get("messages.empty"));
        Assert.Equal(["messages.empty"], missing);
        Assert.Null(translator.GetGroup("messages.empty"));
    }

    // ------------------------------------------------------------------------------------------ n3 null count

    [Fact]
    public void N3_ANullCountReplacementIsReplacedByTheNumber()
    {
        var translator = Translator("messages", """{ "apples": "{0} none|[1,*] :count apples" }""");
        Assert.Equal("3 apples", translator.Choice("messages.apples", 3L, ("count", null)));
        Assert.Equal("many apples", translator.Choice("messages.apples", 3L, ("count", "many")));
    }

    // ------------------------------------------------------------------------------------------ n5 error page locale

    [Fact]
    public async Task N5_AnErrorPageKeepsTheLocaleTheControllerChose()
    {
        await using var app = BrowserM9Tests.BuildSampleApp(
            services: s => s.AddSingleton<M14ReviewController>(),
            routes: r => r.Web().Middleware<SetLocale>().Group(web => web.Get("/m14/conflict", GeneratedDispatchers.M14ReviewController_Conflict)));
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        using var message = new HttpRequestMessage(HttpMethod.Get, "/m14/conflict");
        message.Headers.TryAddWithoutValidation("Accept-Language", "en");
        message.Headers.TryAddWithoutValidation("Accept", "text/html");
        using var response = await client.SendAsync(message);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(409, (int)response.StatusCode);
        Assert.Contains("<html lang=\"pt\">", body);
    }

    // ------------------------------------------------------------------------------------------ n6 allocations

    [Fact]
    public void N6_ALineWithoutAPlaceholderAllocatesNothing_AndOneReplacementOnlyItsResult()
    {
        var translator = Translator("messages", """{ "plain": "Plain text", "hello": "Hello :name" }""");
        (string, object?)[] replace = [("name", "Ana")];
        for (var i = 0; i < 100; i++)
        {
            translator.MakeReplacements("Plain text", replace);
            translator.MakeReplacements("Hello :name", replace);
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            translator.MakeReplacements("Plain text", replace);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            translator.MakeReplacements("Hello :name", replace);
        // The result string ("Hello Ana": 22 + 2 * 9 bytes, rounded up) and nothing else.
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before <= 1000 * 48, "one replacement allocates more than its result");
    }

    // ------------------------------------------------------------------------------------------ n7 read-only groups

    [Fact]
    public void N7_GroupsAreReadOnly()
    {
        var translator = new TranslatorOptions().Build();
        var group = translator.GetGroup("validation")!;
        Assert.IsType<ReadOnlyDictionary<string, object>>(group);
        Assert.IsType<ReadOnlyDictionary<string, object>>(group["between"]);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, object>)group)["required"] = "x");
        Assert.Equal("The email field is required.", translator.Get("validation.required", [("attribute", "email")]));
    }

    // ------------------------------------------------------------------------------------------ n8 html lang

    [Theory]
    [InlineData("pt_BR", "pt-BR")]
    [InlineData("zh_Hant_TW", "zh-Hant-TW")]
    [InlineData("en", "en")]
    public void N8_HtmlLangIsABcp47Tag(string locale, string expected)
        => Assert.Equal(expected, new Lang(null, locale, null).HtmlLang);

    // ------------------------------------------------------------------------------------------ n9 quoted keys

    [Fact]
    public void N9_ASingleQuotedKeyWithADoubleQuoteOrAnEscapeIsReadAsPhpReadsIt()
    {
        var html = RenderLocalized("<p>@lang('He said \"hi\"')</p><p>@lang('It\\'s a path: C:\\\\temp')</p>",
            null, ("en.json", """{ "He said \"hi\"": "Ele disse \"olá\"", "It's a path: C:\\temp": "Um caminho" }"""));
        Assert.Equal("<p>Ele disse &quot;olá&quot;</p><p>Um caminho</p>", html);
    }

    // ------------------------------------------------------------------------------------------ Verification 1

    [Fact]
    public void V1_AClosureTagReplacementIsNotLN112_AndRenders()
    {
        const string lines = """{ "tag": "Click <b>here</b> :name" }""";
        const string page = "@model(string)\n<p>{{ __html(\"messages.tag\", (\"b\", (Func<string, string>)(s => \"<em>\" + s + \"</em>\")), (\"name\", Model)) }}</p>" +
            "<p>{{ __(\"messages.tag\", (\"b\", (Func<string, string>)(s => \"[\" + s + \"]\")), (\"name\", Model)) }}</p>";
        var result = Run(("page", "@use(System)\n" + page), ("en/messages.json", lines));
        Assert.Empty(result.Diagnostics);
        var html = RenderLocalized("@use(System)\n" + page, "<x>", ("en/messages.json", lines));
        Assert.Equal("<p>Click <em>here</em> &lt;x&gt;</p><p>Click [here] &lt;x&gt;</p>", html);
    }

    [Fact]
    public void V1_ATagReplacementWithoutItsTagInTheLineIsLN112()
    {
        var result = Run(("page", "@use(System)\n<p>{{ __(\"messages.plain\", (\"i\", (Func<string, string>)(s => s))) }}</p>"),
            ("en/messages.json", """{ "plain": "No tags here" }"""));
        Assert.Contains("<i>...</i>", Assert.Single(result.Diagnostics, static d => d.Id == "LN112").GetMessage());
    }

    [Fact]
    public void V2_HtmlCallsTheMissingKeyHandlerOnce()
    {
        var calls = 0;
        var options = new TranslatorOptions { IncludeFrameworkLines = false }.HandleMissingKeysUsing((key, _, _, _) =>
        {
            calls++;
            return "<b>missing " + key + "</b>";
        });
        var lang = new Lang(Translator(options, ("en/messages.json", """{ "x": "y" }""")), "en", null);
        var html = lang.GetHtml("messages.nope");
        Assert.Equal(1, calls);
        Assert.Equal("&lt;b&gt;missing messages.nope&lt;/b&gt;", html.Html);
        Assert.Equal("<b>missing messages.nope</b>", html.Text);
    }

    [Fact]
    public void V2_AnEmptyJsonLineFallsBackToTheKey_EncodedInHtml()
    {
        var lang = new Lang(Translator(("en.json", """{ "<b>k</b>": "" }""")), "en", null);
        Assert.Equal("&lt;b&gt;k&lt;/b&gt;", lang.GetHtml("<b>k</b>").Html);
    }

    [Theory]
    [InlineData("en;q=abc, pt", "pt")]              // Symfony: an unreadable quality is PHP's (float) "abc", 0
    [InlineData(" pt ; q = 0.8 , en;q=0.9", "en")]  // spaces around '=' are trimmed
    [InlineData("pt;q=0.8abc, en;q=0.5", "pt")]     // (float) "0.8abc" is 0.8
    [InlineData("pt;Q=0.1, en;q=0.05", "pt")]
    public void V3_MalformedQualitiesAreReadAsSymfonyReadsThem(string header, string expected)
        => Assert.Equal(expected, SetLocale.PreferredLanguage(header, ["en", "pt"]));

    [Theory]
    [InlineData("en", "-0%", "-$0.00", "-0")]
    [InlineData("pt", "-0%", "-US$\u00A00,00", "-0")]
    [InlineData("de", "-0\u00A0%", "-0,00\u00A0$", "-0")]
    public void V4_ANegativeNumberThatRoundsToZeroKeepsItsSignAsInIcu(string locale, string percent, string money, string format)
    {
        Assert.Equal(percent, Number.Percentage(-0.001, 0, null, locale));
        Assert.Equal(percent, Number.Percentage(-0.5, 0, null, locale));
        Assert.Equal(money, Number.Currency(-0.004, "USD", locale));
        Assert.Equal(money, Number.Currency(-0.0, "USD", locale));
        Assert.Equal(format, Number.Format(-0.4, 0, null, locale));
        Assert.Equal(format, Number.Format(-0.0, null, null, locale));
    }

    [Fact]
    public void V5_ANestedHtmlValueIsNotEncodedTwice()
    {
        var lang = new Lang(Translator("messages", """{ "outer": "<p>:inner and :plain</p>", "link": "<a href=\"/x\">:name</a>" }"""), "en", null);
        var inner = lang.GetHtml("messages.link", ("name", "<i>"));
        var outer = lang.GetHtml("messages.outer", ("inner", inner), ("plain", "<u>"));
        Assert.Equal("<p><a href=\"/x\">&lt;i&gt;</a> and &lt;u&gt;</p>", outer.Html);
        Assert.Equal("<p><a href=\"/x\"><i></a> and <u></p>", outer.Text);
    }

    // ------------------------------------------------------------------------------------------ helpers

    private static Translator Translator(string group, string json) => Translator(("en/" + group + ".json", json));

    private static Translator Translator(params (string Name, string Text)[] files)
        => Translator(new TranslatorOptions { IncludeFrameworkLines = false }, files);

    private static Translator Translator(TranslatorOptions options, params (string Name, string Text)[] files)
    {
        var directory = Path.Combine(Path.GetTempPath(), "laranet-m14-review-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var (name, text) in files)
            {
                var path = Path.Combine(directory, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
            }
            Directory.CreateDirectory(directory);
            options.AddPath(directory);
            if (files.Any(static f => !f.Name.Contains('/')))
                options.AddJsonPath(directory);
            return options.Build();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

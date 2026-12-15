using LaraNet.Core.Localization;
using Microsoft.CodeAnalysis;
using Xunit;
using static LaraNet.Tests.BladeGeneratorHarness;

namespace LaraNet.Tests;

/// <summary>
/// M14: <c>@lang</c>, <c>@choice</c>, <c>__()</c>, <c>trans()</c> and <c>trans_choice()</c> in templates, and the
/// build-time checks of literal keys against the lang files (LN111 unknown key, LN112 placeholders, LN113 another
/// locale, LN114 invalid file).
/// </summary>
public sealed class LocalizationBladeM14Tests
{
    private const string EnMessages = """
        {
          "welcome": "Welcome, :name!",
          "apples": "{0} No apples|{1} One apple|[2,*] :count apples",
          "nav": { "home": "Home", "posts": "Posts" },
          "shout": "Hello :NAME and :Name"
        }
        """;

    private const string PtMessages = """
        {
          "welcome": "Bem-vindo, :name!",
          "apples": "{0} Nenhuma maçã|{1} Uma maçã|[2,*] :count maçãs",
          "nav": { "home": "Início", "posts": "Publicações" },
          "shout": "Olá :NAME e :Name"
        }
        """;

    private static Translator Lines(string locale = "en") => new TranslatorOptions { Locale = locale }
        .AddLines(new Dictionary<string, string>
        {
            ["messages.welcome"] = "Welcome, :name!",
            ["messages.apples"] = "{0} No apples|{1} One apple|[2,*] :count apples",
            ["messages.nav.home"] = "Home",
            ["messages.shout"] = "Hello :NAME and :Name",
        }, "en")
        .AddLines(new Dictionary<string, string>
        {
            ["messages.welcome"] = "Bem-vindo, :name!",
            ["messages.apples"] = "{0} Nenhuma maçã|{1} Uma maçã|[2,*] :count maçãs",
            ["messages.nav.home"] = "Início",
            ["messages.shout"] = "Olá :NAME e :Name",
        }, "pt")
        .Build();

    private static string Render(string page, string locale, object? model = null, params (string Name, string Text)[] extra)
    {
        var templates = new List<(string, string)> { ("page", page), ("en/messages.json", EnMessages), ("pt/messages.json", PtMessages) };
        templates.AddRange(extra);
        var assembly = Compile([.. templates]);
        return LocalizedViews.RenderToString(View(assembly, "Views_Page", model), Lines(), locale);
    }

    private static Result RunWithLang(string page, params (string Name, string Text)[] files)
        => Run([("page", page), .. files]);

    private static Diagnostic Single(Result result, string id)
    {
        var matching = result.Diagnostics.Where(d => d.Id == id).ToArray();
        Assert.True(matching.Length == 1, $"expected one {id}, got [{string.Join(", ", result.Diagnostics)}]");
        return matching[0];
    }

    // ------------------------------------------------------------------------------------------ rendering

    [Fact]
    public void LangDirectiveTakesBladesSingleQuotedKeyAndReplacements()
    {
        const string page = "@model(string)\n<p>@lang('messages.welcome', (\"name\", Model))</p>";
        Assert.Equal("<p>Welcome, Ana!</p>", Render(page, "en", "Ana"));
        Assert.Equal("<p>Bem-vindo, Ana!</p>", Render(page, "pt", "Ana"));
    }

    [Fact]
    public void HelpersRenderInTheLocaleOfTheEnvironment()
    {
        const string page = "<a>{{ __(\"messages.nav.home\") }}</a><b>{{ trans(\"messages.nav.home\") }}</b>";
        Assert.Equal("<a>Home</a><b>Home</b>", Render(page, "en"));
        Assert.Equal("<a>Início</a><b>Início</b>", Render(page, "pt"));
    }

    [Theory]
    [InlineData(0, "en", "No apples")]
    [InlineData(1, "en", "One apple")]
    [InlineData(5, "en", "5 apples")]
    [InlineData(0, "pt", "Nenhuma maçã")]
    [InlineData(1, "pt", "Uma maçã")]
    [InlineData(12, "pt", "12 maçãs")]
    public void ChoiceDirectiveAndTransChoicePluralize(int count, string locale, string expected)
    {
        const string page = "@model(int)\n<p>@choice('messages.apples', Model)</p><i>{{ trans_choice(\"messages.apples\", Model) }}</i>";
        Assert.Equal($"<p>{expected}</p><i>{expected}</i>", Render(page, locale, count));
    }

    [Fact]
    public void UppercaseAndCapitalizedPlaceholdersAreFilled()
    {
        const string page = "<p>@lang('messages.shout', (\"name\", \"ana\"))</p>";
        Assert.Equal("<p>Hello ANA and Ana</p>", Render(page, "en"));
    }

    [Fact]
    public void LangOutputIsEncodedUnlikeLaravel()
    {
        const string page = "@model(string)\n<p>@lang('messages.welcome', (\"name\", Model))</p>";
        Assert.Equal("<p>Welcome, &lt;b&gt;x&lt;/b&gt;!</p>", Render(page, "en", "<b>x</b>"));
    }

    [Fact]
    public void LangInAQuotedAttributeIsAnAttributeValue()
    {
        const string page = "<a title=\"@lang('messages.nav.home')\">k</a>";
        Assert.Equal("<a title=\"Início\">k</a>", Render(page, "pt"));
    }

    [Fact]
    public void FrameworkLinesNeedNoFiles()
    {
        var html = RenderPage(null, ("page", "<p>@lang('validation.required', (\"attribute\", \"email\"))</p>"));
        Assert.Equal("<p>The email field is required.</p>", html);
    }

    [Fact]
    public void SentenceKeysComeFromTheLocaleJsonFile()
    {
        var assembly = Compile(("page", "<p>{{ __(\"Save changes\") }}</p>"), ("en.json", """{ "Save changes": "Save changes" }"""));
        var translator = new TranslatorOptions().AddLines(new Dictionary<string, string>(), "en").Build();
        Assert.Equal("<p>Save changes</p>", LocalizedViews.RenderToString(View(assembly, "Views_Page", null), translator, "en"));
    }

    // ------------------------------------------------------------------------------------------ LN111

    [Fact]
    public void UnknownKeyInTheFallbackLocaleIsLN111AtTheKey()
    {
        var result = RunWithLang("<h1>Title</h1>\n<p>  @lang('messages.missing')</p>", ("en/messages.json", EnMessages));
        var diagnostic = Single(result, "LN111");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        var span = diagnostic.Location.GetLineSpan();
        Assert.Equal(Root + "page.blade.html", span.Path);
        Assert.Equal(1, span.StartLinePosition.Line);
        Assert.Equal(11, span.StartLinePosition.Character);
        Assert.Contains("'messages.missing'", diagnostic.GetMessage());
        Assert.Contains("lang/en/messages.json", diagnostic.GetMessage());
        Assert.Empty(result.CompileErrors);
    }

    [Theory]
    [InlineData("{{ __(\"messages.nope\") }}")]
    [InlineData("{{ trans(\"messages.nope\") }}")]
    [InlineData("{{ trans_choice(\"messages.nope\", 3) }}")]
    [InlineData("@choice('messages.nope', 3)")]
    [InlineData("@if(true) {{ __(\"messages.nope\") }} @endif")]
    [InlineData("<a title=\"{{ __(\"messages.nope\") }}\">x</a>")]
    public void EveryHelperIsChecked(string body)
    {
        var result = RunWithLang(body, ("en/messages.json", EnMessages));
        Single(result, "LN111");
    }

    [Fact]
    public void UnknownSentenceKeyPointsAtTheLocaleJsonFile()
    {
        var result = RunWithLang("{{ __(\"Save changes\") }}", ("en/messages.json", EnMessages));
        Assert.Contains("lang/en.json", Single(result, "LN111").GetMessage());
    }

    [Fact]
    public void KeyOnlyInAnotherLocaleIsStillLN111()
    {
        var result = RunWithLang("{{ __(\"messages.only_pt\") }}", ("en/messages.json", EnMessages), ("pt/messages.json", """{ "only_pt": "Só" }"""));
        Single(result, "LN111");
    }

    [Fact]
    public void FallbackLocaleComesFromTheMsBuildProperty()
    {
        var compilation = Compilation();
        var driver = Driver(Templates(("page", "{{ __(\"messages.only_pt\") }}"), ("pt/messages.json", """{ "only_pt": "Só" }""")))
            .WithUpdatedAnalyzerConfigOptions(new TestOptions(new() { ["build_property.LaraNetFallbackLocale"] = "pt" }));
        driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out var diagnostics);
        Assert.DoesNotContain(diagnostics, static d => d.Id == "LN111");
    }

    [Fact]
    public void DynamicNamespacedAndGroupKeysAreNotErrors()
    {
        var result = RunWithLang("""
            @model(string)
            {{ __(Model) }}
            {{ __("laranet::dates.ago", ("time", "x")) }}
            {{ __("messages.nav") }}
            """, ("en/messages.json", EnMessages));
        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.CompileErrors);
    }

    [Fact]
    public void VendorFilesAreNotReadAsLocales()
    {
        var result = RunWithLang("{{ __(\"messages.welcome\", (\"name\", \"x\")) }}",
            ("en/messages.json", EnMessages), ("vendor/pkg/pt/messages.json", "{}"));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void AnErrorEmitsTheStubSoTheBuildReportsOnlyTheLaraNetDiagnostic()
    {
        var result = RunWithLang("{{ __(\"messages.nope\") }}", ("en/messages.json", EnMessages));
        Assert.Contains(result.Sources.Values, static s => s.Contains("LN100-LN114", StringComparison.Ordinal));
        Assert.Empty(result.CompileErrors);
    }

    // ------------------------------------------------------------------------------------------ LN112

    [Fact]
    public void WithoutReplacements_PlaceholdersAreNotRequired()
    {
        // M14 review m5: Laravel replaces only the names it is given, so "Welcome, :name!" prints as written. A
        // missing replacement is LN112 once another replacement is given (LocalizationReviewM14Tests.M5_*).
        var result = RunWithLang("@lang('messages.welcome')", ("en/messages.json", EnMessages));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void UnusedReplacementIsLN112()
    {
        var result = RunWithLang("@lang('messages.welcome', (\"name\", \"a\"), (\"nmae\", \"b\"))", ("en/messages.json", EnMessages));
        Assert.Contains("'nmae'", Single(result, "LN112").GetMessage());
    }

    [Fact]
    public void ChoiceSuppliesCount()
    {
        var result = RunWithLang("@choice('messages.apples', 3)", ("en/messages.json", EnMessages));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void ReplacementsThatAreNotLiteralTuplesAreNotChecked()
    {
        var result = RunWithLang("""
            @model(string)
            {{ __("messages.welcome", (Model, "x")) }}
            """, ("en/messages.json", EnMessages));
        Assert.DoesNotContain(result.Diagnostics, static d => d.Id == "LN112");
    }

    [Fact]
    public void ColonsThatAreNotPlaceholdersAreIgnored()
    {
        var result = RunWithLang("{{ __(\"messages.time\") }}", ("en/messages.json", """{ "time": "Opens at 10:30, see http://x.test or a:b" }"""));
        Assert.Empty(result.Diagnostics);
    }

    // ------------------------------------------------------------------------------------------ LN113

    [Fact]
    public void KeyMissingInAnotherLocaleIsAWarningAndTheTemplateStillCompiles()
    {
        var result = RunWithLang("<p>{{ __(\"messages.extra\") }}</p>",
            ("en/messages.json", """{ "extra": "Extra" }"""), ("pt/messages.json", "{}"));
        var diagnostic = Single(result, "LN113");
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Contains("'pt'", diagnostic.GetMessage());
        Assert.Empty(result.CompileErrors);
        Assert.Contains(result.Sources.Values, static s => s.Contains("__(\"messages.extra\")", StringComparison.Ordinal));
    }

    [Fact]
    public void DifferentPlaceholdersInAnotherLocaleIsAWarning()
    {
        var result = RunWithLang("{{ __(\"messages.welcome\", (\"name\", \"a\")) }}",
            ("en/messages.json", EnMessages), ("pt/messages.json", """{ "welcome": "Bem-vindo, :nome!" }"""));
        var diagnostic = Single(result, "LN113");
        Assert.Contains(":nome", diagnostic.GetMessage());
        Assert.DoesNotContain(result.Diagnostics, static d => d.Id == "LN112");
    }

    [Fact]
    public void SentenceFileOfAnotherLocaleCountsForThatLocale()
    {
        var result = RunWithLang("{{ __(\"Save\") }}", ("en.json", """{ "Save": "Save" }"""), ("pt.json", """{ "Save": "Guardar" }"""));
        Assert.Empty(result.Diagnostics);
    }

    // ------------------------------------------------------------------------------------------ LN114

    [Theory]
    [InlineData("{ \"a\": \"x\", }", 0, 12)]
    [InlineData("{\n  \"a\": \"x\"\n  \"b\": \"y\"\n}", 2, 2)]
    [InlineData("[\"a\"]", 0, 0)]
    [InlineData("{ \"a\": \"unterminated }", 0, 7)]
    public void InvalidFileIsLN114AtThePosition(string json, int line, int column)
    {
        var result = RunWithLang("<p>x</p>", ("en/broken.json", json));
        var diagnostic = Single(result, "LN114");
        var span = diagnostic.Location.GetLineSpan();
        Assert.Equal(LangRoot + "en/broken.json", span.Path);
        Assert.Equal(line, span.StartLinePosition.Line);
        Assert.Equal(column, span.StartLinePosition.Character);
    }

    [Fact]
    public void NestedArraysAndScalarsMatchTheRuntimeLoader()
    {
        var result = RunWithLang("{{ __(\"messages.list.1\") }} {{ __(\"messages.deep.a.b\") }}",
            ("en/messages.json", """{ "list": ["a", "b"], "deep": { "a": { "b": "xé\n" } }, "n": 1, "t": true, "z": null }"""));
        Assert.Empty(result.Diagnostics);
    }

    // ------------------------------------------------------------------------------------------ the dialect

    [Fact]
    public void LangInAnUnquotedAttributeIsLN109()
    {
        var result = RunWithLang("<a title=@lang('messages.nav.home')>x</a>", ("en/messages.json", EnMessages));
        Single(result, "LN109");
    }

    [Fact]
    public void LangWithoutAKeyIsASyntaxError()
    {
        Single(Run(("page", "@lang()")), "LN100");
        Single(Run(("page", "@choice('validation.required')")), "LN100");
    }

    [Fact]
    public void TheLangBlockIsNotSupported()
    {
        var result = Run(("page", "@lang\nx\n@endlang"));
        Assert.Contains(result.Diagnostics, static d => d.Id == "LN101" && d.GetMessage().Contains("@lang('key')", StringComparison.Ordinal));
    }

    [Fact]
    public void OnlyTheDoubleUnderscoreHelperIsAllowed()
    {
        Assert.Contains(Run(("page", "{{ __w }}")).Diagnostics, static d => d.Id == "LN100");
        Assert.Empty(Run(("page", "{{ __(\"validation.accepted\", (\"attribute\", \"x\")) }}")).Diagnostics);
    }

    [Fact]
    public void CharacterLiteralKeyInAHelperGetsAHint()
    {
        var result = Run(("page", "{{ __('validation.accepted') }}"));
        Assert.NotEmpty(result.Diagnostics.Concat(result.CompileErrors));
    }

    [Theory]
    [InlineData("lang")]
    [InlineData("trans")]
    [InlineData("trans_choice")]
    public void HelperNamesAreReservedProps(string name)
    {
        var result = Run(("components.c", $"@props(string {name})\n<p>x</p>"), ("page", "<x-c />"));
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains($"'{name}' is reserved", StringComparison.Ordinal));
    }

    private sealed class TestOptions(Dictionary<string, string> values) : Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptionsProvider
    {
        public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GlobalOptions { get; } = new Options(values);
        public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GetOptions(SyntaxTree tree) => new Options([]);
        public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GetOptions(AdditionalText textFile) => new Options([]);

        private sealed class Options(Dictionary<string, string> values) : Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
        }
    }
}

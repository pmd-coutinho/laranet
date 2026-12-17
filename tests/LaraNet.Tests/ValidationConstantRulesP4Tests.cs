using System.Collections.Immutable;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Validation;
using LaraNet.Generators.Validation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using RuleSet = LaraNet.Core.Validation.RuleSet;

namespace LaraNet.Tests;

// A constant Rules() (the generator marks it): once compiled, the plan is reused without calling it again.
public sealed record P4ConstantForm(string Title, string? Size) : IFormRequest
{
    public RuleSet Rules() => new() { ["title"] = "required|string|max:5", ["size"] = ["nullable", Rule.In("s", "m")] };
}

// The same rules read from a mutable field: not constant, so Rules() runs on every call and a change is followed.
public sealed record P4VaryingForm(string Title) : IFormRequest
{
    public static string TitleRules = "required|max:5";
    public static int RulesCalls;

    public RuleSet Rules()
    {
        Interlocked.Increment(ref RulesCalls);
        return new() { ["title"] = TitleRules };
    }
}

// A constant form whose WithValidator adds rules at run time: they must apply on every run, and never leak into the
// shared plan of the next run.
public sealed record P4RuntimeRulesForm(string Title, string? Note) : IFormRequest
{
    public RuleSet Rules() => new() { ["title"] = "required|max:20" };

    public void WithValidator(Validator validator)
    {
        validator.Sometimes("note", "required|min:3", (input, _) => input["title"] is "needs-note");
        validator.After(v =>
        {
            if (v.Data["title"] is "after")
                v.Errors.Add("title", "Rejected by an after hook.");
        });
    }
}

/// <summary>
/// P4 (M15 revise): the generator marks a form whose Rules() is a RuleSet literal of constants, so the runtime reuses
/// its compiled plan without calling Rules() per request; any other body keeps the per-request call. Also the per-locale
/// validation line cache.
/// </summary>
public sealed class ValidationConstantRulesP4Tests
{
    private const string Prelude = """
        using System;
        using System.Collections.Generic;
        using LaraNet.Core.Http;
        using LaraNet.Core.Validation;
        namespace App;
        public static class Consts { public const string Title = "required|max:200"; public const string Low = "low"; public static readonly string Mutable = "required"; public static bool Flag; public static string[] List = ["required"]; public static DateTime Clock => DateTime.Now; public static RuleSet Seed = new(); public static Dictionary<string, string> Config = new() { ["body"] = "present" }; }
        public enum Sizes { Small, Large }
        """;

    private static string Generate(string code, string? otherFile = null)
    {
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => TestMetadataReferences.FromFile(a.Location))
            .Append(TestMetadataReferences.FromFile(typeof(RuleSet).Assembly.Location));
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create("P4Generator", [CSharpSyntaxTree.ParseText(Prelude + code, parseOptions), .. otherFile is null ? Array.Empty<SyntaxTree>() : [CSharpSyntaxTree.ParseText(otherFile, parseOptions)]], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var driver = CSharpGeneratorDriver.Create([new ValidationGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out ImmutableArray<Diagnostic> _);
        var errors = output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
        return string.Concat(driver.GetRunResult().GeneratedTrees.Select(static t => t.ToString()));
    }

    [Theory]
    [InlineData("""public RuleSet Rules() => new() { ["title"] = "required|max:200", ["body"] = "present" };""")]
    [InlineData("""public RuleSet Rules() => new RuleSet { ["title"] = Consts.Title };""")]
    [InlineData("""public RuleSet Rules() { return new() { ["title"] = ["required", "max:200"] }; }""")]
    [InlineData("""public RuleSet Rules() => new() { ["size"] = ["required", Rule.In(Consts.Low, "high"), Rule.NotIn(Sizes.Large, 3)] };""")]
    [InlineData("""RuleSet IFormRequest.Rules() => new() { ["title"] = "required" };""")]
    public void A_RuleSet_Literal_Of_Constants_Is_Registered_As_Constant(string rules)
    {
        var source = Generate($$"""
            public sealed record Form(string Title, string Body, string Size) : IFormRequest
            {
                {{rules}}
            }
            """);
        Assert.Contains("Register<global::App.Form>(Convert_App_Form_0, constantRules: true);", source);
    }

    [Theory]
    [InlineData("""public RuleSet Rules() => new() { ["title"] = Consts.Mutable };""")]
    [InlineData("""public RuleSet Rules() => new() { ["title"] = DateTime.Now.Hour > 12 ? "required" : "nullable" };""")]
    [InlineData("""public RuleSet Rules() => new() { ["title"] = ["required", Rule.In(Consts.Mutable)] };""")]
    [InlineData("""public RuleSet Rules() => new() { ["title"] = ["required", Rule.RequiredIf(() => true)] };""")]
    [InlineData("""public RuleSet Rules() => new() { ["title"] = ["required", Rule.In(new[] { "a", "b" })] };""")]
    [InlineData("""public RuleSet Rules() => new() { [Consts.Mutable] = "required" };""")]
    [InlineData("""public RuleSet Rules() { var rules = new RuleSet { ["title"] = "required" }; return rules; }""")]
    [InlineData("""public RuleSet Rules() { _ = Environment.TickCount; return new() { ["title"] = "required" }; }""")]
    [InlineData("""public RuleSet Rules() => Build();  private static RuleSet Build() => new() { ["title"] = "required" };""")]
    // Review probes: rule objects, closures, conditions, spreads, named arguments and non-constant interpolation.
    [InlineData("""public RuleSet Rules() => new() { ["title"] = ["required", Rule.Unique("forms").Ignore(1)] };""")]
    [InlineData("""public RuleSet Rules() => new() { ["title"] = Rule.In("a", "b") };""")]
    [InlineData("""public RuleSet Rules() => new() { ["title"] = ["required", Rule.In(values: "a")] };""")]
    [InlineData("""public RuleSet Rules() => new() { ["title"] = ["sometimes", Rule.RequiredIf(Title == "x")] };""")]
    [InlineData("""public RuleSet Rules() => new() { ["title"] = [.. Consts.List] };""")]
    [InlineData("""public RuleSet Rules() => new() { ["title"] = $"required|{Consts.Mutable}" };""")]
    [InlineData("""public RuleSet Rules() => new() { ["title"] = Title };""")]
    [InlineData("""public RuleSet Rules() => new() { ["title"] = Consts.Flag ? "required" : "nullable" };""")]
    [InlineData("""public RuleSet Rules() => new() { ["title"] = ["required", Rule.In(Sizes.Small, Consts.Clock.Hour)] };""")]
    [InlineData("""public RuleSet Rules() => Consts.Seed;""")]
    [InlineData("""public RuleSet Rules() => new() { ["title"] = "required", ["body"] = Consts.Config["body"] };""")]
    [InlineData("""public RuleSet Rules() { if (Consts.Flag) return new() { ["title"] = "nullable" }; return new() { ["title"] = "required" }; }""")]
    [InlineData("""public RuleSet Rules() => Consts.Flag ? new() { ["title"] = "nullable" } : new() { ["title"] = "required" };""")]
    public void Any_Other_Rules_Body_Keeps_The_Per_Request_Call(string rules)
    {
        var source = Generate($$"""
            public sealed record Form(string Title, string Body, string Size) : IFormRequest
            {
                {{rules}}
            }
            """);
        Assert.Contains("Register<global::App.Form>(Convert_App_Form_0);", source);
    }

    [Fact]
    public void An_Inherited_Constant_Rules_Is_Not_Constant_For_The_Derived_Type()
    {
        // Only the type that declares Rules() is analysed; a derived type keeps the per-request call.
        var source = Generate("""
            public class BaseForm : IFormRequest
            {
                public string Title { get; set; } = "";
                public virtual RuleSet Rules() => new() { ["title"] = "required" };
            }
            public sealed class Derived : BaseForm;
            """);
        Assert.Contains("Register<global::App.BaseForm>(Convert_App_BaseForm_0, constantRules: true);", source);
        Assert.Contains("Register<global::App.Derived>(Convert_App_Derived_0);", source);
    }

    [Fact]
    public void A_Constant_Rules_That_Hides_But_Does_Not_Implement_The_Interface_Method_Is_Not_Constant()
    {
        // Review probe: Derived.Rules() is a literal of constants, but IFormRequest.Rules still dispatches to the
        // base's varying Rules(), which is what the runtime calls.
        var source = Generate("""
            public class BaseForm : IFormRequest
            {
                public static string Rules_ = "required";
                public string Title { get; set; } = "";
                public RuleSet Rules() => new() { ["title"] = Rules_ };
            }
            public sealed class Derived : BaseForm
            {
                public new RuleSet Rules() => new() { ["title"] = "required" };
            }
            """);
        Assert.Contains("Register<global::App.BaseForm>(Convert_App_BaseForm_0);", source);
        Assert.Contains("Register<global::App.Derived>(Convert_App_Derived_0);", source);
    }

    [Fact]
    public void Each_Override_Is_Classified_On_Its_Own_Body()
    {
        // Review probe: the runtime looks plans up by the exact form type, so a constant base never lends its plan to a
        // derived type, and a varying override of a constant base is not constant.
        var source = Generate("""
            public class ConstantBase : IFormRequest
            {
                public string Title { get; set; } = "";
                public virtual RuleSet Rules() => new() { ["title"] = "required" };
            }
            public sealed class VaryingOverride : ConstantBase
            {
                public override RuleSet Rules() => new() { ["title"] = Consts.Mutable };
            }
            public class VaryingBase : IFormRequest
            {
                public string Title { get; set; } = "";
                public virtual RuleSet Rules() => new() { ["title"] = Consts.Mutable };
            }
            public sealed class ConstantOverride : VaryingBase
            {
                public override RuleSet Rules() => new() { ["title"] = "required" };
            }
            """);
        Assert.Contains("Register<global::App.ConstantBase>(Convert_App_ConstantBase_0, constantRules: true);", source);
        Assert.Contains("Register<global::App.VaryingOverride>(Convert_App_VaryingOverride_0);", source);
        Assert.Contains("Register<global::App.VaryingBase>(Convert_App_VaryingBase_0);", source);
        // An override maps to the base's interface slot, so it is never constant (conservative: a missed saving only).
        Assert.Contains("Register<global::App.ConstantOverride>(Convert_App_ConstantOverride_0);", source);
    }

    [Fact]
    public void A_Partial_Rules_Method_Is_Not_Constant()
    {
        var source = Generate("""
            public sealed partial class Form : IFormRequest
            {
                public string Title { get; set; } = "";
                public partial RuleSet Rules();
            }
            public sealed partial class Form
            {
                public partial RuleSet Rules() => new() { ["title"] = "required" };
            }
            """);
        Assert.Contains("Register<global::App.Form>(Convert_App_Form_0);", source);
    }

    [Fact]
    public void A_Rule_Class_Of_The_Same_Name_Declared_In_The_Application_Is_Not_Trusted()
    {
        // Review finding: Rule and RuleSet were matched by name only. An application type named
        // LaraNet.Core.Validation.Rule wins over the framework's (warning CS0436), so its In() could return anything.
        var source = Generate("""
            public sealed record Form(string Title) : IFormRequest
            {
                public RuleSet Rules() => new() { ["title"] = ["required", Rule.In("a")] };
            }
            """, otherFile: """
            namespace LaraNet.Core.Validation
            {
                public static class Rule
                {
                    public static string In(params object[] values) => App.Consts.Mutable;
                }
            }
            """);
        Assert.Contains("Register<global::App.Form>(Convert_App_Form_0);", source);
    }

    [Fact]
    public void A_Constant_Form_Reuses_Its_Plan_And_Gives_The_Same_Results()
    {
        Assert.Null(FormValidation.Run(new P4ConstantForm("ok", "s"), ValidationMessages.Default));
        // From now on the plan is used without calling Rules().
        Assert.True(FormValidationData.TryGetConstantPlan(new P4ConstantForm("ok", "s"), out _, out _));
        for (var i = 0; i < 5; i++)
        {
            Assert.Null(FormValidation.Run(new P4ConstantForm("ok", null), ValidationMessages.Default));
            var errors = FormValidation.Run(new P4ConstantForm("too long", "xl"), ValidationMessages.Default);
            Assert.NotNull(errors);
            Assert.Equal(["The title field must not be greater than 5 characters."], errors["title"]);
            Assert.Equal(["The selected size is invalid."], errors["size"]);
        }
    }

    [Fact]
    public void A_Varying_Form_Still_Calls_Rules_Every_Time_And_Follows_A_Change()
    {
        var original = P4VaryingForm.TitleRules;
        try
        {
            var calls = Volatile.Read(ref P4VaryingForm.RulesCalls);
            Assert.NotNull(FormValidation.Run(new P4VaryingForm("toolong"), ValidationMessages.Default));
            P4VaryingForm.TitleRules = "required|max:10";
            Assert.Null(FormValidation.Run(new P4VaryingForm("toolong"), ValidationMessages.Default));
            Assert.Equal(calls + 2, Volatile.Read(ref P4VaryingForm.RulesCalls));
            Assert.False(FormValidationData.TryGetConstantPlan(new P4VaryingForm("x"), out _, out _));
        }
        finally
        {
            P4VaryingForm.TitleRules = original;
        }
    }

    [Fact]
    public void Rules_Added_At_Run_Time_To_A_Constant_Form_Apply_On_Every_Run_And_Do_Not_Leak()
    {
        for (var i = 0; i < 3; i++)
        {
            // The sometimes rule applies only when its callback says so.
            var errors = FormValidation.Run(new P4RuntimeRulesForm("needs-note", "ab"), ValidationMessages.Default);
            Assert.NotNull(errors);
            Assert.Equal(["The note field must be at least 3 characters."], errors["note"]);
            Assert.Null(FormValidation.Run(new P4RuntimeRulesForm("plain", "ab"), ValidationMessages.Default));
            // The after hook runs too.
            errors = FormValidation.Run(new P4RuntimeRulesForm("after", null), ValidationMessages.Default);
            Assert.NotNull(errors);
            Assert.Equal(["Rejected by an after hook."], errors["title"]);
        }
    }

    private static string Lines(string required, string titleAttribute, string itemNameRequired)
        => "{\"required\":\"" + required + "\",\"attributes\":{\"title\":\"" + titleAttribute +
           "\"},\"custom\":{\"items.*.name\":{\"required\":\"" + itemNameRequired + "\"}}}";

    private static Translator TranslatorWith(string enAttribute, string ptAttribute, string enCustom, string ptCustom)
    {
        var root = Directory.CreateTempSubdirectory("p4-lang-");
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "en"));
            Directory.CreateDirectory(Path.Combine(root.FullName, "pt"));
            File.WriteAllText(Path.Combine(root.FullName, "en", "validation.json"),
                Lines("The :attribute field is required.", enAttribute, enCustom));
            File.WriteAllText(Path.Combine(root.FullName, "pt", "validation.json"),
                Lines("O campo :attribute é obrigatório.", ptAttribute, ptCustom));
            return new Translator(new TranslationCatalogBuilder().AddPath(root.FullName).Build(), "en", "en");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Validation_Lines_Are_Cached_Per_Translator_And_Locale()
    {
        var translator = TranslatorWith("headline", "título", "Each item needs a name.", "Cada item precisa de nome.");
        var rules = new RuleSet { ["title"] = "required", ["items.*.name"] = "required" };
        using var json = System.Text.Json.JsonDocument.Parse("""{"items":[{"name":""}]}""");
        var data = ValidationArray.FromJson(json.RootElement);

        for (var i = 0; i < 2; i++)
        {
            var en = Validator.Make(data, rules, translator: new ValidationMessages(translator, "en")).Errors.ToDictionary();
            Assert.Equal(["The headline field is required."], en["title"]);
            Assert.Equal(["Each item needs a name."], en["items.0.name"]);
            var pt = Validator.Make(data, rules, translator: new ValidationMessages(translator, "pt")).Errors.ToDictionary();
            // pt has its own lines, so its messages are not en's cached ones.
            Assert.Equal(["O campo título é obrigatório."], pt["title"]);
            Assert.Equal(["Cada item precisa de nome."], pt["items.0.name"]);
        }

        // Another translator (new lines) does not see the first one's cache.
        var other = TranslatorWith("heading", "cabeçalho", "Name each item.", "Nomeie cada item.");
        var otherErrors = Validator.Make(data, rules, translator: new ValidationMessages(other, "en")).Errors.ToDictionary();
        Assert.Equal(["The heading field is required."], otherErrors["title"]);
        Assert.Equal(["Name each item."], otherErrors["items.0.name"]);
    }

    [Fact]
    public void A_Locale_The_Catalog_Lacks_Is_Not_Cached_And_Falls_Back()
    {
        var translator = TranslatorWith("headline", "título", "Each item needs a name.", "Cada item precisa de nome.");
        var rules = new RuleSet { ["title"] = "required" };
        for (var i = 0; i < 3; i++)
        {
            var errors = Validator.Make(new ValidationArray(), rules, translator: new ValidationMessages(translator, "fr-" + i)).Errors.ToDictionary();
            Assert.Equal(["The headline field is required."], errors["title"]);
        }
    }

    [Fact]
    public void ClearCaches_Drops_The_Cached_Validation_Lines()
    {
        var translator = TranslatorWith("headline", "título", "Each item needs a name.", "Cada item precisa de nome.");
        var messages = new ValidationMessages(translator, "en");
        var first = messages.AttributeLines();
        Assert.Same(first, messages.AttributeLines());
        translator.ClearCaches();
        var rebuilt = messages.AttributeLines();
        Assert.NotSame(first, rebuilt);
        Assert.Equal("headline", rebuilt["title"]);
    }
}

/// <summary>Review probes: P4's indexed <c>Php.Strtr</c> against outputs of PHP's own <c>strtr($text, $pairs)</c>.</summary>
public sealed class PhpStrtrP4Tests
{
    private static string Strtr(string text, params string[] pairs)
    {
        var list = new List<KeyValuePair<string, string>>();
        for (var i = 0; i < pairs.Length; i += 2)
            list.Add(new(pairs[i], pairs[i + 1]));
        return Php.Strtr(text, list);
    }

    [Theory]
    // The PHP manual's examples.
    [InlineData("Hi all, I said hello", "Hello all, I said hi", new[] { "Hi", "Hello", "hello", "hi" })]
    [InlineData("hi all, I said hello", "hello all, I said hi", new[] { "hello", "hi", "hi", "hello" })]
    // The longest key at a position wins, whatever the order of the pairs.
    [InlineData("aaa", "21", new[] { "a", "1", "aa", "2" })]
    [InlineData("aaa", "21", new[] { "aa", "2", "a", "1" })]
    [InlineData("abc", "X", new[] { "a", "1", "abc", "X" })]
    // Overlapping keys: the match at the earlier position is taken, and replaced text is never scanned again.
    [InlineData("abcd", "1cd", new[] { "ab", "1", "bcd", "2" })]
    [InlineData("ab", "ba", new[] { "a", "b", "b", "a" })]
    [InlineData(":attribute :attributes", "X Ys", new[] { ":attribute", "X", ":attributes", "Ys" })]
    // An empty key is ignored (PHP 8).
    [InlineData("abc", "ayc", new[] { "", "x", "b", "y" })]
    // Surrogate pairs: matched as whole keys, never split.
    [InlineData("a\U0001F600b\U0001F600", "a:)b:)", new[] { "\U0001F600", ":)" })]
    [InlineData("\U0001F600\U0001F601", "x\U0001F601", new[] { "\U0001F600", "x" })]
    // No match, and a key longer than what is left of the text.
    [InlineData("abc", "abc", new[] { "x", "y", "bcd", "z" })]
    public void Matches_PHP(string text, string expected, string[] pairs)
        => Assert.Equal(expected, Strtr(text, pairs));
}

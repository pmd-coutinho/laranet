using System.Collections.Immutable;
using LaraNet.Generators.Validation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace LaraNet.Tests;

/// <summary>M15: the build-time checks of rule strings (LN200-LN208) and the generated form data.</summary>
public sealed class ValidationGeneratorM15Tests
{
    private const string Prelude = """
        using System;
        using System.Collections.Generic;
        using LaraNet.Core.Http;
        using LaraNet.Core.Validation;
        namespace App;
        public sealed record Item(string Name, int Qty);
        """;

    private static (ImmutableArray<Diagnostic> Diagnostics, string Source, string Text) Run(string code)
    {
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => MetadataReference.CreateFromFile(a.Location))
            .Append(MetadataReference.CreateFromFile(typeof(LaraNet.Core.Validation.RuleSet).Assembly.Location))
            .Append(MetadataReference.CreateFromFile(typeof(Microsoft.AspNetCore.Http.IFormFile).Assembly.Location));
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var text = Prelude + code;
        var compilation = CSharpCompilation.Create("M15Generator", [CSharpSyntaxTree.ParseText(text, parseOptions)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var driver = CSharpGeneratorDriver.Create([new ValidationGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var compileErrors = output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(compileErrors.Count == 0, string.Join(Environment.NewLine, compileErrors));
        return (diagnostics, string.Concat(driver.GetRunResult().GeneratedTrees.Select(static t => t.ToString())), text);
    }

    private static string At(Diagnostic d, string text) => text.Substring(d.Location.SourceSpan.Start, d.Location.SourceSpan.Length);

    [Fact]
    public void AValidForm_HasNoDiagnostics_AndRegistersItsData()
    {
        var (diagnostics, source, _) = Run("""
            public sealed record Order(string Email, List<Item> Items, Dictionary<string, int>? Extra, Microsoft.AspNetCore.Http.IFormFile? Photo) : IFormRequest
            {
                public RuleSet Rules() => new()
                {
                    ["email"] = "required|email|max:255",
                    ["items"] = ["required", "array", "min:1"],
                    ["items.*.name"] = "required|string|regex:/^[a-z]+$/i",
                    ["items.*.qty"] = "integer|between:1,10",
                    ["extra.*"] = "integer",
                    ["photo"] = ["nullable", Rule.ImageFile(), "max:2048"],
                    ["email_confirmation"] = "same:email",
                };
            }
            """);
        Assert.DoesNotContain(diagnostics, static d => d.Id != "LN203");
        Assert.Contains("FormValidationData.Register<global::App.Order>", source);
        Assert.Contains("\"items\"", source);
    }

    [Theory]
    [InlineData("required|emial", "LN200", "emial")]
    [InlineData("alpha_numeric", "LN200", "alpha_numeric")]
    [InlineData("size", "LN201", "size")]
    [InlineData("between:1", "LN201", "between:1")]
    [InlineData("max:1,2", "LN208", "max:1,2")]
    [InlineData("max:abc", "LN202", "max:abc")]
    [InlineData("required_if:nothere,1", "LN206", "required_if:nothere,1")]
    [InlineData("array", "LN205", "array")]
    [InlineData("string|image", "LN205", "image")]
    public void ARuleString_IsCheckedAtItsPosition(string rules, string id, string span)
    {
        var (diagnostics, _, text) = Run($$"""
            public sealed record Form(string Name) : IFormRequest
            {
                public RuleSet Rules() => new() { ["name"] = "{{rules}}" };
            }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(id, diagnostic.Id);
        Assert.Equal(span, At(diagnostic, text));
    }

    [Fact]
    public void ARegexThatDoesNotConvert_IsAnError()
    {
        var (diagnostics, _, text) = Run("""
            public sealed record Form(string Name) : IFormRequest
            {
                public RuleSet Rules() => new() { ["name"] = ["regex:/(?R)/"] };
            }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("LN202", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("\"regex:/(?R)/\"", At(diagnostic, text));
    }

    [Fact]
    public void KeysAreCheckedAgainstTheFormsMembers()
    {
        var (diagnostics, _, _) = Run("""
            public sealed record Form(string Name, int Count, List<Item> Items) : IFormRequest
            {
                public RuleSet Rules() => new()
                {
                    ["nmae"] = "required",
                    ["count.*"] = "integer",
                    ["name.first"] = "string",
                    ["items.*.price"] = "integer",
                    ["items.*.qty"] = "string",
                    ["count"] = "boolean|integer",
                };
            }
            """);
        Assert.Equal(["LN203", "LN204", "LN204", "LN203", "LN205"], diagnostics.Select(static d => d.Id));
        Assert.Contains("'Form' has no member 'nmae'", diagnostics[0].GetMessage());
        Assert.Contains("which is an integer", diagnostics[1].GetMessage());
    }

    [Fact]
    public void CollectionInitializers_AndBlockBodies_AreRead()
    {
        var (diagnostics, _, text) = Run("""
            public sealed record Form(string Name) : IFormRequest
            {
                public RuleSet Rules()
                {
                    var rules = new RuleSet { { "name", "required|strng" } };
                    return new RuleSet { { "name", "required|strin" } };
                }
            }
            """);
        Assert.Equal("strin", At(Assert.Single(diagnostics), text));
    }

    [Fact]
    public void AnInaccessibleForm_IsAnError()
    {
        var (diagnostics, source, _) = Run("""
            public static class Outer
            {
                private sealed record Hidden(string Name) : IFormRequest
                {
                    public RuleSet Rules() => new() { ["name"] = "required" };
                }
            }
            """);
        Assert.Equal("LN207", Assert.Single(diagnostics).Id);
        Assert.DoesNotContain("Hidden", source);
    }

    [Fact]
    public void ADerivedForm_GetsItsOwnData_AndTheBaseIsCheckedOnce()
    {
        var (diagnostics, source, _) = Run("""
            public record BaseForm(string Name) : IFormRequest
            {
                public virtual RuleSet Rules() => new() { ["name"] = "required|nope" };
            }
            public sealed record Derived(string Name, string Extra) : BaseForm(Name);
            """);
        Assert.Equal("LN200", Assert.Single(diagnostics).Id);
        Assert.Contains("Register<global::App.BaseForm>", source);
        Assert.Contains("Register<global::App.Derived>", source);
    }

    [Fact]
    public void FormsWithoutRules_GetNothing()
    {
        var (diagnostics, source, _) = Run("""
            public sealed record Form(string Name) : IFormRequest
            {
                public Dictionary<string, string[]>? Validate() => null;
            }
            """);
        Assert.Empty(diagnostics);
        Assert.Equal(string.Empty, source);
    }

    [Fact]
    public void QueryNames_AndJsonNames_AreTheDataKeys()
    {
        var (diagnostics, source, _) = Run("""
            public sealed record Search(
                [property: System.Text.Json.Serialization.JsonPropertyName("q_text")] string? Query,
                [LaraNet.Core.Routing.FromQuery(Name = "per_page")] int? PerPage,
                string? URLValue) : IFormRequest
            {
                public RuleSet Rules() => new() { ["q_text"] = "string", ["per_page"] = "integer", ["urlValue"] = "url" };
            }
            """);
        Assert.Empty(diagnostics);
        Assert.Contains("\"q_text\"", source);
        Assert.Contains("\"per_page\"", source);
        Assert.Contains("\"urlValue\"", source);
    }

    // -------------------------------------------------------------------------------- review fixes (M4, m2, m5)

    [Fact]
    public void Review_M4_ADerivedRecordsRules_ThatDoNotImplementTheInterface_AreLN209()
    {
        var (diagnostics, _, text) = Run("""
            public record Base(string Name) : IFormRequest
            {
                public Dictionary<string, string[]>? Validate() => null;
            }
            public sealed record Derived(string Name) : Base(Name)
            {
                public RuleSet Rules() => new() { ["name"] = "required|email" };
            }
            """);
        var d = Assert.Single(diagnostics, static d => d.Id == "LN209");
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
        Assert.Equal("Rules", At(d, text));
        Assert.Contains("list IFormRequest again", d.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Review_M4_AWrongReturnTypeOrAField_IsLN209_WithTheExpectedSignature()
    {
        var (diagnostics, _, text) = Run("""
            public sealed record Form(string Name) : IFormRequest
            {
                public RuleSet Rules() => new() { ["name"] = "required|email" };
                public Dictionary<string, string> Messages() => new() { ["name.email"] = "CUSTOM" };
                public Dictionary<string, string> Attributes() => new();
                public bool StopOnFirstFailure = true;
            }
            """);
        var found = diagnostics.Where(static d => d.Id == "LN209").Select(d => At(d, text)).Order().ToArray();
        Assert.Equal(["Attributes", "Messages", "StopOnFirstFailure"], found);
        var messages = diagnostics.Single(d => d.Id == "LN209" && At(d, text) == "Messages");
        Assert.Contains("IReadOnlyDictionary<string, string>? Messages()", messages.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Review_M4_RelistingTheInterface_OrOverriding_IsNotLN209()
    {
        var (diagnostics, source, _) = Run("""
            public record Base(string Name) : IFormRequest
            {
                public Dictionary<string, string[]>? Validate() => null;
                public virtual RuleSet? Rules() => null;
            }
            public sealed record Relisted(string Name) : Base(Name), IFormRequest
            {
                public new RuleSet Rules() => new() { ["name"] = "required" };
            }
            public sealed record Overriding(string Name) : Base(Name)
            {
                public override RuleSet? Rules() => new() { ["name"] = "required" };
            }
            public sealed record Explicit(string Name) : Base(Name), IFormRequest
            {
                RuleSet? IFormRequest.Rules() => new() { ["name"] = "required" };
            }
            """);
        Assert.DoesNotContain(diagnostics, static d => d.Id == "LN209");
        Assert.Contains("Register<global::App.Relisted>", source);
        Assert.Contains("Register<global::App.Overriding>", source);
    }

    [Fact]
    public void Review_m2_ConfirmedWithoutAConfirmationMember_IsLN210()
    {
        var (diagnostics, _, text) = Run("""
            public sealed record Signup(string Password, string PasswordConfirmation, string Pin) : IFormRequest
            {
                public RuleSet Rules() => new() { ["password"] = "required|confirmed", ["pin"] = "confirmed:pinAgain" };
            }
            public sealed record Fixed(string Password, [property: System.Text.Json.Serialization.JsonPropertyName("password_confirmation")] string PasswordConfirmation) : IFormRequest
            {
                public RuleSet Rules() => new() { ["password"] = "required|confirmed" };
            }
            """);
        var found = diagnostics.Where(static d => d.Id == "LN210").ToArray();
        Assert.Equal(2, found.Length);
        Assert.Equal("confirmed", At(found[0], text));
        Assert.Contains("'password_confirmation'", found[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains("'pinAgain'", found[1].GetMessage(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("When", "numeric", true)]
    [InlineData("When", "alpha", true)]
    [InlineData("When", "integer", true)]
    [InlineData("When", "email", true)]
    [InlineData("When", "date", false)]
    [InlineData("When", "string", false)]
    [InlineData("When", "alpha_dash", false)]
    [InlineData("Id", "email", true)]
    [InlineData("Id", "numeric", true)]
    [InlineData("Id", "boolean", true)]
    [InlineData("Id", "uuid", false)]
    [InlineData("Id", "alpha_dash", false)]
    [InlineData("Count", "alpha_num", false)]
    public void Review_m5_RulesThatNeverPassOnDatesAndGuids_AreLN205(string member, string rule, bool reported)
    {
        var (diagnostics, _, _) = Run($$"""
            public sealed record Form(DateTime When, Guid Id, int Count) : IFormRequest
            {
                public RuleSet Rules() => new() { ["{{char.ToLowerInvariant(member[0]) + member[1..]}}"] = "{{rule}}" };
            }
            """);
        Assert.Equal(reported, diagnostics.Any(static d => d.Id == "LN205"));
    }

    [Theory]
    [InlineData("requird", "required")]
    [InlineData("emial", "email")]
    [InlineData("REQUIRED", "required")]
    [InlineData("nulable", "nullable")]
    public void Review_m5_LN200_SuggestsTheNearestRule(string typo, string suggestion)
    {
        var (diagnostics, _, _) = Run($$"""
            public sealed record Form(string Name) : IFormRequest
            {
                public RuleSet Rules() => new() { ["name"] = "{{typo}}" };
            }
            """);
        var d = Assert.Single(diagnostics, static d => d.Id == "LN200");
        Assert.Contains($"did you mean '{suggestion}'", d.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
    }
}

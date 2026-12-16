using System.Text;
using Xunit;
using System.Text.Json;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Validation;

namespace LaraNet.Tests;

/// <summary>
/// M15: the validator's API (Laravel's Validator features), rule objects, the PCRE converter and current_password.
/// The rule behaviour itself is checked against Laravel's recorded output in <see cref="ValidationConformanceM15Tests"/>.
/// </summary>
public sealed class ValidationM15Tests
{
    internal static ValidationArray Data(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ValidationArray.FromJson(document.RootElement);
    }

    private static Dictionary<string, string[]> Errors(string json, RuleSet rules)
        => Validator.Make(Data(json), rules).Errors.ToDictionary();

    [Fact]
    public void Bail_StopsAnAttributeAtItsFirstFailure()
    {
        var rules = new RuleSet { ["age"] = "bail|integer|min:18" };
        Assert.Equal(["The age field must be an integer."], Errors("""{"age":"x"}""", rules)["age"]);
        Assert.Equal(2, Errors("""{"age":"x"}""", new RuleSet { ["age"] = "integer|min:18" })["age"].Length);
    }

    [Fact]
    public void StopOnFirstFailure_StopsAtTheFirstFailingAttribute()
    {
        var validator = Validator.Make(Data("""{"a":"","b":""}"""), new RuleSet { ["a"] = "required", ["b"] = "required" })
            .StopOnFirstFailure();
        Assert.Equal(["a"], validator.Errors.Keys);
    }

    [Fact]
    public void Sometimes_Nullable_AndExclude()
    {
        Assert.Empty(Errors("{}", new RuleSet { ["name"] = "sometimes|required|string" }));
        Assert.Single(Errors("""{"name":""}""", new RuleSet { ["name"] = "sometimes|required|string" }));
        Assert.Empty(Errors("""{"name":null}""", new RuleSet { ["name"] = "nullable|string|max:3" }));
        Assert.Single(Errors("""{"name":null}""", new RuleSet { ["name"] = "string|max:3" }));

        var validator = Validator.Make(Data("""{"kind":"a","extra":"x"}"""),
            new RuleSet { ["kind"] = "required", ["extra"] = "exclude_if:kind,a|required" });
        Assert.True(validator.Passes());
        Assert.False(validator.Validated().ContainsKey("extra"));
    }

    [Fact]
    public void Validated_AndSafe_KeepOnlyTheAttributesWithRules()
    {
        var validator = Validator.Make(Data("""{"name":"Ann","admin":true,"tags":["a","b"],"meta":{"x":1,"y":2}}"""),
            new RuleSet { ["name"] = "required", ["tags"] = "array", ["tags.*"] = "string", ["meta"] = "array", ["meta.x"] = "integer" });
        var validated = validator.Validated();
        // Laravel appends the expanded wildcard keys after the others, so tags comes last.
        Assert.Equal(["name", "meta", "tags"], validated.Keys);
        var meta = Assert.IsType<ValidationArray>(validated["meta"]);
        Assert.Equal(["x"], meta.Keys);
        Assert.Equal("Ann", validator.Safe()["name"]);
        Assert.Equal(["name"], validator.Safe().Only("name").Keys);
    }

    [Fact]
    public void Validate_ThrowsWithLaravelsSummary()
    {
        var validator = Validator.Make(Data("{}"), new RuleSet { ["a"] = "required", ["b"] = "required", ["c"] = "required" });
        var exception = Assert.Throws<ValidationException>(() => validator.Validate());
        Assert.Equal("The a field is required. (and 2 more errors)", exception.Message);
        Assert.Equal("default", exception.ErrorBag);
        Assert.Equal("named", Assert.Throws<ValidationException>(() => validator.ValidateWithBag("named")).ErrorBag);
    }

    [Fact]
    public void Wildcards_ExpandOverArraysAndNameTheItem()
    {
        var errors = Errors("""{"items":[{"name":"ok"},{"name":""},{}]}""",
            new RuleSet { ["items"] = "required|array|min:1", ["items.*.name"] = "required|string" });
        Assert.Equal(["items.1.name", "items.2.name"], errors.Keys);
        Assert.Equal(["The items.1.name field is required."], errors["items.1.name"]);
    }

    [Fact]
    public void CustomMessagesAndAttributes_FollowLaravelsLookupOrder()
    {
        var validator = Validator.Make(Data("""{"email":"x","name":""}"""),
            new RuleSet { ["email"] = "email", ["name"] = "required" },
            messages: new Dictionary<string, string> { ["email.email"] = "Bad :attribute.", ["required"] = "Need :attribute!" },
            attributes: new Dictionary<string, string> { ["email"] = "e-mail address" });
        Assert.Equal(["Bad e-mail address."], validator.Errors.Get("email"));
        Assert.Equal(["Need name!"], validator.Errors.Get("name"));
    }

    [Fact]
    public void AfterHooks_AddFailures()
    {
        var validator = Validator.Make(Data("""{"a":"1"}"""), new RuleSet { ["a"] = "required" })
            .After(v => v.Errors.Add("a", "Something else is wrong."));
        Assert.Equal(["Something else is wrong."], validator.Errors.Get("a"));
    }

    [Fact]
    public void SometimesWithACallback_AddsRulesConditionally()
    {
        var validator = Validator.Make(Data("""{"type":"company","vat":""}"""), new RuleSet { ["type"] = "required" });
        validator.Sometimes("vat", "required", (input, _) => Equals(input.Data["type"], "company"));
        Assert.True(validator.Fails());
        Assert.True(validator.Errors.Has("vat"));
    }

    [Fact]
    public void RuleObjects_ClosuresCustomRulesAndForEach()
    {
        var rules = new RuleSet
        {
            ["code"] = [Rule.Closure((attribute, value, fail) => { if (value is not "ok") fail($"The {attribute} is not ok."); })],
            ["shout"] = [new Uppercase()],
            ["items.*"] = [Rule.ForEach((value, attribute) => value is long ? "integer|max:10" : "string")],
        };
        var errors = Errors("""{"code":"no","shout":"quiet","items":[5,50,"x"]}""", rules);
        Assert.Equal(["The code is not ok."], errors["code"]);
        Assert.Equal(["The shout must be uppercase."], errors["shout"]);
        Assert.Equal(["items.1"], errors.Keys.Where(static k => k.StartsWith("items", StringComparison.Ordinal)));
    }

    private sealed class Uppercase : ValidationRule
    {
        public override void Validate(string attribute, object? value, Action<string> fail)
        {
            if (value is string text && text != text.ToUpperInvariant())
                fail($"The {attribute} must be uppercase.");
        }
    }

    [Fact]
    public void TypedRuleBuilders_InEnumPasswordDimensionsWhen()
    {
        Assert.Single(Errors("""{"s":"x"}""", new RuleSet { ["s"] = [Rule.In("a", "b")] }));
        Assert.Empty(Errors("""{"s":"b"}""", new RuleSet { ["s"] = [Rule.In("a", "b")] }));
        Assert.Empty(Errors("""{"p":"low"}""", new RuleSet { ["p"] = [Rule.Enum<Level>()] }));
        Assert.Single(Errors("""{"p":"nope"}""", new RuleSet { ["p"] = [Rule.Enum<Level>()] }));
        var password = Errors("""{"password":"abc"}""", new RuleSet { ["password"] = [Rule.Password.MixedCase().Numbers()] });
        Assert.Equal(3, password["password"].Length);
        Assert.Empty(Errors("""{"a":""}""", new RuleSet { ["a"] = [Rule.When(false, "required")] }));
        Assert.Single(Errors("""{"a":""}""", new RuleSet { ["a"] = [Rule.When(true, "required")] }));
    }

    private enum Level
    {
        Low,
        High,
    }

    [Fact]
    public void Extend_RegistersARuleAndItsMessage()
    {
        Validator.Extend("m15_even", static (_, value, _, _) => value is long n && n % 2 == 0, "The :attribute must be even.");
        Assert.Equal(["The n must be even."], Errors("""{"n":3}""", new RuleSet { ["n"] = "m15_even" })["n"]);
        Assert.Empty(Errors("""{"n":4}""", new RuleSet { ["n"] = "m15_even" }));
    }

    [Fact]
    public void FilterRules_KeepsTheExpandedAttributes()
    {
        var validator = Validator.Make(Data("""{"a":"","items":[{"n":""},{"n":""}]}"""),
            new RuleSet { ["a"] = "required", ["items.*.n"] = "required" });
        validator.FilterRules(static key => key == "items.1.n");
        Assert.Equal(["items.1.n"], validator.Errors.Keys);
    }

    [Fact]
    public void Files_SizeIsKilobytesAndTheTypeComesFromTheContent()
    {
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");
        var data = new ValidationArray();
        data.Set("avatar", ValidationFile.FromBytes("avatar.txt", png));
        data.Set("doc", ValidationFile.FromBytes("doc.pdf", new byte[3000]));
        var validator = Validator.Make(data, new RuleSet
        {
            ["avatar"] = "image|dimensions:min_width=1",
            ["doc"] = ["file", "max:2", FileRule.Types("pdf")],
        });
        Assert.False(validator.Errors.Has("avatar"));
        Assert.Contains("The doc field must not be greater than 2 kilobytes.", validator.Errors.Get("doc"));
    }

    [Fact]
    public void CurrentPassword_AsksTheRegisteredVerifier()
    {
        var services = new ServiceProviderStub(new PasswordVerifier("secret"));
        var ok = Validator.Make(Data("""{"p":"secret"}"""), new RuleSet { ["p"] = "current_password" }, services: services);
        Assert.True(ok.Passes());
        var bad = Validator.Make(Data("""{"p":"guess"}"""), new RuleSet { ["p"] = "current_password:web" }, services: services);
        Assert.Equal(["The password is incorrect."], bad.Errors.Get("p"));
        Assert.Throws<InvalidOperationException>(() => Validator.Make(Data("""{"p":"x"}"""), new RuleSet { ["p"] = "current_password" }).Passes());
    }

    private sealed class PasswordVerifier(string password) : ICurrentPasswordVerifier
    {
        public bool Check(object? value, string? guard) => value as string == password;
    }

    internal sealed class ServiceProviderStub(params object[] services) : IServiceProvider
    {
        public object? GetService(Type serviceType) => services.FirstOrDefault(serviceType.IsInstanceOfType);
    }

    [Fact]
    public void Messages_FollowTheTranslatorsLocale()
    {
        var catalog = new TranslationCatalogBuilder()
            .AddAssembly(typeof(ValidationMessages).Assembly, "laranet/framework/lang/")
            .AddLines(new Dictionary<string, string> { ["validation.required"] = "O campo :attribute é obrigatório." }, "pt")
            .Build();
        var messages = new ValidationMessages(new Translator(catalog, "pt", "en"), "pt");
        var validator = Validator.Make(Data("{}"), new RuleSet { ["nome"] = "required" }, translator: messages);
        Assert.Equal(["O campo nome é obrigatório."], validator.Errors.Get("nome"));
    }

    // ------------------------------------------------------------------------------------------------ PCRE

    [Theory]
    [InlineData("/^[a-z]+$/", "abc", true)]
    [InlineData("/^[a-z]+$/", "ABC", false)]
    [InlineData("/^[a-z]+$/i", "ABC", true)]
    [InlineData("#^\\d{3}$#", "123", true)]
    [InlineData("/^\\d+$/", "١٢٣", false)]
    [InlineData("/^\\d+$/u", "١٢٣", true)]
    [InlineData("/^\\w+$/", "café", false)]
    [InlineData("/^\\w+$/u", "café", true)]
    [InlineData("/^[[:alpha:]]+$/", "abc", true)]
    [InlineData("/^a++b$/", "aab", true)]
    [InlineData("/^(?P<y>\\d{4})-(?P=y)$/", "2024-2024", true)]
    [InlineData("/^\\x{41}$/u", "A", true)]
    [InlineData("{^a.c$}s", "a\nc", true)]
    [InlineData("/^abc$/", "abc\n", true)]
    [InlineData("/^abc$/D", "abc\n", false)]
    [InlineData("/^\\Qa.b\\E$/", "a.b", true)]
    [InlineData("/^\\Qa.b\\E$/", "axb", false)]
    public void RegexRule_ConvertsPatternsAsPhpMatchesThem(string pattern, string input, bool matches)
    {
        // A pattern the linear engine cannot run (here the backreference) runs on the backtracking engine with a
        // 25 ms wall-clock limit, which a loaded machine can hit on any input. That answer (null, PHP's false) says
        // nothing about the conversion, so only it is retried; a wrong conversion answers 0 or 1 every time.
        const int Attempts = 5;
        var compiled = LaraNet.Core.Validation.Internal.PcreRegex.Get(pattern);
        int? result = null;
        for (var attempt = 0; attempt < Attempts && result is null; attempt++)
            result = compiled.Match(input, new LaraNet.Core.Validation.Internal.RegexBudget());
        Assert.Equal(matches ? 1 : 0, result);

        // Through the rule: a timeout makes it fail, so a run that fails where a match is expected is tried again.
        var passes = !matches;
        for (var attempt = 0; attempt < Attempts && passes != matches; attempt++)
        {
            var data = new ValidationArray();
            data.Set("a", input);
            passes = Validator.Make(data, new RuleSet { ["a"] = new RuleItem[] { "regex:" + pattern } }).Passes();
        }
        Assert.Equal(matches, passes);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("/abc")]
    [InlineData("/abc/U")]
    [InlineData("/(?R)/")]
    [InlineData("/a(*SKIP)b/")]
    [InlineData("/\\Kx/")]
    [InlineData("/abc/q")]
    public void RegexRule_ThrowsLikePregMatch_OnWhatItCannotConvert(string pattern)
    {
        var data = new ValidationArray();
        data.Set("a", "x");
        var exception = Assert.Throws<InvalidOperationException>(() => Validator.Make(data, new RuleSet { ["a"] = new RuleItem[] { "regex:" + pattern } }).Passes());
        Assert.StartsWith("preg_match()", exception.Message);
    }

    [Fact]
    public void AnInvalidRegexRule_ThrowsLikePregMatch()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => Errors("""{"a":"x"}""", new RuleSet { ["a"] = ["regex:/abc"] }));
        Assert.StartsWith("preg_match()", exception.Message);
    }

    [Fact]
    public void ARuleWithTooFewParameters_ThrowsLikeLaravel()
        => Assert.Throws<InvalidOperationException>(() => Errors("""{"a":"x"}""", new RuleSet { ["a"] = "size" }));
}

/// <summary>M15: form requests with Rules(), run as the dispatcher runs them.</summary>
public sealed partial class FormRulesM15Tests
{
    public sealed record Address(string? Street, string? Zip);

    public sealed record OrderLine(string? Sku, int Quantity);

    public sealed record OrderForm(string? Email, int? Count, Address? Shipping, List<OrderLine>? Lines, Dictionary<string, int>? Extras, string[]? Tags, Guid? Ref, DateTimeOffset? At)
        : IFormRequest
    {
        public RuleSet Rules() => new()
        {
            ["email"] = "required|email",
            ["count"] = "integer|between:1,10",
            ["shipping.zip"] = "required|digits:5",
            ["lines"] = "required|array|min:1",
            ["lines.*.sku"] = "required|string",
            ["lines.*.quantity"] = "integer|min:1",
            ["extras.*"] = "integer|max:3",
            ["tags.*"] = "distinct",
            ["ref"] = "uuid",
            ["at"] = "date",
        };

        public IReadOnlyDictionary<string, string> Attributes() => new Dictionary<string, string> { ["shipping.zip"] = "postcode" };

        public IReadOnlyDictionary<string, string> Messages() => new Dictionary<string, string> { ["lines.*.sku.required"] = "Each line needs a SKU." };
    }

    [Fact]
    public void TheGeneratedData_HoldsEveryMemberByJsonName()
    {
        var form = new OrderForm("a@b.co", 2, new Address("Main", "12345"), [new OrderLine("x", 1)], new() { ["gift"] = 1 }, ["a"],
            Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"), new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        var data = FormValidationData.For(form);
        Assert.Equal(["email", "count", "shipping", "lines", "extras", "tags", "ref", "at"], data.Keys);
        Assert.Equal(2L, data["count"]);
        Assert.Equal("12345", Assert.IsType<ValidationArray>(data["shipping"])["zip"]);
        Assert.Equal(1L, Assert.IsType<ValidationArray>(Assert.IsType<ValidationArray>(data["lines"])["0"])["quantity"]);
        Assert.Equal("0f8fad5b-d9cb-469f-a165-70867728950e", data["ref"]);
        Assert.Equal("2026-12-15T10:00:00+00:00", data["at"]);
        Assert.Null(FormValidation.Run(form, ValidationMessages.Default));
    }

    [Fact]
    public void NullMembersAreMissingKeys_AndNestedRulesReportByPath()
    {
        var form = new OrderForm(null, 20, new Address(null, "12"), [new OrderLine(null, 0)], new() { ["gift"] = 9 }, ["a", "a"], null, null);
        var errors = FormValidation.Run(form, ValidationMessages.Default)!;
        Assert.False(FormValidationData.For(form).ContainsKey("email"));
        Assert.Equal(["The email field is required."], errors["email"]);
        Assert.Equal(["The count field must be between 1 and 10."], errors["count"]);
        Assert.Equal(["The postcode field must be 5 digits."], errors["shipping.zip"]);
        Assert.Equal(["Each line needs a SKU."], errors["lines.0.sku"]);
        Assert.Equal(["The lines.0.quantity field must be at least 1."], errors["lines.0.quantity"]);
        Assert.Equal(["The extras.gift field must not be greater than 3."], errors["extras.gift"]);
        Assert.Equal(["The tags.0 field has a duplicate value.", ], errors["tags.0"]);
    }

    public sealed record HookedForm(string? Name, string? Nickname) : IFormRequest
    {
        public RuleSet Rules() => new() { ["name"] = "required|string|min:3", ["nickname"] = "string" };

        public bool StopOnFirstFailure => true;

        public void PrepareForValidation(ValidationArray data)
        {
            if (data["name"] is string name)
                data.Set("name", name.Trim());
        }

        public void WithValidator(Validator validator)
            => validator.After(v => { if (Equals(v.GetValue("nickname"), "root")) v.Errors.Add("nickname", "Reserved."); });

        public Dictionary<string, string[]>? Validate()
            => Name == "admin" ? new() { ["name"] = ["Taken."] } : null;
    }

    [Fact]
    public void PrepareForValidation_WithValidator_AndTheHandWrittenEscapeHatch()
    {
        Assert.Equal(["The name field must be at least 3 characters."], FormValidation.Run(new HookedForm("  ab  ", null), ValidationMessages.Default)!["name"]);
        Assert.Equal(["Reserved."], FormValidation.Run(new HookedForm("abc", "root"), ValidationMessages.Default)!["nickname"]);
        Assert.Equal(["Taken."], FormValidation.Run(new HookedForm("admin", null), ValidationMessages.Default)!["name"]);
        Assert.Null(FormValidation.Run(new HookedForm("abcd", "x"), ValidationMessages.Default));
    }

    [Fact]
    public void ValidateOnly_KeepsTheRuleKeysItMatches_AsLaravelFiltersPrecognitiveRules()
    {
        var rules = new RuleSet { ["a"] = "required", ["items.*.n"] = "required", ["b.c"] = "required" };
        Assert.Equal(["items.*.n"], FormValidation.FilterPrecognitiveRules(rules, "items.*.n").Select(static r => r.Key));
        Assert.Equal(["a", "b.c"], FormValidation.FilterPrecognitiveRules(rules, "a,b.c").Select(static r => r.Key));
        Assert.Empty(FormValidation.FilterPrecognitiveRules(rules, "items.0.n"));
    }

    [Fact]
    public void HtmlForms_AreReadAsPhpReadsThem()
    {
        var files = new Microsoft.AspNetCore.Http.FormFileCollection
        {
            new Microsoft.AspNetCore.Http.FormFile(new MemoryStream("hi"u8.ToArray()), 0, 2, "docs[]", "a.txt"),
        };
        var form = new Microsoft.AspNetCore.Http.FormCollection(new()
        {
            ["items[0][name]"] = "first",
            ["items[1][name]"] = "second",
            ["tags[]"] = new(["a", "b"]),
            ["first.name"] = "Ann",
            ["plain"] = new(["x", "y"]),
            ["photo"] = "",
        }, files);
        var data = FormValidationData.FromForm(form);
        Assert.Equal(["items", "tags", "first_name", "plain", "photo", "docs"], data.Keys);
        Assert.Equal("second", Assert.IsType<ValidationArray>(Assert.IsType<ValidationArray>(data["items"])["1"])["name"]);
        Assert.Equal(["0", "1"], Assert.IsType<ValidationArray>(data["tags"]).Keys);
        Assert.Equal("y", data["plain"]);
        Assert.IsType<ValidationFile>(Assert.IsType<ValidationArray>(data["docs"])["0"]);
        var validator = Validator.Make(data, new RuleSet { ["photo"] = "required|file", ["docs.*"] = "file|max:1", ["items.*.name"] = "required|string" });
        Assert.Equal(["photo"], validator.Errors.Keys);
    }

    [Fact]
    public void AFormWithoutRules_KeepsItsHandWrittenValidation()
    {
        var form = new PlainForm("");
        Assert.Equal(["Name please."], FormValidation.Run(form, ValidationMessages.Default)!["name"]);
    }

    private sealed record PlainForm(string Name) : IFormRequest
    {
        public Dictionary<string, string[]>? Validate() => Name.Length == 0 ? new() { ["name"] = ["Name please."] } : null;
    }
}

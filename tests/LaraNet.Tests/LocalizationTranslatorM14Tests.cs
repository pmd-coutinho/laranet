extern alias Sample;

using LaraNet.Core.Localization;
using Xunit;

namespace LaraNet.Tests;

/// <summary>
/// M14 parity: Laravel 12.x's <c>TranslationTranslatorTest</c> and <c>TranslationFileLoaderTest</c>, ported to the
/// JSON catalog (the PHP tests mock the loader; these write the same lines to files), plus the validation messages
/// of <c>FormatsMessages</c>.
/// </summary>
public sealed class LocalizationTranslatorM14Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "laranet-m14-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    /// <summary>Writes files under a new folder of the test's root and returns the folder.</summary>
    private string Files(string name, params (string Path, string Json)[] files)
    {
        var dir = Path.Combine(_root, name);
        foreach (var (path, json) in files)
        {
            var full = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, json);
        }
        Directory.CreateDirectory(dir);
        return dir;
    }

    private Translator FromFiles(string locale, string? fallback, params (string Path, string Json)[] files)
    {
        var options = new TranslatorOptions { Locale = locale, FallbackLocale = fallback, IncludeFrameworkLines = false };
        options.AddPath(Files("lang", files));
        return options.Build();
    }

    // ------------------------------------------------------------------------------------------ Translator

    [Fact]
    public void SetLocaleRejectsPathTraversal()
    {
        foreach (var locale in new[] { "../../../etc", "en/../..", "..\\windows", "en\0x" })
            Assert.StartsWith("Invalid characters present in locale.", Assert.Throws<ArgumentException>(() => Translator.ValidateLocale(locale)).Message);
        Assert.Throws<ArgumentException>(() => new TranslatorOptions { Locale = "../x" }.Build());
    }

    [Fact]
    public void HasMethodReturnsFalseWhenReturnedTranslationIsNull()
    {
        var t = FromFiles("en", null, ("en/foo.json", """{ "foo": "bar" }"""));
        Assert.True(t.Has("foo.foo"));
        Assert.False(t.Has("foo.bar"));
        Assert.False(t.Has("missing.key"));
    }

    [Fact]
    public void GetMethodProperlyLoadsAndRetrievesItem()
    {
        var t = NamespaceFoo();
        Assert.Equal("breeze bar", t.Get("foo::bar.baz", ("foo", "bar")));
        Assert.Equal("foo", t.Get("foo::bar.foo"));
        // Laravel returns ['tree bar', 'breeze bar'] for the array item; LaraNet's Get returns the key and GetGroup the lines.
        Assert.Equal("foo::bar.qux", t.Get("foo::bar.qux", ("foo", "bar")));
        var group = t.GetGroup("foo::bar.qux");
        Assert.NotNull(group);
        Assert.Equal(["tree :foo", "breeze :foo"], group!.Values.Cast<string>());
    }

    [Fact]
    public void GetMethodProperlyLoadsAndRetrievesArrayItem()
    {
        // Laravel's 'qux' => ['tree :foo', 'breeze :foo', 'beep' => ['rock' => 'tree :foo']]: a PHP array with both
        // list and string keys is a JSON object with the keys "0" and "1".
        var t = new TranslatorOptions { IncludeFrameworkLines = false }
            .AddNamespace("foo", Files("foo-lang", ("en/bar.json", """
                { "qux": { "0": "tree :foo", "1": "breeze :foo", "beep": { "rock": "tree :foo" } } }
                """)))
            .Build();
        Assert.Equal("tree bar", t.Get("foo::bar.qux.beep.rock", ("foo", "bar")));
        Assert.Equal("breeze bar", t.Get("foo::bar.qux.1", ("foo", "bar")));
    }

    [Fact]
    public void GetMethodForNonExistingReturnsSameKey()
    {
        var t = NamespaceFoo();
        Assert.Equal("foo::unknown", t.Get("foo::unknown", ("foo", "bar")));
        Assert.Equal("foo::bar.unknown", t.Get("foo::bar.unknown", ("foo", "bar")));
        Assert.Equal("foo::unknown.bar", t.Get("foo::unknown.bar"));
    }

    /// <summary>Laravel's fixture: the group <c>bar</c> of the namespace <c>foo</c>.</summary>
    private Translator NamespaceFoo()
        => new TranslatorOptions { IncludeFrameworkLines = false }
            .AddNamespace("foo", Files("foo-lang", ("en/bar.json", """
                { "foo": "foo", "baz": "breeze :foo", "qux": ["tree :foo", "breeze :foo"] }
                """)))
            .Build();

    [Fact]
    public void TransMethodProperlyLoadsAndRetrievesItemWithHTMLInTheMessage()
    {
        var t = FromFiles("en", null, ("en/foo.json", """{ "bar": "breeze <p>test</p>" }"""));
        Assert.Equal("breeze <p>test</p>", t.Get("foo.bar"));
    }

    [Fact]
    public void GetMethodProperlyLoadsAndRetrievesItemWithCapitalization()
    {
        var t = FromFiles("en", null, ("en/bar.json", """{ "foo": "foo", "baz": "breeze :0 :Foo :BAR" }"""));
        Assert.Equal("breeze john Bar FOO", t.Get("bar.baz", ("0", "john"), ("foo", "bar"), ("bar", "foo")));
        Assert.Equal("foo", t.Get("bar.foo"));
    }

    [Fact]
    public void GetMethodProperlyLoadsAndRetrievesItemWithLongestReplacementsFirst()
    {
        var t = FromFiles("en", null, ("en/bar.json", """{ "foo": "foo", "baz": "breeze :foo :foobar" }"""));
        Assert.Equal("breeze bar taylor", t.Get("bar.baz", ("foo", "bar"), ("foobar", "taylor")));
        Assert.Equal("breeze foo bar baz taylor", t.Get("bar.baz", ("foo", "foo bar baz"), ("foobar", "taylor")));
    }

    [Fact]
    public void GetMethodProperlyLoadsAndRetrievesItemForFallback()
    {
        var t = FromFiles("en", "lv", ("lv/bar.json", """{ "foo": "foo", "baz": "breeze :foo" }"""));
        Assert.Equal("breeze bar", t.Get("bar.baz", ("foo", "bar")));
        Assert.Equal("foo", t.Get("bar.foo"));
        Assert.Equal("bar.baz", t.Get("bar.baz", [], "en", fallback: false));
    }

    [Fact]
    public void GetMethodProperlyLoadsAndRetrievesItemForGlobalNamespace()
    {
        var t = FromFiles("en", null, ("en/foo.json", """{ "bar": "breeze :foo" }"""));
        Assert.Equal("breeze bar", t.Get("foo.bar", ("foo", "bar")));
    }

    [Fact]
    public void ChoiceMethodProperlyLoadsAndRetrievesItemForAnIntAndAFloat()
    {
        var t = FromFiles("en", null, ("en/foo.json", """{ "apples": "{1} one apple|[2,*] :count apples" }"""));
        Assert.Equal("10 apples", t.Choice("foo.apples", 10));
        // No condition matches 1.2, so the plural rule picks "[2,*] :count apples" with its condition stripped and,
        // as in Laravel (stripConditions does not trim), the space after it kept.
        Assert.Equal(" 1.2 apples", t.Choice("foo.apples", 1.2));
        Assert.Equal("one apple", t.Choice("foo.apples", 1));
    }

    [Fact]
    public void ChoiceMethodProperlyCountsCollectionsAndLoadsAndRetrievesItem()
    {
        var t = FromFiles("en", null, ("en/foo.json", """{ "apples": "{1} one apple|[2,*] :count apples" }"""));
        Assert.Equal("3 apples", t.Choice("foo.apples", new[] { "foo", "bar", "baz" }));
        Assert.Equal("3 apples", t.Choice("foo.apples", new List<string> { "foo", "bar", "baz" }));
    }

    [Fact]
    public void ChoiceMethodProperlySelectsLocaleForChoose()
    {
        // localeForChoice: "cs" has no line, so the fallback's line is chosen with the fallback's plural rule.
        var t = FromFiles("cs", "en", ("en/foo.json", """{ "items": "item|items" }"""), ("cs/other.json", """{ "x": "y" }"""));
        Assert.Equal("items", t.Choice("foo.items", 2)); // cs would give index 1 (the second form) for 2 as well
        Assert.Equal("items", t.Choice("foo.items", 5)); // cs gives index 2 for 5, past the last segment; en gives 1
    }

    [Fact]
    public void ChoiceMethodProperlyUsesCustomCountReplacement()
    {
        var t = FromFiles("en", null, (".keep.json", "{}"));
        Assert.Equal("1,234 foos", t.Choice("{1} :count foos|[2,*] :count foos", 1234, ("count", "1,234")));
    }

    [Fact]
    public void GetJson()
    {
        var t = FromFiles("en", null, ("en.json", """{ "foo": "one" }"""));
        Assert.Equal("one", t.Get("foo"));
    }

    [Fact]
    public void GetJsonReplaces()
    {
        var t = FromFiles("en", null, ("en.json", """{ "foo :i:c :u": "bar :i:c :u" }"""));
        Assert.Equal("bar onetwo three", t.Get("foo :i:c :u", ("i", "one"), ("c", "two"), ("u", "three")));
    }

    [Fact]
    public void GetJsonHasAtomicReplacements()
    {
        var t = FromFiles("en", null, ("en.json", """{ "Hello :foo!": "Hello :foo!" }"""));
        Assert.Equal("Hello baz:bar!", t.Get("Hello :foo!", ("foo", "baz:bar"), ("bar", "abcdef")));
    }

    [Fact]
    public void GetJsonReplacesForAssociativeInputAndPreservesOrder()
    {
        var t = FromFiles("en", null, ("en.json", """{ "foo :i :c": "bar :i :c", "to :name I give :greeting": ":greeting :name" }"""));
        Assert.Equal("bar eye see", t.Get("foo :i :c", ("i", "eye"), ("c", "see")));
        Assert.Equal("Greetings David", t.Get("to :name I give :greeting", ("name", "David"), ("greeting", "Greetings")));
    }

    [Fact]
    public void GetJsonForNonExistingJsonKeyLooksForRegularKeys()
    {
        var t = FromFiles("en", null, ("en/foo.json", """{ "bar": "one :message" }"""));
        Assert.Equal("one two", t.Get("foo.bar", ("message", "two")));
    }

    [Fact]
    public void GetJsonForNonExistingReturnsSameKeyAndReplaces()
    {
        var t = FromFiles("en", null, (".keep.json", "{}"));
        Assert.Equal("Foo that bar", t.Get("Foo that bar"));
        Assert.Equal("foo baz", t.Get("foo :message", ("message", "baz")));
    }

    [Fact]
    public void EmptyFallbacks()
    {
        var t = FromFiles("en", null, (".keep.json", "{}"));
        Assert.Equal("foo ", t.Get("foo :message", ("message", null)));
    }

    [Fact]
    public void EmptyJsonLineFallsBackToTheKey()
    {
        // PHP: $line ?: $key, and "0" is falsy too.
        var t = FromFiles("en", null, ("en.json", """{ "Empty": "", "Zero": "0" }"""));
        Assert.Equal("Empty", t.Get("Empty"));
        Assert.Equal("Zero", t.Get("Zero"));
    }

    [Fact]
    public void GetJsonReplacesWithStringable()
    {
        var date = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var options = new TranslatorOptions { IncludeFrameworkLines = false };
        options.AddJsonPath(Files("json", ("en.json", """{ "test": "the date is :date" }""")));
        var plain = options.Build();
        Assert.Equal("the date is 01/01/1970 00:00:00 +00:00", plain.Get("test", ("date", date)));

        options.Stringable<DateTimeOffset>(static d => d.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("the date is 1 Jan 1970", options.Build().Get("test", ("date", date)));
    }

    private enum Month { February }

    [Fact]
    public void GetJsonReplacesWithEnums()
    {
        // A .NET enum has no backing value to print: the name is used (Laravel prints a backed enum's value, a unit enum's name).
        var t = FromFiles("en", null, ("en.json", """{ "released": "Laravel 12 was released in :month 2025" }"""));
        Assert.Equal("Laravel 12 was released in February 2025", t.Get("released", ("month", Month.February)));
    }

    [Fact]
    public void TagReplacements()
    {
        var t = FromFiles("en", null, (".keep.json", "{}"));
        Assert.Equal("We have some nice <a href=\"https://laravel.com/docs\">documentation</a>",
            t.Get("We have some nice <docs-link>documentation</docs-link>",
                ("docs-link", (Func<string, string>)(static children => $"<a href=\"https://laravel.com/docs\">{children}</a>"))));
    }

    [Fact]
    public void TagReplacementsHandleMultipleOfSameTag()
    {
        var t = FromFiles("en", null, (".keep.json", "{}"));
        Assert.Equal("<b>bold</b> something else <b>also bold</b>",
            t.Get("<bold-this>bold</bold-this> something else <bold-this>also bold</bold-this>",
                ("bold-this", (Func<string, string>)(static children => $"<b>{children}</b>"))));
    }

    [Fact]
    public void DetermineLocalesUsingMethod()
    {
        IReadOnlyList<string>? seen = null;
        var options = new TranslatorOptions { IncludeFrameworkLines = false, FallbackLocale = null };
        options.AddPath(Files("lang", ("lz/foo.json", """{ "bar": "from lz" }""")));
        options.DetermineLocalesUsing(locales => { seen = locales; return ["en", "lz"]; });
        var t = options.Build();
        Assert.Equal("foo", t.Get("foo"));
        Assert.Equal("from lz", t.Get("foo.bar"));
        Assert.Equal(["en"], seen);
    }

    [Fact]
    public void MissingKeyHandlerIsCalledOnceAndCanSupplyTheLine()
    {
        var calls = new List<string>();
        var options = new TranslatorOptions { IncludeFrameworkLines = false };
        options.AddPath(Files("lang", ("en/foo.json", """{ "bar": "x" }""")));
        options.HandleMissingKeysUsing((key, replace, locale, fallback) =>
        {
            calls.Add(key);
            return key == "known.later" ? "supplied" : null;
        });
        var t = options.Build();
        Assert.Equal("x", t.Get("foo.bar"));
        Assert.Equal("foo.missing", t.Get("foo.missing"));
        Assert.Equal("supplied", t.Get("known.later"));
        Assert.Equal(["foo.missing", "known.later"], calls);
        // has() does not call the handler (Laravel passes handleMissingTranslationKeys: false).
        Assert.False(t.Has("foo.other"));
        Assert.Equal(2, calls.Count);
    }

    // ------------------------------------------------------------------------------------------ FileLoader

    [Fact]
    public void LoadMethodLoadsTranslationsFromAddedPathsAndLaterPathsOverwrite()
    {
        var options = new TranslatorOptions { IncludeFrameworkLines = false };
        options.AddPath(Files("one", ("en/messages.json", """{ "a": "one", "b": "one", "nested": { "x": "one", "y": "one" } }""")));
        options.AddPath(Files("two", ("en/messages.json", """{ "b": "two", "nested": { "y": "two" } }""")));
        var t = options.Build();
        Assert.Equal("one", t.Get("messages.a"));
        Assert.Equal("two", t.Get("messages.b"));
        // array_replace_recursive: nested keys merge.
        Assert.Equal("one", t.Get("messages.nested.x"));
        Assert.Equal("two", t.Get("messages.nested.y"));
    }

    [Fact]
    public void LoadMethodAllowsGroupsInSubdirectories()
    {
        var t = FromFiles("en", null, ("en/admin/users.json", """{ "title": "Users" }"""));
        Assert.Equal("Users", t.Get("admin/users.title"));
    }

    [Fact]
    public void LoadMethodHandlesMissingAddedPath()
    {
        var options = new TranslatorOptions { IncludeFrameworkLines = false };
        options.AddPath(Path.Combine(_root, "does-not-exist"));
        Assert.Equal("messages.a", options.Build().Get("messages.a"));
    }

    [Fact]
    public void NamespacedLinesAreOverriddenByTheVendorFolderOfAPath()
    {
        var options = new TranslatorOptions { IncludeFrameworkLines = false };
        options.AddNamespace("pkg", Files("pkg", ("en/messages.json", """{ "a": "package", "b": "package" }""")));
        options.AddPath(Files("app", ("vendor/pkg/en/messages.json", """{ "b": "app" }"""), ("vendor/unregistered/en/messages.json", """{ "a": "x" }""")));
        var t = options.Build();
        Assert.Equal("package", t.Get("pkg::messages.a"));
        Assert.Equal("app", t.Get("pkg::messages.b"));
        Assert.Equal("unregistered::messages.a", t.Get("unregistered::messages.a"));
    }

    [Fact]
    public void JsonPathsComeBeforeThePathsOwnJsonFiles()
    {
        var options = new TranslatorOptions { IncludeFrameworkLines = false };
        options.AddPath(Files("app", ("en.json", """{ "Hi": "from path", "Only path": "p" }""")));
        options.AddJsonPath(Files("json", ("en.json", """{ "Hi": "from json path", "Only json": "j" }""")));
        var t = options.Build();
        // Laravel loads jsonPaths first, then paths: the app's lang/ wins.
        Assert.Equal("from path", t.Get("Hi"));
        Assert.Equal("p", t.Get("Only path"));
        Assert.Equal("j", t.Get("Only json"));
    }

    [Fact]
    public void LoadMethodThrowsWhenAFileIsInvalidJson()
    {
        var options = new TranslatorOptions { IncludeFrameworkLines = false };
        var dir = Files("bad", ("en/messages.json", """{ "a": "x", }"""));
        options.AddPath(dir);
        var error = Assert.Throws<InvalidDataException>(() => options.Build());
        Assert.Contains("messages.json", error.Message);
        Assert.Contains("invalid JSON structure", error.Message);
    }

    [Fact]
    public void AddedLinesMergeOverFileLines()
    {
        var options = new TranslatorOptions { IncludeFrameworkLines = false };
        options.AddPath(Files("lang", ("en/messages.json", """{ "a": "file", "b": "file" }""")));
        options.AddLines(new Dictionary<string, string> { ["messages.b"] = "added" }, "en");
        var t = options.Build();
        Assert.Equal("file", t.Get("messages.a"));
        Assert.Equal("added", t.Get("messages.b"));
    }

    [Fact]
    public void EmbeddedResourcesOfTheAppAreLoaded()
    {
        // The PoC app embeds lang/**/*.json through the LaraNet targets.
        var t = new TranslatorOptions().AddAssembly(typeof(Sample::Publishing.App.App.Providers.AppServiceProvider).Assembly).Build();
        Assert.Contains("pt", t.Locales);
        Assert.Equal("Publicações", t.Get("messages.nav.posts", [], "pt"));
        Assert.Equal("Não encontrado", t.Get("Not Found", [], "pt"));
        // The framework's lines are under the app's: validation.required in English comes from LaraNet.Core.
        Assert.Equal("The email field is required.", t.Get("validation.required", ("attribute", "email")));
        Assert.Equal("O campo email é obrigatório.", t.Get("validation.required", [("attribute", "email")], "pt"));
    }

    [Fact]
    public void FrameworkLinesAreLaravelsEnglishFiles()
    {
        var t = new TranslatorOptions().Build();
        Assert.Equal("The name field must not be greater than 10 characters.", t.Get("validation.max.string", ("attribute", "name"), ("max", 10)));
        Assert.Equal("These credentials do not match our records.", t.Get("auth.failed"));
        Assert.Equal("Next &raquo;", t.Get("pagination.next"));
        Assert.Equal("Your password has been reset.", t.Get("passwords.reset"));
        Assert.Equal("The x field must be a whole number.", t.Get("validation.binding.integer", ("attribute", "x")));
        Assert.Equal("5 minutes ago", t.Get("laranet::dates.ago", ("time", t.Choice("laranet::dates.minute", 5))));
    }

    [Fact]
    public void AnAppAddsALocaleToTheFrameworkNamespaceThroughVendor()
    {
        var options = new TranslatorOptions { Locale = "fr" };
        options.AddPath(Files("lang", ("vendor/laranet/fr/dates.json", """{ "ago": "il y a :time", "minute": "1 minute|:count minutes" }""")));
        var t = options.Build();
        Assert.Equal("il y a 5 minutes", t.Get("laranet::dates.ago", ("time", t.Choice("laranet::dates.minute", 5))));
        // English stays the framework's.
        Assert.Equal("5 minutes ago", t.Get("laranet::dates.ago", [("time", "5 minutes")], "en"));
    }

    [Fact]
    public void FrameworkLinesCanBeLeftOut()
    {
        var t = new TranslatorOptions { IncludeFrameworkLines = false }.Build();
        Assert.Equal("validation.required", t.Get("validation.required"));
    }

    // ------------------------------------------------------------------------------------------ validation messages

    private ValidationMessages Messages(string locale = "en", params (string Path, string Json)[] files)
    {
        var options = new TranslatorOptions { Locale = locale };
        options.AddPath(Files("validation", files));
        return new ValidationMessages(options.Build(), locale);
    }

    [Fact]
    public void ValidationMessagesUseLaravelsLines()
    {
        var messages = ValidationMessages.Default;
        Assert.Equal("The email field is required.", messages.Get("required", "email"));
        Assert.Equal("The email field must be a valid email address.", messages.Get("email", "email"));
        Assert.Equal("The title field must not be greater than 200 characters.", messages.Get("max", "title", ("max", 200)));
        Assert.Equal("The tags field must not have more than 3 items.", messages.Get("max", "tags", ValidationAttributeType.Array, ("max", 3)));
        Assert.Equal("The age field must be between 1 and 9.", messages.Get("between", "age", ValidationAttributeType.Numeric, ("min", 1), ("max", 9)));
        Assert.Equal("The size field must not be greater than 2 kilobytes.", messages.Get("max", "size", ValidationAttributeType.File, ("max", 2)));
        Assert.Equal("validation.no_such_rule", messages.Get("no_such_rule", "x"));
    }

    [Fact]
    public void RuleNamesAreSnakeCased()
        => Assert.Equal("The ip field must be a valid IPv4 address.", ValidationMessages.Default.Get("Ipv4", "ip"));

    [Fact]
    public void CustomMessagesWinAndWildcardsMatch()
    {
        var messages = Messages("en", ("en/validation.json", """
            {
              "custom": {
                "email": { "required": "We need your :attribute!" },
                "items.*.name": { "required": "Every item needs a name." },
                "title": { "max": { "string": "Too long: :max." } }
              },
              "attributes": { "email": "email address" }
            }
            """));
        Assert.Equal("We need your email address!", messages.Get("required", "email"));
        Assert.Equal("Every item needs a name.", messages.Get("required", "items.3.name"));
        Assert.Equal("Too long: 5.", messages.Get("max", "title", ("max", 5)));
        Assert.Equal("The email address field must be a valid email address.", messages.Get("email", "email"));
        Assert.Equal("email address", messages.Attribute("email"));
        Assert.Equal("other", messages.Attribute("other"));
    }

    [Fact]
    public void CapitalizedAttributePlaceholdersFollowLaravel()
    {
        var messages = Messages("en", ("en/validation.json", """{ "custom": { "name": { "required": ":Attribute is needed (:ATTRIBUTE)." } } }"""));
        Assert.Equal("Name is needed (NAME).", messages.Get("required", "name"));
    }

    [Fact]
    public void LineFallsBackToTheGivenEnglish()
    {
        var messages = ValidationMessages.Default;
        Assert.Equal("The page field must be a whole number.", messages.Line("validation.binding.integer", "integer", "page", "fallback"));
        Assert.Equal("fallback", messages.Line("validation.binding.nothing", "nothing", "page", "fallback"));
    }

    [Fact]
    public void PortugueseMessagesComeFromTheLocale()
    {
        var messages = Messages("pt", ("pt/validation.json", """
            { "required": "O campo :attribute é obrigatório.", "attributes": { "password": "palavra-passe" } }
            """));
        Assert.Equal("O campo palavra-passe é obrigatório.", messages.Get("required", "password"));
        // A rule the pt file lacks falls back to the English line.
        Assert.Equal("The email field must be a valid email address.", messages.Get("email", "email"));
    }

    [Fact]
    public void LocalizedFormRequestWithoutARequestUsesEnglish()
    {
        IFormRequestProbe probe = new IFormRequestProbe();
        var errors = ((LaraNet.Core.Http.IFormRequest)probe).Validate();
        Assert.Equal("The name field is required.", errors!["name"][0]);
    }

    private sealed class IFormRequestProbe : ILocalizedFormRequest
    {
        public Dictionary<string, string[]>? Validate(ValidationMessages messages) => new() { ["name"] = [messages.Get("required", "name")] };
    }
}

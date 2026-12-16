extern alias Sample;

using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Localization;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;
using AppSharedProps = Sample::Publishing.App.App.Http.InertiaPages.AppSharedProps;

namespace LaraNet.Tests;

/// <summary>
/// M14, Inertia: the request locale and its lines shared with the Vue pages (a once prop per locale), the language
/// switch through Inertia visits, the generated TranslationKey union, and the client's trans/transChoice
/// (laravel-vue-i18n with LaraNet's rules) against the server's Get/Choice over the conformance cases.
/// </summary>
public sealed class InertiaTranslationsM14Tests(ITestOutputHelper output)
{
    private static readonly string AppDirectory = RepositoryPath("samples", "Publishing", "Publishing.App");

    // ------------------------------------------------------------------------------------------ the lines

    [Fact]
    public void TheLinesAreTheLocalesOwn_AndTheFallbacksForTheKeysItLacks()
    {
        var translator = LocalizationConformanceM14Tests.Translator(new JsonObject
        {
            ["messages"] = new JsonObject
            {
                ["hello"] = "Hello",
                ["only_en"] = "Only English",
                ["empty"] = new JsonObject(),
                ["a"] = new JsonObject { ["b.c"] = "unreachable", ["d"] = "nested" },
                ["x.y"] = "top dotted",
            },
            ["other"] = new JsonObject { ["z"] = "not shared" },
        }, includeFrameworkLines: false);
        var en = InertiaTranslations.For(translator, "en", ["messages"]);
        Assert.Equal("en", en.Locale);
        Assert.Equal("en", en.FallbackLocale);
        // The keys the server's Get can reach, as one flat map: a dotted key below the top level is not one of them.
        Assert.Equal(["messages.a.d", "messages.hello", "messages.only_en", "messages.x.y"], en.Lines.Keys.Order(StringComparer.Ordinal));
        Assert.Empty(en.Fallback);
        Assert.Same(en, InertiaTranslations.For(translator, "en", ["messages"]));

        // A locale with no lines gets every line from the fallback, marked as such for the plural rule.
        var ru = InertiaTranslations.For(translator, "ru", ["messages"]);
        Assert.Empty(ru.Lines);
        Assert.Equal("Only English", ru.Fallback["messages.only_en"]);
        Assert.Equal("en", ru.FallbackLocale);
    }

    [Fact]
    public void TheAppSharesTheMessagesGroup_InEachLocale()
    {
        Assert.Equal(["messages"], AppSharedProps.TranslationGroups);
        var translator = AppTranslator();
        var pt = InertiaTranslations.For(translator, "pt", AppSharedProps.TranslationGroups);
        Assert.Equal("Publicações", pt.Lines["messages.posts.title"]);
        Assert.Empty(pt.Fallback); // every English key has a Portuguese line
        Assert.DoesNotContain(pt.Lines.Keys, static k => !k.StartsWith("messages.", StringComparison.Ordinal));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(pt.Lines);
        output.WriteLine($"pt messages: {pt.Lines.Count} lines, {bytes.Length} bytes of JSON");
        Assert.InRange(bytes.Length, 1, 8 * 1024);
    }

    [Fact]
    public void TheVersionIsAHashOfTheLines_SoAChangedLineGivesANewOnceKey()
    {
        static Translator With(string hello) => LocalizationConformanceM14Tests.Translator(new JsonObject
        {
            ["messages"] = new JsonObject { ["hello"] = hello, ["bye"] = "Bye" },
        }, includeFrameworkLines: false);
        var v1 = InertiaTranslations.For(With("Hello"), "en", ["messages"]);
        // The same lines in another catalog (a restart with unchanged files): the same version, so open tabs keep theirs.
        Assert.Equal(v1.Version, InertiaTranslations.For(With("Hello"), "en", ["messages"]).Version);
        // One changed line (a deploy that touches only lang/): a new version.
        var v2 = InertiaTranslations.For(With("Hello!"), "en", ["messages"]);
        Assert.NotEqual(v1.Version, v2.Version);
        Assert.Matches("^[0-9a-f]{16}$", v1.Version);
        // The once key names the version, so a client holding v1 is sent v2.
        var request = Request.Create("GET", "/");
        var services = new ServiceCollection();
        services.AddSingleton(With("Hello!"));
        request.Services = services.BuildServiceProvider();
        Assert.Equal("laranet.translations.en." + v2.Version, InertiaTranslations.Share(request, ["messages"]).OnceKey);
        // The version covers the locale and the fallback lines too.
        var pt = InertiaTranslations.For(With("Hello"), "pt", ["messages"]);
        Assert.NotEqual(v1.Version, pt.Version);
        Assert.NotEqual(pt.Version, new InertiaTranslations("pt", "en", pt.Lines, new Dictionary<string, string>()).Version);
    }

    [Fact]
    public async Task TheTranslationsEndpoint_ServesOnlyTheSupportedLocales()
    {
        var services = new ServiceCollection();
        services.AddTranslator(options =>
        {
            options.IncludeFrameworkLines = false;
            options.AddLines(new Dictionary<string, string> { ["messages.hello"] = "Hello" }, "en");
            options.AddLines(new Dictionary<string, string> { ["messages.hello"] = "Olá" }, "pt");
            options.SupportedLocales.Add("en"); // pt has lines, but the application does not offer it
        });
        await using var provider = services.BuildServiceProvider();
        int Status(string locale)
        {
            var request = Request.Create("GET", "/inertia/translations/" + locale);
            request.Services = provider;
            return InertiaTranslations.Respond(request, locale, ["messages"]).StatusCode;
        }
        Assert.Equal(200, Status("en"));
        Assert.Equal(404, Status("pt"));
        Assert.Equal(404, Status("xx"));
    }

    // ------------------------------------------------------------------------------------------ over HTTP

    [Fact]
    public async Task TheLinesAreSentOncePerLocale_AndTheSwitchBringsTheNewLocalesLines()
    {
        await using var app = InertiaPagesM11Tests.BuildApp();
        await using var host = await BrowserHost.StartAsync(app);
        using var client = Browser.CreateClient(host.BaseAddress);
        var inertia = new InertiaPagesM11Tests.InertiaClient(new Browser(client), client);

        var enKey = "laranet.translations.en." + InertiaTranslations.For(AppTranslator(), "en", AppSharedProps.TranslationGroups).Version;
        var ptKey = "laranet.translations.pt." + InertiaTranslations.For(AppTranslator(), "pt", AppSharedProps.TranslationGroups).Version;
        var home = await inertia.FirstVisitAsync("/inertia");
        Assert.Equal("en", (string?)home["props"]!["locale"]);
        Assert.Equal("en", (string?)home["props"]!["translations"]!["locale"]);
        Assert.Equal("Posts", (string?)home["props"]!["translations"]!["lines"]!["messages.posts.title"]);
        Assert.Equal("translations", (string?)home["onceProps"]![enKey]!["prop"]);
        Assert.Equal(InertiaTranslations.For(AppTranslator(), "en", AppSharedProps.TranslationGroups).Version, (string?)home["props"]!["translations"]!["version"]);
        Assert.Contains("<html lang=\"en\">", inertia.Browser.LastBody);

        // The client has the English lines: the next visit does not send them again.
        var login = await inertia.VisitAsync("/inertia/login", ("X-Inertia-Except-Once-Props", enKey));
        Assert.Null(login["props"]!["translations"]);
        Assert.Equal("en", (string?)login["props"]!["locale"]);

        // The switch: an Inertia POST, then the redirect back, in Portuguese, with the Portuguese lines.
        using (var posted = await inertia.SendAsync(HttpMethod.Post, "/inertia/locale", new StringContent("""{"locale":"pt"}""", Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.Found, posted.StatusCode);
        var switched = await inertia.VisitAsync("/inertia/login", ("X-Inertia-Except-Once-Props", enKey));
        Assert.Equal("pt", (string?)switched["props"]!["locale"]);
        Assert.Equal("Entrar", (string?)switched["props"]!["translations"]!["lines"]!["messages.auth.title"]);
        Assert.Equal("O idioma é agora português.", (string?)switched["flash"]!["status"]);
        Assert.NotNull(switched["onceProps"]![ptKey]);

        // A tab opened before a deploy that changed only line files names the old version: it gets the new lines.
        var stale = await inertia.VisitAsync("/inertia/login", ("X-Inertia-Except-Once-Props", "laranet.translations.pt.0000000000000000"));
        Assert.Equal("Entrar", (string?)stale["props"]!["translations"]!["lines"]!["messages.auth.title"]);
        var current = await inertia.VisitAsync("/inertia/login", ("X-Inertia-Except-Once-Props", ptKey));
        Assert.Null(current["props"]!["translations"]);

        // Validation messages and flash data come from the server in the request locale.
        var (_, page) = await inertia.SubmitAsync(HttpMethod.Post, "/inertia/login", """{"email":"","password":""}""");
        Assert.Equal("O campo email é obrigatório.", (string?)page!["props"]!["errors"]!["email"]);

        // A locale no page has shared yet, for loadLanguageAsync; a locale without lines is 404.
        using (var lines = await inertia.Browser.GetAsync("/inertia/translations/en"))
        {
            Assert.Equal(HttpStatusCode.OK, lines.StatusCode);
            Assert.Equal("Posts", (string?)JsonNode.Parse(inertia.Browser.LastBody!)!["lines"]!["messages.posts.title"]);
        }
        using (var missing = await inertia.Browser.GetAsync("/inertia/translations/xx"))
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        // A first visit is a Portuguese document; the Vue error page's title and message are translated too.
        await inertia.FirstVisitAsync("/inertia/login");
        Assert.Contains("<html lang=\"pt\">", inertia.Browser.LastBody);
        Assert.Contains("<title inertia>LaraNet Publicações</title>", inertia.Browser.LastBody);
        using (var expired = await inertia.Browser.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/inertia/login")
        {
            Content = new StringContent("""{"email":"a@b.c","password":"x"}""", Encoding.UTF8, "application/json")
        }, m => m.Headers.TryAddWithoutValidation("X-Inertia", "true")))
        {
            Assert.Equal((HttpStatusCode)419, expired.StatusCode);
            var error = JsonNode.Parse(inertia.Browser.LastBody!)!;
            Assert.Equal("Página expirada", (string?)error["props"]!["title"]);
            Assert.Equal("pt", (string?)error["props"]!["locale"]);
            Assert.NotNull(error["props"]!["translations"]);
        }
    }

    // ------------------------------------------------------------------------------------------ TypeScript

    [Fact]
    public void TheGeneratedTypesHaveTheFallbackLocalesKeys()
    {
        var types = File.ReadAllText(Path.Combine(AppDirectory, "resources", "js", "types", "inertia.generated.d.ts"));
        Assert.Contains("export type TranslationKey =\n", types);
        Assert.Contains("  | 'messages.posts.count'\n", types);
        Assert.Contains("  translations: InertiaTranslations\n", types);
        Assert.DoesNotContain("'validation.", types);
        // Exactly the keys the server shares in the fallback locale.
        var keys = InertiaTranslations.For(AppTranslator(), "en", AppSharedProps.TranslationGroups).Lines.Keys.Order(StringComparer.Ordinal).ToList();
        var union = types.Split('\n').Where(static l => l.StartsWith("  | '", StringComparison.Ordinal)).Select(static l => l[5..^1]).ToList();
        Assert.Equal(keys, union);
    }

    [InertiaPageGeneratorM11Tests.NodeFact]
    public void AKeyWithNoLine_FailsVueTsc()
    {
        var nodeModules = Path.Combine(AppDirectory, "node_modules");
        Assert.True(Directory.Exists(Path.Combine(nodeModules, "vue-tsc")),
            $"The Vue pages' type check needs the npm packages: run `npm ci` in {AppDirectory} (Node 22), or set LARANET_SKIP_NODE_TESTS=1.");
        var (passed, passOutput) = VueTsc(nodeModules, static s => s);
        Assert.True(passed, passOutput);
        var (failed, failedOutput) = VueTsc(nodeModules, static s => s.Replace("trans('messages.posts.published')", "trans('messages.posts.publishd')", StringComparison.Ordinal));
        Assert.False(failed, "vue-tsc accepted a key with no line:\n" + failedOutput);
        Assert.Contains("Index.vue", failedOutput);
        Assert.Contains("'\"messages.posts.publishd\"' is not assignable to parameter of type 'TranslationKey'", failedOutput);
    }

    [Fact]
    public void ThePagesUseTheTypedFunctions_NotThePackagesUncheckedGlobals()
    {
        // laravel-vue-i18n declares $t and $tChoice with a string key, so vue-tsc would not check a key passed to them.
        var offenders = Directory.EnumerateFiles(Path.Combine(AppDirectory, "resources", "js"), "*.vue", SearchOption.AllDirectories)
            .Where(static f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"\$t(Choice)?\s*\("))
            .Select(f => Path.GetRelativePath(AppDirectory, f))
            .ToList();
        Assert.Empty(offenders);
    }

    // ------------------------------------------------------------------------------------------ client against server

    // JavaScript has one number type, so a whole float of 1e15 or more is written as an integer by the client, where
    // the server (and PHP) write a float's text. Listed here so that a fix shows up as a failure to update the list.
    private static readonly Dictionary<string, string> JavaScriptNumbers = new(StringComparer.Ordinal)
    {
        ["replace#9"] = "1e15 as a replacement: 1000000000000000 in JavaScript, 1.0E+15 on the server",
        ["choice#4"] = "1e15 as the count: 1000000000000000 in JavaScript, 1.0E+15 on the server",
    };

    [InertiaPageGeneratorM11Tests.NodeFact]
    public void TheClientsTransAndTransChoice_MatchTheServer_OverTheConformanceAndAppCases()
    {
        var sets = new JsonObject();
        var cases = new JsonArray();
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string id, string set, string kind, string key, double? number, (string Name, object? Value)[] replace, string server)
        {
            var pairs = new JsonArray();
            foreach (var (name, value) in replace)
                pairs.Add(new JsonArray(name, value switch { null => null, bool b => b, long l => l, double d => d, string s => s, _ => value.ToString() }));
            var item = new JsonObject { ["id"] = id, ["set"] = set, ["kind"] = kind, ["key"] = key, ["replace"] = pairs };
            if (number is { } n)
                item["number"] = n;
            cases.Add(item);
            expected[id] = server;
        }
        JsonObject Set(InertiaTranslations t) => JsonSerializer.SerializeToNode(new
        {
            locale = t.Locale,
            fallbackLocale = t.FallbackLocale,
            lines = t.Lines,
            fallback = t.Fallback,
        })!.AsObject();

        var conformance = JsonDocument.Parse(File.ReadAllText(Path.Combine(LocalizationConformanceM14Tests.Root, "cases.json"))).RootElement;

        // select: each line under one key, in the case's locale.
        var i = 0;
        foreach (var c in conformance.GetProperty("select").EnumerateArray())
        {
            var (line, number, locale) = (c[0].GetString()!, c[1].GetDouble(), c[2].GetString()!);
            var name = $"select#{i}";
            sets[name] = Set(new InertiaTranslations(locale, locale, new Dictionary<string, string> { ["conformance.line"] = line }, new Dictionary<string, string>()));
            Add(name, name, "choice", "conformance.line", number, [], MessageSelector.Default.Choose(line, number, locale));
            i++;
        }

        // replace: each line under one key, with the case's replacements.
        var empty = new Translator(TranslationCatalog.Empty);
        i = 0;
        foreach (var c in conformance.GetProperty("replace").EnumerateArray())
        {
            var name = $"replace#{i++}";
            var line = c[0].GetString()!;
            var replace = LocalizationConformanceM14Tests.Pairs(c[1]);
            sets[name] = Set(new InertiaTranslations("en", "en", new Dictionary<string, string> { ["conformance.line"] = line }, new Dictionary<string, string>()));
            Add(name, name, "trans", "conformance.line", null, replace, empty.MakeReplacements(line, replace));
        }

        // choice and get: the conformance translator's lines, as the server shares them.
        var translatorCases = conformance.GetProperty("translator");
        var lines = LocalizationConformanceM14Tests.Translator(translatorCases.GetProperty("lines"), includeFrameworkLines: false);
        sets["translator"] = Set(InertiaTranslations.For(lines, "en", ["messages"]));
        i = 0;
        foreach (var c in translatorCases.GetProperty("choices").EnumerateArray())
        {
            var replace = LocalizationConformanceM14Tests.Pairs(c[2]);
            var server = c[1].TryGetInt64(out var whole) ? lines.Choice(c[0].GetString()!, whole, replace) : lines.Choice(c[0].GetString()!, c[1].GetDouble(), replace);
            Add($"choice#{i++}", "translator", "choice", c[0].GetString()!, c[1].GetDouble(), replace, server);
        }
        i = 0;
        foreach (var key in translatorCases.GetProperty("gets").EnumerateArray())
            Add($"get#{i++}", "translator", "trans", key.GetString()!, null, [], lines.Get(key.GetString()!));

        // A key that only the fallback locale has takes the fallback's plural rule (localeForChoice): in ru, 21 is
        // the first form; with the English line it is the second.
        var onlyEnglish = LocalizationConformanceM14Tests.Translator(new JsonObject
        {
            ["messages"] = new JsonObject { ["apples"] = "one apple|:count apples" },
        }, includeFrameworkLines: false);
        sets["fallback-ru"] = Set(InertiaTranslations.For(onlyEnglish, "ru", ["messages"]));
        foreach (var n in new[] { 1, 2, 5, 21, 22 })
            Add($"fallback#ru#{n}", "fallback-ru", "choice", "messages.apples", n, [], onlyEnglish.Choice("messages.apples", (long)n, [], "ru"));

        // The app's own lines, in English and Portuguese: every key, with every placeholder the pages fill.
        var app = AppTranslator();
        (string, object?)[] values = [("name", "ana"), ("title", "Draft <one>"), ("author", "Ada"), ("email", "ada@laranet.dev"),
            ("framework", "LaraNet"), ("password", "secret"), ("published", 3L), ("drafts", 1L), ("authors", 5L), ("size", 10L)];
        foreach (var locale in new[] { "en", "pt" })
        {
            var shared = InertiaTranslations.For(app, locale, AppSharedProps.TranslationGroups);
            sets["app-" + locale] = Set(shared);
            foreach (var key in shared.Lines.Keys)
            {
                Add($"app#{locale}#{key}", "app-" + locale, "trans", key, null, [], app.Get(key, [], locale));
                Add($"app#{locale}#{key}#filled", "app-" + locale, "trans", key, null, values, app.Get(key, values, locale));
            }
            foreach (var n in new double[] { 0, 1, 2, 3, 21, 100, 1.5, -1 })
            {
                var server = n == Math.Floor(n) ? app.Choice("messages.posts.count", (long)n, [], locale) : app.Choice("messages.posts.count", n, [], locale);
                Add($"app#{locale}#count#{n}", "app-" + locale, "choice", "messages.posts.count", n, [], server);
            }
            Add($"app#{locale}#missing", "app-" + locale, "trans", "messages.nope", null, [("name", "x")], app.Get("messages.nope", [("name", "x")], locale));
        }

        var client = RunClient(new JsonObject { ["sets"] = sets, ["cases"] = cases });
        var differences = new List<string>();
        foreach (var (id, server) in expected)
        {
            var actual = client.TryGetValue(id, out var text) ? text : "<missing>";
            var same = string.Equals(server, actual, StringComparison.Ordinal);
            if (JavaScriptNumbers.ContainsKey(id))
            {
                Assert.False(same, $"{id} now matches the server: remove it from the list");
                continue;
            }
            if (!same)
                differences.Add($"{id}: server {JsonSerializer.Serialize(server)}, client {JsonSerializer.Serialize(actual)}");
        }
        output.WriteLine($"{expected.Count} cases, {JavaScriptNumbers.Count} listed JavaScript number differences");
        Assert.True(differences.Count == 0, string.Join("\n", differences));
        Assert.True(expected.Count > 200, $"only {expected.Count} cases");
    }

    /// <summary>Runs I18nClient/run-cases.mts on <paramref name="input"/> with the app's node_modules and laravel.ts.</summary>
    private static Dictionary<string, string> RunClient(JsonObject input)
    {
        var work = Directory.CreateTempSubdirectory("laranet-i18n-client-").FullName;
        try
        {
            File.Copy(Path.Combine(ThisDirectory(), "I18nClient", "run-cases.mts"), Path.Combine(work, "run-cases.mts"));
            File.Copy(Path.Combine(AppDirectory, "resources", "js", "i18n", "laravel.ts"), Path.Combine(work, "laravel.ts"));
            File.WriteAllText(Path.Combine(work, "package.json"), """{ "type": "module" }""");
            Directory.CreateSymbolicLink(Path.Combine(work, "node_modules"), Path.Combine(AppDirectory, "node_modules"));
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("LARANET_NODE") ?? "node")
            {
                WorkingDirectory = work,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in new[] { "--experimental-strip-types", "--no-warnings", "run-cases.mts" })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            process.StandardInput.Write(input.ToJsonString());
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            Assert.True(process.WaitForExit(TimeSpan.FromMinutes(2)), "the client cases did not finish");
            Assert.True(process.ExitCode == 0, stderr.Result + stdout.Result);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(stdout.Result)!;
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    /// <summary>Copies the app's Vue sources, changes the page sources with <paramref name="edit"/>, and runs vue-tsc.</summary>
    private static (bool Passed, string Output) VueTsc(string nodeModules, Func<string, string> edit)
    {
        var work = Directory.CreateTempSubdirectory("laranet-vue-tsc-keys-").FullName;
        try
        {
            Copy(Path.Combine(AppDirectory, "resources"), Path.Combine(work, "resources"), edit);
            File.Copy(Path.Combine(AppDirectory, "tsconfig.json"), Path.Combine(work, "tsconfig.json"));
            File.Copy(Path.Combine(AppDirectory, "vite.config.ts"), Path.Combine(work, "vite.config.ts"));
            Directory.CreateSymbolicLink(Path.Combine(work, "node_modules"), nodeModules);
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("LARANET_NODE") ?? "node")
            {
                WorkingDirectory = work,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in new[] { Path.Combine(nodeModules, "vue-tsc", "bin", "vue-tsc.js"), "--noEmit", "-p", "tsconfig.json" })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            Assert.True(process.WaitForExit(TimeSpan.FromMinutes(3)), "vue-tsc did not finish");
            return (process.ExitCode == 0, stdout.Result + stderr.Result);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static void Copy(string from, string to, Func<string, string> edit)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
        {
            var target = Path.Combine(to, Path.GetFileName(file));
            if (file.EndsWith(".vue", StringComparison.Ordinal))
                File.WriteAllText(target, edit(File.ReadAllText(file)));
            else
                File.Copy(file, target);
        }
        foreach (var directory in Directory.GetDirectories(from))
            Copy(directory, Path.Combine(to, Path.GetFileName(directory)), edit);
    }

    /// <summary>The publishing app's translator: its lang/ folder over the framework's English lines.</summary>
    private static Translator AppTranslator()
    {
        var options = new TranslatorOptions();
        options.AddPath(Path.Combine(AppDirectory, "lang"));
        return options.Build();
    }

    private static string ThisDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    private static string RepositoryPath(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LaraNet.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return Path.Combine([directory!.FullName, .. parts]);
    }
}

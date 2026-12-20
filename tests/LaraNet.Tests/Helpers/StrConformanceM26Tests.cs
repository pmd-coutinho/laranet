using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Support;
using Xunit;

namespace LaraNet.Tests.Helpers;

public sealed class StrConformanceM26Tests
{
    private static readonly JsonObject Recorded = LoadRecorded();

    private static JsonObject LoadRecorded()
    {
        var path = Path.Combine(FindRepoRoot(), "conformance", "m26-laravel", "recorded", "laravel.json");
        return JsonNode.Parse(File.ReadAllText(path))!.AsObject();
    }

    internal static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LaraNet.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not find LaraNet.slnx above " + AppContext.BaseDirectory);
    }

    private static readonly Dictionary<string, string> Corpus = new()
    {
        ["empty"] = "",
        ["ascii"] = "Hello, World! FooBar_baz-qux 123",
        ["sentence"] = "the quick brown fox jumps over the lazy dog",
        ["snake_input"] = "foo_bar_baz",
        ["camel_input"] = "fooBarBaz",
        ["studly_input"] = "FooBarBaz",
        ["kebab_input"] = "foo-bar-baz",
        ["accented_nfc"] = "Café résumé naïve São Paulo über Straße",
        ["accented_nfd"] = "Cafe\u0301 re\u0301sume\u0301 nai\u0308ve",
        ["cjk"] = "日本語テスト 中文测试 한국어 테스트",
        ["emoji"] = "Hello 👋🌍🚀 family 👨‍👩‍👧‍👦 flag 🇧🇷 done",
        ["whitespace"] = "  \t\n\r\v\f\0  hello \u00A0\u2003\u3000 world  \t\n",
        ["long"] = string.Concat(Enumerable.Repeat("The quick brown fox jumps over the lazy dog. ", 10)),
        ["html"] = "<p>Hello <b>world</b> & <script>alert(1)</script></p>",
        ["path"] = "/var/www/app/Http/Controllers/PostController.php",
        ["numbers_mix"] = "Order #42: $1,234.50 (qty: 3)",
        ["punct"] = "---hello...world___foo///bar---",
        ["headline_mix"] = "EmailNotification_sent-toUser2ID",
        ["combining"] = "a\u0300\u0301b\u0302c",
        ["single_char"] = "é",
        ["tabs_only"] = "   \t\r\n   ",
    };

    [Fact]
    public void StrCorpusMatchesLaravelRecording()
    {
        var expectedRoot = Recorded["str_corpus"]!.AsObject();
        var diffs = new List<string>();

        // Documented differences between PHP's byte-oriented/portable-ascii helpers and .NET Unicode APIs:
        var knownDiffKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            // PHP Str::charAt returns false on empty/out-of-range; C# returns null (string?).
            "empty.charAt_0",
            "empty.charAt_neg",
            // AsciiTables.g.cs carries voku/portable-ascii's to_ascii table (not the larger CJK/emoji to_transliterate map).
            "accented_nfd.transliterate",
            "cjk.transliterate",
            "emoji.transliterate",
            "whitespace.transliterate",
            "combining.transliterate",
            // PHP lcfirst() is byte-oriented so Str::camel on any non-ASCII initial leaves it uppercase; LaraNet lowercases Unicode properly.
            "single_char.camel",
        };

        foreach (var (name, s) in Corpus)
        {
            var exp = expectedRoot[name]!.AsObject();
            void Check(string op, object? actual)
            {
                var key = $"{name}.{op}";
                if (knownDiffKeys.Contains(key))
                    return;
                var expNode = exp[op];
                var actJson = JsonSerializer.Serialize(actual);
                var expJson = expNode?.ToJsonString() ?? "null";
                if (actJson != expJson)
                    diffs.Add($"{key}: expected={expJson}, actual={actJson}");
            }

            Check("slug_dash", Str.Slug(s));
            Check("slug_under", Str.Slug(s, "_"));
            Check("snake", Str.Snake(s));
            Check("snake_dash", Str.Snake(s, "-"));
            Check("camel", Str.Camel(s));
            Check("studly", Str.Studly(s));
            Check("pascal", Str.Pascal(s));
            Check("kebab", Str.Kebab(s));
            Check("title", Str.Title(s));
            Check("apa", Str.Apa(s));
            Check("headline", Str.Headline(s));
            Check("ascii", Str.Ascii(s));
            Check("transliterate", Str.Transliterate(s));
            Check("lower", Str.Lower(s));
            Check("upper", Str.Upper(s));
            Check("ucfirst", Str.Ucfirst(s));
            Check("lcfirst", Str.Lcfirst(s));
            Check("ucwords", Str.Ucwords(s));
            Check("ucsplit", Str.Ucsplit(s));
            Check("length", Str.Length(s));
            Check("reverse", Str.Reverse(s));
            Check("squish", Str.Squish(s));
            Check("trim", Str.Trim(s));
            Check("ltrim", Str.Ltrim(s));
            Check("rtrim", Str.Rtrim(s));
            Check("limit_10", Str.Limit(s, 10));
            Check("limit_10_end", Str.Limit(s, 10, "…"));
            Check("limit_10_words", Str.Limit(s, 10, "...", true));
            Check("words_3", Str.Words(s, 3));
            Check("words_3_end", Str.Words(s, 3, "…"));
            Check("wordCount", Str.WordCount(s));
            Check("wordWrap_12", Str.WordWrap(s, 12, "\n"));
            Check("mask_2_4", Str.Mask(s, "*", 2, 4));
            Check("mask_neg", Str.Mask(s, "*", -4, 2));
            Check("substr_2_5", Str.Substr(s, 2, 5));
            Check("substr_neg", Str.Substr(s, -5, 3));
            Check("charAt_0", Str.CharAt(s, 0));
            Check("charAt_neg", Str.CharAt(s, -1));
            Check("isAscii", Str.IsAscii(s));
            Check("deduplicate", Str.Deduplicate(s, " "));
            Check("numbers", Str.Numbers(s));
            Check("initials", Str.Initials(s));
            Check("take_5", Str.Take(s, 5));
            Check("take_neg5", Str.Take(s, -5));
            Check("toBase64", Str.ToBase64(s));
        }

        Assert.True(diffs.Count == 0, $"Found {diffs.Count} Str corpus difference(s):\n" + string.Join("\n", diffs.Take(60)));
    }

    [Fact]
    public void StrTurkishDotlessIAndExtraUnicodeCasesMatchLaravel()
    {
        // Regression for m4: Turkish dotless ı uppercases to I in PHP mb_strtoupper/mb_convert_case.
        Assert.Equal("İSTANBUL II", Str.Upper("İstanbul ıi"));
        Assert.Equal("İstanbul Ii", Str.Title("İstanbul ıi"));
        Assert.Equal("İstanbulIi", Str.Studly("İstanbul ıi"));
        Assert.Equal("İstanbul Ii", Str.Headline("İstanbul ıi"));
        Assert.Equal("I\u0307stanbul Ii", Str.Apa("İstanbul ıi"));
        Assert.Equal("hello", Str.FromBase64(Str.ToBase64("hello")));
        Assert.Equal("HELLO", Str.ConvertCase("hello", CaseMode.Upper));
        Assert.Equal("hello", Str.ConvertCase("HELLO", CaseMode.Lower));
        Assert.Equal("Hello World", Str.ConvertCase("hello world", CaseMode.Title));
        Assert.Equal("strasse", Str.ConvertCase("Straße", CaseMode.Fold));
    }

    [Fact]
    public void StrSlicesChecksRegexPluralAndMarkdownMatchEveryRecordedKey()
    {
        var slices = Recorded["str_slices"]!.AsObject();
        var checkedTopKeys = new HashSet<string>(StringComparer.Ordinal);

        void Mark(string key) => checkedTopKeys.Add(key);

        Mark("after");
        Assert.Equal(StrArr(slices["after"]), new[] {
            Str.After("This is my name", "This is"),
            Str.After("This is my name", "missing"),
            Str.After("a.b.c", "."),
            Str.After("hello", ""),
        });

        Mark("afterLast");
        Assert.Equal(StrArr(slices["afterLast"]), new[] {
            Str.AfterLast(@"App\Http\Controllers\Controller", @"\"),
            Str.AfterLast("hello", "."),
            Str.AfterLast("a.b.c", "."),
            Str.AfterLast("hello", ""),
        });

        Mark("before");
        Assert.Equal(StrArr(slices["before"]), new[] {
            Str.Before("This is my name", "my name"),
            Str.Before("This is my name", "missing"),
            Str.Before("a.b.c", "."),
            Str.Before("hello", ""),
        });

        Mark("beforeLast");
        Assert.Equal(StrArr(slices["beforeLast"]), new[] {
            Str.BeforeLast("This is my name", "is"),
            Str.BeforeLast("a.b.c", "."),
            Str.BeforeLast("hello", "missing"),
            Str.BeforeLast("hello", ""),
        });

        Mark("between");
        Assert.Equal(StrArr(slices["between"]), new[] {
            Str.Between("This is my name", "This", "name"),
            Str.Between("[a] bc [d]", "[", "]"),
            Str.Between("hello", "", "l"),
            Str.Between("hello", "x", "y"),
        });

        Mark("betweenFirst");
        Assert.Equal(StrArr(slices["betweenFirst"]), new[] {
            Str.BetweenFirst("[a] bc [d]", "[", "]"),
            Str.BetweenFirst("hello", "x", "y"),
        });

        Mark("excerpt");
        Assert.Equal(StrNullArr(slices["excerpt"]), new[] {
            Str.Excerpt("This is my name", "my", radius: 3),
            Str.Excerpt("This is my name", "name", radius: 3, omission: "(...)"),
            Str.Excerpt("This is my name", "missing", radius: 3),
            Str.Excerpt("Café résumé naïve", "résumé", radius: 4),
        });

        Mark("chop");
        Assert.Equal(StrArr(slices["chop"]), new[] {
            Str.ChopStart("https://laravel.com", "https://"),
            Str.ChopStart("https://laravel.com", ["http://", "https://"]),
            Str.ChopEnd("app/Models/User.php", ".php"),
            Str.ChopEnd("app/Models/User.php", [".txt", ".php"]),
        });

        Mark("start_finish_wrap");
        Assert.Equal(StrArr(slices["start_finish_wrap"]), new[] {
            Str.Start("this/string", "/"),
            Str.Start("/this/string", "/"),
            Str.Finish("this/string", "/"),
            Str.Finish("this/string/", "/"),
            Str.Wrap("Laravel", "\""),
            Str.Wrap("Laravel", "<", ">"),
            Str.Unwrap("\"Laravel\"", "\""),
            Str.Unwrap("[Laravel]", "[", "]"),
        });

        Mark("pad");
        Assert.Equal(StrArr(slices["pad"]), new[] {
            Str.PadBoth("James", 10, "_"),
            Str.PadBoth("James", 10),
            Str.PadLeft("James", 10, "-="),
            Str.PadRight("James", 10, "-"),
            Str.PadBoth("Café", 8, "*"),
        });

        // Diff all 17 recorded values under str_slices.replace
        Mark("replace");
        var replaceExp = slices["replace"]!.AsArray();
        Assert.Equal(17, replaceExp.Count);
        Assert.Equal(replaceExp[0]!.GetValue<string>(), Str.Replace("8.x", "12.x", "Laravel 8.x"));
        Assert.Equal(replaceExp[1]!.GetValue<string>(), Str.Replace("laravel", "LaraNet", "Laravel 12", caseSensitive: false));
        Assert.Equal(replaceExp[2]!.GetValue<string>(), Str.ReplaceArray("?", ["8:30", "9:00"], "The event will take place between ? and ?"));
        Assert.Equal(replaceExp[3]!.GetValue<string>(), Str.ReplaceFirst("the", "a", "the quick brown fox jumps over the lazy dog"));
        Assert.Equal(replaceExp[4]!.GetValue<string>(), Str.ReplaceLast("the", "a", "the quick brown fox jumps over the lazy dog"));
        Assert.Equal(replaceExp[5]!.GetValue<string>(), Str.ReplaceStart("Hello", "LaraNet", "Hello World Hello"));
        Assert.Equal(replaceExp[6]!.GetValue<string>(), Str.ReplaceEnd("Hello", "LaraNet", "Hello World Hello"));
        Assert.Equal(replaceExp[7]!.GetValue<string>(), Str.Remove("e", "Peter Piper picked a peck of pickled peppers."));
        Assert.Equal(replaceExp[8]!.GetValue<string>(), Str.Remove("E", "Peter Piper picked a peck of pickled peppers.", caseSensitive: false));
        Assert.Equal(replaceExp[9]!.GetValue<string>(), Str.Swap(new Dictionary<string, string> { ["Tacos"] = "Burritos", ["great"] = "fantastic" }, "Tacos are great!"));
        Assert.Equal(replaceExp[10]!.GetValue<string>(), Str.SubstrReplace("1300", ":", 2));
        Assert.Equal(replaceExp[11]!.GetValue<string>(), Str.SubstrReplace("1300", ":", 2, 0));
        Assert.Equal(replaceExp[12]!.GetValue<int>(), Str.SubstrCount("If you like ice cream, you will like snow cones.", "like"));
        Assert.Equal(replaceExp[13]!.GetValue<int>(), Str.SubstrCount("If you like ice cream, you will like snow cones.", "like", 10, 20));
        Assert.Equal(replaceExp[14]!.GetValue<int>(), Str.Position("Hello, World!", "World"));
        Assert.False(replaceExp[15]!.GetValue<bool>());
        Assert.Null(Str.Position("Hello, World!", "missing")); // PHP returns false
        Assert.Equal(replaceExp[16]!.GetValue<string>(), Str.Repeat("a", 5));

        Mark("checks");
        var checks = slices["checks"]!.AsObject();
        Assert.Equal(BoolArr(checks["contains"]), new[] {
            Str.Contains("This is my name", "my"),
            Str.Contains("This is my name", ["my", "foo"]),
            Str.Contains("This is my name", "MY", ignoreCase: true),
            Str.ContainsAll("This is my name", ["my", "name"]),
            Str.DoesntContain("This is my name", "foo"),
        });
        Assert.Equal(BoolArr(checks["startsEnds"]), new[] {
            Str.StartsWith("This is my name", "This"),
            Str.StartsWith("This is my name", ["Foo", "This"]),
            Str.EndsWith("This is my name", "name"),
            Str.DoesntStartWith("This is my name", "Foo"),
            Str.DoesntEndWith("This is my name", "Foo"),
        });
        Assert.Equal(BoolArr(checks["is"]), new[] {
            Str.Is("foo/*", "foo/bar/baz"),
            Str.Is("foo/*", "bar/baz"),
            Str.Is(["foo/*", "bar/*"], "bar/baz"),
            Str.Is("foo/*", "FOO/bar", ignoreCase: true),
            Str.Is("foo/*", "foo/\nbar"),
        });
        Assert.Equal(BoolArr(checks["isJson"]), new[] {
            Str.IsJson("[1,2,3]"),
            Str.IsJson("{\"a\":1}"),
            Str.IsJson("not json"),
            Str.IsJson(""),
        });
        Assert.Equal(BoolArr(checks["isUuid"]), new[] {
            Str.IsUuid("a0a2a2d2-0b87-4a18-83f2-2529882be2de"),
            Str.IsUuid("not-a-uuid"),
        });
        Assert.Equal(BoolArr(checks["isUlid"]), new[] {
            Str.IsUlid("01ARZ3NDEKTSV4RRFFQ69G5FAV"),
            Str.IsUlid("not-a-ulid"),
        });
        Assert.Equal(BoolArr(checks["isUrl"]), new[] {
            Str.IsUrl("https://laravel.com"),
            Str.IsUrl("ftp://example.com"),
            Str.IsUrl("https://laravel.com", ["http", "https"]),
            Str.IsUrl("ftp://example.com", ["http", "https"]),
            Str.IsUrl("not-a-url"),
        });
        var pcExp = checks["parseCallback"]!.AsArray();
        var (pc0a, pc0b) = Str.ParseCallback("Class@method", "foo");
        var (pc1a, pc1b) = Str.ParseCallback("Class", "foo");
        var (pc2a, pc2b) = Str.ParseCallback("Class");
        Assert.Equal(StrNullArr(pcExp[0]), new[] { pc0a, pc0b });
        Assert.Equal(StrNullArr(pcExp[1]), new[] { pc1a, pc1b });
        Assert.Equal(StrNullArr(pcExp[2]), new[] { pc2a, pc2b });

        Mark("regex");
        var regex = slices["regex"]!.AsObject();
        Assert.Equal(BoolArr(regex["isMatch"]), new[] {
            Str.IsMatch("/foo (.*)/", "foo bar"),
            Str.IsMatch("/foo (.*)/", "baz"),
        });
        Assert.Equal(StrArr(regex["match"]), new[] {
            Str.Match("/bar/", "foo bar"),
            Str.Match("/foo (.*)/", "foo bar"),
            Str.Match("/nope/", "foo bar"),
        });
        Assert.Equal(StrArr(regex["matchAll"]![0]), Str.MatchAll("/bar/", "bar foo bar").Values().ToArray());
        Assert.Equal(StrArr(regex["matchAll"]![1]), Str.MatchAll("/f(\\w*)/", "bar fun bar fly").Values().ToArray());
        Assert.Equal(regex["replaceMatches"]![0]!.GetValue<string>(), Str.ReplaceMatches("/[^A-Za-z0-9]++/", "", "(+1) 501-555-1000"));

        Mark("plural");
        var plural = slices["plural"]!.AsObject();
        Assert.Equal(StrArr(plural["car"]), new[] { Str.Plural("car"), Str.Plural("car", 1), Str.Plural("car", 2), Str.Singular("cars") });
        Assert.Equal(StrArr(plural["child"]), new[] { Str.Plural("child"), Str.Singular("children") });
        Assert.Equal(StrArr(plural["person"]), new[] { Str.Plural("person"), Str.Singular("people") });
        Assert.Equal(StrArr(plural["Car"]), new[] { Str.Plural("Car"), Str.Plural("CAR"), Str.Singular("CARS") });
        Assert.Equal(StrArr(plural["pluralStudly"]), new[] { Str.PluralStudly("VerifiedHuman"), Str.PluralStudly("UserFeedback") });
        Assert.Equal(StrArr(plural["pluralPascal"]), new[] { Str.PluralPascal("VerifiedHuman") });

        // Diff EVERY recorded markdown key byte-for-byte against league/commonmark
        Mark("markdown");
        var md = slices["markdown"]!.AsObject();
        var mdActual = new Dictionary<string, string>
        {
            ["basic"] = Str.Markdown("# Laravel"),
            ["bold_code"] = Str.Markdown("**bold** and `code`"),
            ["table"] = Str.Markdown("| a | b |\n|---|---|\n| 1 | 2 |"),
            ["inline"] = Str.InlineMarkdown("**Laravel**"),
            ["inline_heading"] = Str.InlineMarkdown("# Heading"),
            ["safe_html_strip"] = Str.Markdown("<div>hi</div><script>x</script>"),
            ["safe_html_escape"] = Str.Markdown("<div>hi</div>", new MarkdownOptions { HtmlInput = HtmlInputMode.Escape }),
            ["safe_unsafe_link"] = Str.Markdown("[x](javascript:alert(1))"),
            ["safe_autolink_js"] = Str.Markdown("<javascript:alert(1)>"),
            ["safe_autolink_js_upper"] = Str.Markdown("<JAVASCRIPT:alert(1)>"),
            ["safe_autolink_vbscript"] = Str.Markdown("<vbscript:msgbox(1)>"),
            ["safe_autolink_data_b64"] = Str.Markdown("<data:text/html;base64,PHNjcmlwdD5hbGVydCgxKTwvc2NyaXB0Pg==>"),
            ["safe_autolink_file"] = Str.Markdown("<file:///etc/passwd>"),
            ["safe_inline_autolink_js"] = Str.InlineMarkdown("<javascript:alert(1)>"),
            ["safe_ref_js"] = Str.Markdown("[x][r]\n\n[r]: javascript:alert(1)"),
            ["safe_entity_js"] = Str.Markdown("[x](&#106;avascript:alert(1))"),
            ["safe_space_js"] = Str.Markdown("[x]( javascript:alert(1) )"),
            ["safe_image_js"] = Str.Markdown("![x](javascript:alert(1))"),
            ["safe_image_data_png"] = Str.Markdown("![x](data:image/png;base64,AAAA)"),
            ["safe_image_data_svg"] = Str.Markdown("![x](data:image/svg+xml;base64,AAAA)"),
            ["safe_protocol_relative"] = Str.Markdown("[x](//evil.example/path)"),
        };
        foreach (var (k, v) in md)
        {
            Assert.True(mdActual.ContainsKey(k), $"Unchecked markdown recording key: {k}");
            Assert.Equal(v!.GetValue<string>(), mdActual[k]);
        }

        // Verify every top-level key in str_slices was checked
        foreach (var (k, _) in slices)
            Assert.Contains(k, checkedTopKeys);
    }

    [Fact]
    public void StringableMatchesEveryRecordedKeyAndFluentHelpers()
    {
        var sb = Recorded["stringable"]!.AsObject();
        var checkedKeys = new HashSet<string>(StringComparer.Ordinal);
        void Mark(string k) => checkedKeys.Add(k);

        Mark("chain"); Assert.Equal(sb["chain"]!.GetValue<string>(), Str.Of("  Hello World  ").Trim().Lower().Replace("world", "laranet").Title().Value);
        Mark("basename"); Assert.Equal(sb["basename"]!.GetValue<string>(), Str.Of("/foo/bar/baz.php").Basename().Value);
        Mark("basename_suffix"); Assert.Equal(sb["basename_suffix"]!.GetValue<string>(), Str.Of("/foo/bar/baz.php").Basename(".php").Value);
        Mark("dirname"); Assert.Equal(sb["dirname"]!.GetValue<string>(), Str.Of("/foo/bar/baz.php").Dirname().Value);
        Mark("dirname_2"); Assert.Equal(sb["dirname_2"]!.GetValue<string>(), Str.Of("/foo/bar/baz.php").Dirname(2).Value);
        Mark("classBasename"); Assert.Equal(sb["classBasename"]!.GetValue<string>(), Str.Of(@"App\Http\Controllers\PostController").ClassBasename().Value);
        Mark("explode"); Assert.Equal(StrArr(sb["explode"]), Str.Of("foo bar baz").Explode(" ").Values().ToArray());
        Mark("split"); Assert.Equal(StrArr(sb["split"]), Str.Of("one, two, three").Split(@"/[\s,]+/").Values().ToArray());
        Mark("stripTags"); Assert.Equal(sb["stripTags"]!.GetValue<string>(), Str.Of("<p>Hello <b>World</b></p>").StripTags().Value);
        Mark("stripTags_allow"); Assert.Equal(sb["stripTags_allow"]!.GetValue<string>(), Str.Of("<p>Hello <b>World</b></p>").StripTags("<b>").Value);
        Mark("toBoolean");
        Assert.Equal(BoolArr(sb["toBoolean"]), new[] {
            Str.Of("true").ToBoolean(),
            Str.Of("1").ToBoolean(),
            Str.Of("false").ToBoolean(),
            Str.Of("0").ToBoolean(),
            Str.Of("yes").ToBoolean(),
        });
        Mark("toInteger"); Assert.Equal(sb["toInteger"]!.GetValue<int>(), Str.Of("42").ToInteger());
        Mark("toFloat"); Assert.Equal(sb["toFloat"]!.GetValue<double>(), Str.Of("3.14").ToFloat());
        Mark("hash_sha256"); Assert.Equal(sb["hash_sha256"]!.GetValue<string>(), Str.Of("hello").Hash("sha256").Value);

        foreach (var (k, _) in sb)
            Assert.Contains(k, checkedKeys);

        // Fluent control helpers: Pipe, Tap, When*, ToUri
        var tapped = string.Empty;
        var piped = Str.Of("hello")
            .Tap(s => tapped = s.Value)
            .When(true, s => s.Upper())
            .When(false, s => s.Lower())
            .Unless(false, s => s.Append("!"))
            .WhenContains("ELL", s => s.Append("?"))
            .WhenEmpty(s => s.Append("empty"))
            .WhenNotEmpty(s => s.Prepend(">"))
            .Pipe(s => s.Value.Length);
        Assert.Equal("hello", tapped);
        Assert.Equal(8, piped); // ">HELLO!?"

        var uri = Str.Of("https://example.com/path?a=1").ToUri();
        Assert.NotNull(uri);
        Assert.Equal("https", uri!.Scheme);
        Assert.Equal("example.com", uri.Host);

        // Additional Stringable / Str methods backed by Same rows (N9)
        Str.FlushCache();
        Assert.True(Str.Of("abc").Exactly("abc"));
        Assert.True(Str.Of("abc").IsNotEmpty());
        Assert.True(Str.Of("abc123").Test(@"/\d+/"));
        Assert.Equal("ok", Str.Of("foo bar").WhenContainsAll(["foo", "bar"], _ => Str.Of("ok")).Value);
        Assert.Equal("ok", Str.Of("abc").WhenDoesntEndWith("z", _ => Str.Of("ok")).Value);
        Assert.Equal("ok", Str.Of("abc").WhenDoesntStartWith("z", _ => Str.Of("ok")).Value);
        Assert.Equal("ok", Str.Of("abc").WhenEndsWith("c", _ => Str.Of("ok")).Value);
        Assert.Equal("ok", Str.Of("abc").WhenStartsWith("a", _ => Str.Of("ok")).Value);
        Assert.Equal("ok", Str.Of("abc").WhenExactly("abc", _ => Str.Of("ok")).Value);
        Assert.Equal("ok", Str.Of("abc").WhenNotExactly("xyz", _ => Str.Of("ok")).Value);
        Assert.Equal("ok", Str.Of("foo/bar").WhenIs("foo/*", _ => Str.Of("ok")).Value);
        Assert.Equal("ok", Str.Of("ascii").WhenIsAscii(_ => Str.Of("ok")).Value);
        Assert.Equal("ok", Str.Of("01ARZ3NDEKTSV4RRFFQ69G5FAV").WhenIsUlid(_ => Str.Of("ok")).Value);
        Assert.Equal("ok", Str.Of("a0a2a2d2-0b87-4a18-83f2-2529882be2de").WhenIsUuid(_ => Str.Of("ok")).Value);
        Assert.Equal("ok", Str.Of("abc123").WhenTest(@"/\d+/", _ => Str.Of("ok")).Value);
        Assert.Equal(new DateTimeOffset(2025, 1, 15, 0, 0, 0, TimeSpan.Zero), Str.Of("2025-01-15T00:00:00Z").ToDate());
    }

    [Fact]
    public void StripTagsMatchesRecordedPhp84Cases()
    {
        // Regression for G4 & M1: all 32 cases recorded on Linux PHP 8.4.28 (NUL bytes inside/outside tags,
        // ASCII-only whitespace after '<', quoted '>' inside attributes, nested '<<b>>', trailing '<', and NUL in allowed tags).
        var cases = new (string Input, string? Allowed, string Expected)[]
        {
            ("a\0b", null, "ab"),
            ("<b>x\0y</b>", null, "xy"),
            ("<\0script>x</script>", null, "x"),
            ("<b\0>x</b>", "<b>", "<b>x</b>"),
            ("x<\0", null, "x"),
            ("<!-- \0 -->y", null, "y"),
            ("a < \0 b", null, "a <  b"),
            ("<a href='\0'>t</a>", "<a>", "<a href=''>t</a>"),
            ("\0<b>", null, ""),
            ("<b>\0", null, ""),
            ("a<", null, "a"),
            ("1 < 2 and 3 > 2", null, "1 < 2 and 3 > 2"),
            ("<?php echo 1 ?>z", null, "z"),
            ("<scr\0ipt>alert(1)</scr\0ipt>", "<script>", "<script>alert(1)</script>"),
            ("<\0b>bold</b>", "<b>", "<b>bold</b>"),
            ("\0\0", null, ""),
            ("<p>para</p>\0<i>it</i>", "<p>", "<p>para</p>it"),
            ("<", null, ""),
            ("a<b", null, "a"),
            ("1 <2", null, "1 "),
            ("a < b > c", "<b>", "a < b > c"),
            ("a<\u00A0b>c", null, "ac"),
            ("<a href=\"x>y\">t</a>", null, "t"),
            ("<b title='a>b'>x</b>", "<b>", "<b title='ab'>x</b>"),
            ("<<b>>x", null, "x"),
            ("<b><i>x</i></b>", "<b>", "<b>x</b>"),
            ("x<br/>y", "<br>", "x<br/>y"),
            ("<B>x</B>", "<b>", "<B>x</B>"),
            ("<!-- c -->d", "<b>", "d"),
            ("a<\tb>c", null, "a<\tb>c"),
            ("a\0<", null, "a"),
            ("<b>\0x", "<b\0>", "x"),
            // Complete tag name matching and PHP allow-list whitespace rules (verified on Linux PHP 8.4.28):
            ("<a:b>text</a:b>", "<a>", "text"),
            ("<b.data>text</b.data>", "<b>", "text"),
            ("<a-b>text</a-b>", "<a>", "text"),
            ("<a:b>text</a:b>", "<a:b>", "<a:b>text</a:b>"),
            ("<b.data>text</b.data>", "<b.data>", "<b.data>text</b.data>"),
            ("<b>a</b><a>z</a>", "< b ><a>", "a<a>z</a>"),
            ("<b>a</b><a>z</a>", "<b ><a>", "a<a>z</a>"),
            ("<b>a</b><a>z</a>", "< b><a>", "a<a>z</a>"),
            ("<b>a</b><a>z</a>", "<b\t><a>", "a<a>z</a>"),
            ("<b>a</b><a>z</a>", "<b\n><a>", "a<a>z</a>"),
        };

        foreach (var (input, allowed, expected) in cases)
            Assert.Equal(expected, Str.Of(input).StripTags(allowed).Value);
    }

    private static string[] StrArr(JsonNode? node) => node!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
    private static string?[] StrNullArr(JsonNode? node) => node!.AsArray().Select(n => n?.GetValue<string>()).ToArray();
    private static bool[] BoolArr(JsonNode? node) => node!.AsArray().Select(n => n!.GetValue<bool>()).ToArray();
}

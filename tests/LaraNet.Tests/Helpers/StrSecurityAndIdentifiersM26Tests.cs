using System.Diagnostics;
using System.Text.RegularExpressions;
using LaraNet.Core.Support;
using Xunit;

namespace LaraNet.Tests.Helpers;

public sealed class StrSecurityAndIdentifiersM26Tests
{
    [Fact]
    public void MarkdownDefaultsStripHtmlAndRefuseAllUnsafeLinkForms()
    {
        // Regression for B1 & m5: inline links, reference links, autolinks, images, case variants,
        // whitespace/control chars, entity-encoded and percent-encoded schemes.
        string[] unsafeInputs =
        [
            "<javascript:alert(1)>",
            "<JAVASCRIPT:alert(1)>",
            "<vbscript:msgbox(1)>",
            "<data:text/html,<script>alert(1)</script>>",
            "<data:text/html;base64,PHNjcmlwdD5hbGVydCgxKTwvc2NyaXB0Pg==>",
            "<file:///etc/passwd>",
            "[x][r]\n\n[r]: javascript:alert(1)",
            "[x](<javascript:alert(1)>)",
            "[x]( javascript:alert(1) )",
            "[x](java\tscript:alert(1))",
            "[x](jav&#x09;ascript:alert(1))",
            "[x](&#106;avascript:alert(1))",
            "[x](java%73cript:alert(1))",
            "[x](%6aavascript:alert(1))",
            "[x](%256aavascript:alert(1))",
            "[x](data:image/png;base64,AAAA)",
            "![x](javascript:alert(1))",
            "![x](data:image/svg+xml;base64,PHN2Zz4=)",
            "<img src=x onerror=alert(1)>",
            "a <img src=x onerror=alert(1)> b",
        ];

        var badPattern = new Regex(
            @"(?i)href=""\s*(javascript|vbscript|data:|file:)|href=""""|src=""\s*(javascript|vbscript|file:|data:image/svg)|<img[^>]*onerror|<script",
            RegexOptions.CultureInvariant);

        foreach (var input in unsafeInputs)
        {
            var html = Str.Markdown(input);
            var inline = Str.InlineMarkdown(input);
            Assert.False(badPattern.IsMatch(html), $"Unsafe Markdown output for {input}: {html}");
            Assert.False(badPattern.IsMatch(inline), $"Unsafe InlineMarkdown output for {input}: {inline}");
        }

        // Safe links & allowed data:image/* remain intact.
        Assert.Contains("href=\"https://example.com\"", Str.Markdown("<https://example.com>"), StringComparison.Ordinal);
        Assert.Contains("href=\"//evil.example/path\"", Str.Markdown("[x](//evil.example/path)"), StringComparison.Ordinal);
        Assert.Contains("src=\"data:image/png;base64,AAAA\"", Str.Markdown("![png](data:image/png;base64,AAAA)"), StringComparison.Ordinal);
        Assert.Equal("<p><a>javascript:alert(1)</a></p>\n", Str.Markdown("<javascript:alert(1)>"));
        Assert.Equal("<a>javascript:alert(1)</a>\n", Str.InlineMarkdown("<javascript:alert(1)>"));
        Assert.Equal("&lt;div&gt;hi&lt;/div&gt;\n", Str.Markdown("<div>hi</div>", new MarkdownOptions { HtmlInput = HtmlInputMode.Escape }));
    }

    [Fact]
    public void MarkdownDataImagePrefixRequiresDelimiter()
    {
        Assert.False(Markdown.IsUnsafe("data:image/png;base64,AAAA", isImage: true));
        Assert.False(Markdown.IsUnsafe("data:image/gif,abc", isImage: true));
        Assert.True(Markdown.IsUnsafe("data:image/png+xml;base64,AAAA", isImage: true));
        Assert.True(Markdown.IsUnsafe("data:image/png;base64,AAAA", isImage: false));
    }

    [Fact]
    public void MarkdownLaravelOptInAllowsRawHtmlAndUnsafeLinks()
    {
        var html = Str.Markdown("<div>ok</div> [x](javascript:alert(1))", MarkdownOptions.Laravel);
        Assert.Contains("<div>ok</div>", html, StringComparison.Ordinal);
        Assert.Contains("javascript:alert(1)", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RegexHelpersResistCatastrophicBacktrackingIncludingFallbackPath()
    {
        var evil = new string('a', 35) + "!";
        var sw = Stopwatch.StartNew();
        // NonBacktracking engine
        Assert.False(Str.IsMatch("/^(a+)+$/", evil));
        Assert.Equal(string.Empty, Str.Match("/^(a+)+$/", evil));
        Assert.Equal(evil, Str.ReplaceMatches("/^(a+)+$/", "x", evil));
        Assert.False(Str.Is(string.Concat(Enumerable.Repeat("*a", 500)) + "*b", new string('a', 2000)));
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"NonBacktracking ReDoS check took too long: {sw.Elapsed}");

        // Regression for m2: backtracking fallback (backreference & lookahead) respects 100 ms timeout and fails open.
        var fallbackSw = Stopwatch.StartNew();
        Assert.False(Str.IsMatch(@"/^(a+)+\1$/", evil));
        Assert.Equal(string.Empty, Str.Match(@"/^(?=(a+)+$)a/", evil));
        fallbackSw.Stop();
        Assert.True(fallbackSw.Elapsed < TimeSpan.FromMilliseconds(600), $"Backtracking fallback took too long: {fallbackSw.Elapsed}");
    }

    [Fact]
    public void Uuid7IsStrictlyMonotonicWithinBurst()
    {
        // Regression for M6: 20,000 consecutive v7 UUIDs must be strictly monotonically increasing.
        var prev = string.Empty;
        var outOfOrder = 0;
        for (var i = 0; i < 20_000; i++)
        {
            var current = Str.Uuid7().ToString();
            Assert.Equal('7', current[14]);
            if (prev.Length > 0 && string.CompareOrdinal(current, prev) <= 0)
                outOfOrder++;
            prev = current;
        }
        Assert.Equal(0, outOfOrder);

        // Explicit timestamp is honoured
        var fixedTime = new DateTimeOffset(2022, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var stamped = Str.Uuid7(fixedTime).ToString("N");
        var ms = Convert.ToInt64(stamped[..12], 16);
        Assert.Equal(fixedTime.ToUnixTimeMilliseconds(), ms);
    }

    [Fact]
    public void OrderedUuidUsesTenMicrosecondUnitsMatchingLaravel()
    {
        // Regression for m1: ramsey/uuid CombGenerator encodes 48-bit 10-microsecond units.
        var before = (DateTimeOffset.UtcNow.UtcTicks - DateTimeOffset.UnixEpoch.Ticks) / 100;
        var ordered = Str.OrderedUuid();
        var after = (DateTimeOffset.UtcNow.UtcTicks - DateTimeOffset.UnixEpoch.Ticks) / 100;
        var hex = ordered.ToString("N");
        var first48 = Convert.ToInt64(hex[..12], 16);
        Assert.Equal('4', ordered.ToString()[14]);
        Assert.InRange(first48, before - 10, after + 10);
    }

    [Fact]
    public void UlidHonorsExplicitPastTimestampAfterCurrentUlid()
    {
        // Regression for M7: Str.Ulid(pastTime) after Str.Ulid() must keep the past timestamp.
        var nowUlid = Str.Ulid();
        var pastTime = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var pastUlid = Str.Ulid(pastTime);
        Assert.Equal(pastTime, pastUlid.Time);
        Assert.True(string.CompareOrdinal(pastUlid.ToString(), nowUlid.ToString()) < 0);
    }

    [Fact]
    public async Task RandomPasswordUuidAndUlidHaveExpectedFormatsAndIsolation()
    {
        var randoms = Enumerable.Range(0, 20).Select(_ => Str.Random(32)).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(20, randoms.Count);
        Assert.All(randoms, r =>
        {
            Assert.Equal(32, r.Length);
            Assert.All(r, c => Assert.Contains(c, "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789"));
        });

        var pw = Str.Password(24);
        Assert.Equal(24, pw.Length);
        Assert.True(pw.Any(char.IsLetter) && pw.Any(char.IsDigit) && pw.Any(c => !char.IsLetterOrDigit(c)));

        var u1 = Str.Ulid();
        var u2 = Str.Ulid();
        Assert.True(Str.IsUlid(u1.ToString()));
        Assert.True(string.CompareOrdinal(u1.ToString(), u2.ToString()) < 0);

        // Factory sequence isolation
        var fixedGuid = Guid.Parse("11111111-2222-4333-8444-555555555555");
        Str.CreateUuidsUsing(() => fixedGuid);
        try
        {
            Assert.Equal(fixedGuid, Str.Uuid());
            var other = await Task.Run(() => Str.Uuid());
            Assert.Equal(fixedGuid, other);
        }
        finally
        {
            Str.CreateUuidsNormally();
        }
        Assert.NotEqual(fixedGuid, Str.Uuid());
    }
}

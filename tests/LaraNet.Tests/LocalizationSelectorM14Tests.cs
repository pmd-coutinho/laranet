using System.Globalization;
using System.Runtime.CompilerServices;
using LaraNet.Core.Localization;
using Xunit;

namespace LaraNet.Tests;

/// <summary>
/// M14 parity: Laravel 12.x's <c>TranslationMessageSelectorTest</c>, ported case by case, and the plural rules of
/// every locale against <c>Golden/plural-index.txt</c>.
/// </summary>
/// <remarks>
/// The golden file is the output of Laravel's own <c>MessageSelector::getPluralIndex</c> run in PHP 8 (no
/// reimplementation): every locale its <c>switch</c> names, plus <c>xx</c>, <c>pt-BR</c> and the empty locale (no rule:
/// index 0), for the numbers in <see cref="GoldenNumbers"/>. Each line is <c>locale:index,index,...</c>.
/// </remarks>
public sealed class LocalizationSelectorM14Tests
{
    private static readonly double[] GoldenNumbers =
        [0, 1, 2, 3, 4, 5, 7, 8, 10, 11, 12, 14, 19, 20, 21, 22, 25, 99, 100, 101, 102, 103, 111, 112, 1000, 1001, -1, -2, -11, 0.5, 1.5, 2.75];

    public static TheoryData<string, string, double> ChooseTestData() => new()
    {
        { "first", "first", 1 },
        { "first", "first", 10 },
        { "first", "first|second", 1 },
        { "second", "first|second", 10 },
        { "second", "first|second", 0 },

        { "first", "{0}  first|{1}second", 0 },
        { "first", "{1}first|{2}second", 1 },
        { "second", "{1}first|{2}second", 2 },
        { "first", "{2}first|{1}second", 2 },
        { "second", "{9}first|{10}second", 0 },
        { "first", "{9}first|{10}second", 1 },
        { "", "{0}|{1}second", 0 },
        { "", "{0}first|{1}", 1 },
        { "second", "{1.3}first|{2.3}second", .3 },
        { "first", "{1.3}first|{2.3}second", 1.3 },
        { "second", "{1.3}first|{2.3}second", 2.3 },
        { "first\n            line", "{1}first\n            line|{2}second", 1 },
        { "first \n\n            line", "{1}first \n\n            line|{2}second", 1 },

        { "first", "{0}  first|[1,9]second", 0 },
        { "second", "{0}first|[1,9]second", 1 },
        { "second", "{0}first|[1,9]second", 10 },
        { "first", "{0}first|[2,9]second", 1 },
        { "second", "[4,*]first|[1,3]second", 1 },
        { "first", "[4,*]first|[1,3]second", 100 },
        { "second", "[1,5]first|[6,10]second", 7 },
        { "first", "[*,4]first|[5,*]second", 1 },
        { "second", "[5,*]first|[*,4]second", 1 },
        { "second", "[5,*]first|[*,4]second", 0 },

        { "first", "{0}first|[1,3]second|[4,*]third", 0 },
        { "second", "{0}first|[1,3]second|[4,*]third", 1 },
        { "third", "{0}first|[1,3]second|[4,*]third", 9 },

        { "first", "[*,-1]first|{0}second|[1,*]third", -4 },
        { "first", "[*,-1] first|{0} second|[1,*] third", -4 },
        { "second", "[*,-1]first|{0}second|[1,*]third", 0 },
        { "second", "[*,-1] first|{0} second|[1,*] third", 0 },
        { "third", "[*,-1]first|{0}second|[1,*]third", 9 },
        { "first", "[-5,-1]first|{0}second|[1,*]third", -4 },

        { "first", "first|second|third", 1 },
        { "second", "first|second|third", 9 },
        { "second", "first|second|third", 0 },

        { "first", "{0}  first | { 1 } second", 0 },
        { "second", "{0}  first | { 1 } second", 1 },
        { "first", "[4,*]first | [1,3]second", 100 },
        { "second", "[4,*]first | [1,3]second", 1 },

        { "[first](//example.com)", "[first](//example.com)|[second](//test.com)", 1 },
        { "[second](//test.com)", "[first](//example.com)|[second](//test.com)", 2 },
        { "[first](//example.com)", "{0}[first](//example.com)|{1}[second](//test.com)", 0 },
        { "[second](//test.com)", "{0}[first](//example.com)|{1}[second](//test.com)", 1 },
        { "[first](//example.com)", "{0}[first](//example.com)|[2,*][second](//test.com)", 0 },
        { "[first](//example.com)", "{0}[first](//example.com)|[2,*][second](//test.com)", 1 },
        { "[second](//test.com)", "{0}[first](//example.com)|[2,*][second](//test.com)", 10 },
        { "[first](//example.com)", "{0}[first](//example.com)|{2.3}[second](//test.com)", 0 },
        { "[first](//example.com)", "{0}[first](//example.com)|{2.3}[second](//test.com)", 1 },
        { "[second](//test.com)", "{0}[first](//example.com)|{2.3}[second](//test.com)", 2.3 },
    };

    [Theory]
    [MemberData(nameof(ChooseTestData))]
    public void Choose(string expected, string id, double number)
        => Assert.Equal(expected, MessageSelector.Default.Choose(id, number, "en"));

    [Fact]
    public void ChooseWithFloatDoesNotTriggerDeprecation()
        => Assert.Equal("many", MessageSelector.Default.Choose("{0} zero|{1} one|[2,*] many", 2.75, "pl"));

    [Fact]
    public void ChoosePluralizesFloats()
        => Assert.Equal("plural", MessageSelector.Default.Choose("singular|plural", 0.5, "en"));

    public static TheoryData<string, string> GoldenLines()
    {
        var data = new TheoryData<string, string>();
        foreach (var line in File.ReadAllLines(GoldenPath()))
        {
            if (line.Length == 0)
                continue;
            var colon = line.LastIndexOf(':');
            data.Add(line[..colon], line[(colon + 1)..]);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(GoldenLines))]
    public void PluralIndexMatchesLaravelForEveryLocale(string locale, string expected)
    {
        var actual = string.Join(",", GoldenNumbers.Select(n => MessageSelector.Default.GetPluralIndex(locale, n).ToString(CultureInfo.InvariantCulture)));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void TheGoldenFileCoversEveryRuleFamily()
    {
        var locales = GoldenLines().Select(static row => (string)row[0]).ToHashSet(StringComparer.Ordinal);
        Assert.True(locales.Count >= 280, $"{locales.Count} locales");
        Assert.Contains("pt", locales);
        Assert.Contains("pt_BR", locales);
        Assert.Contains("ru", locales);
        Assert.Contains("ar", locales);
        Assert.Contains("cy", locales);
        Assert.Contains("", locales);
    }

    [Theory]
    [InlineData("pt", 0, "{0} nenhum|{1} um|[2,*] :count", "nenhum")]
    [InlineData("pt", 1, "um|vários", "um")]
    [InlineData("pt", 0, "um|vários", "vários")]
    [InlineData("pt_BR", 0, "um|vários", "vários")] // Laravel 12 gives pt_BR the English rule, as pt
    [InlineData("ru", 21, "яблоко|яблока|яблок", "яблоко")]
    [InlineData("ru", 22, "яблоко|яблока|яблок", "яблока")]
    [InlineData("ru", 25, "яблоко|яблока|яблок", "яблок")]
    public void PluralFormsPerLocale(string locale, double number, string line, string expected)
        => Assert.Equal(expected, MessageSelector.Default.Choose(line, number, locale));

    [Fact]
    public void AnIndexPastTheLastSegmentUsesTheFirst()
        // Laravel: "$segments[$pluralIndex] ?? $segments[0]".
        => Assert.Equal("a", MessageSelector.Default.Choose("a|b", 25, "ru"));

    private static string GoldenPath([CallerFilePath] string path = "")
        => Path.Combine(Path.GetDirectoryName(path)!, "Golden", "plural-index.txt");
}

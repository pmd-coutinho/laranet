using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LaraNet.Core.Localization;
using Xunit;

namespace LaraNet.Tests;

/// <summary>
/// M14 review: LaraNet against Laravel's own output. <c>conformance/m14-laravel/cases.json</c> was run through Laravel 12
/// (illuminate/translation, validation, Number), Carbon 3 and Symfony's Request under PHP 8.5 with ICU 73.2, and the
/// answers were recorded in <c>recorded/laravel.json</c> by <c>run-laravel.sh</c>. This test runs the same cases through
/// LaraNet, without PHP, and compares. A case LaraNet answers differently on purpose is listed, with its reason, in
/// <c>documented-differences.json</c>; a listed case that has started to match fails too, so the list stays true.
/// </summary>
public sealed class LocalizationConformanceM14Tests
{
    internal static readonly string Root = ConformanceRoot();

    [Fact]
    public void LaraNetMatchesLaravelOnEveryCaseExceptTheDocumentedDifferences()
    {
        var expected = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "recorded", "laravel.json")))!.AsObject();
        var documented = Documented();
        var actual = LaraNetAnswers();

        Assert.True(expected.Count > 550, $"recorded/laravel.json has {expected.Count} cases");
        var unexpected = new List<string>();
        var stale = new List<string>();
        var missing = new List<string>();
        foreach (var (key, laravel) in expected)
        {
            if (key.StartsWith("framework#", StringComparison.Ordinal))
                continue; // FrameworkLinesAreLaravelsEnglishFilesLineForLine
            if (!actual.TryGetValue(key, out var laranet))
            {
                missing.Add(key);
                continue;
            }
            var same = Same(laravel, laranet);
            var reason = documented.FirstOrDefault(d => d.Pattern.IsMatch(key));
            if (!same && reason.Pattern is null)
                unexpected.Add($"{key}: Laravel {laravel?.ToJsonString() ?? "null"}, LaraNet {laranet?.ToJsonString() ?? "null"}");
            else if (same && reason.Pattern is not null)
                stale.Add($"{key} matches now, but documented-differences.json lists it ({reason.Reason})");
        }
        Assert.True(missing.Count == 0, "LaraNet gave no answer for:\n" + string.Join("\n", missing));
        Assert.True(unexpected.Count == 0, "Undocumented differences from Laravel:\n" + string.Join("\n", unexpected));
        Assert.True(stale.Count == 0, string.Join("\n", stale));
    }

    [Fact]
    public void EveryDocumentedDifferenceNamesACaseAndAReason()
    {
        var expected = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "recorded", "laravel.json")))!.AsObject();
        foreach (var (pattern, reason) in Documented())
        {
            Assert.False(string.IsNullOrWhiteSpace(reason), pattern.ToString());
            Assert.Contains(expected, pair => pattern.IsMatch(pair.Key));
        }
    }

    // Laravel's English validation, auth, pagination and passwords files, which LaraNet.Core ships as JSON: identical
    // line for line, apart from LaraNet's added validation.binding section.
    [Theory]
    [InlineData("validation")]
    [InlineData("auth")]
    [InlineData("pagination")]
    [InlineData("passwords")]
    public void FrameworkLinesAreLaravelsEnglishFilesLineForLine(string group)
    {
        var expected = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "recorded", "laravel.json")))!["framework#" + group]!;
        var core = Path.GetFullPath(Path.Combine(Root, "..", "..", "src", "LaraNet.Core", "Localization", "lang", "en", group + ".json"));
        var shipped = JsonNode.Parse(File.ReadAllText(core))!.AsObject();
        if (group == "validation")
        {
            Assert.True(shipped.Remove("binding"), "validation.json has LaraNet's binding section");
        }
        Assert.True(Same(expected, shipped), $"{group}.json differs from Laravel's lang/en/{group}.php");
    }

    private static Dictionary<string, JsonNode?> LaraNetAnswers()
    {
        var cases = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "cases.json"))).RootElement;
        var answers = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);

        var i = 0;
        foreach (var c in cases.GetProperty("select").EnumerateArray())
            answers[$"select#{i++}"] = MessageSelector.Default.Choose(c[0].GetString()!, c[1].GetDouble(), c[2].GetString()!);

        i = 0;
        var empty = new Translator(TranslationCatalog.Empty);
        foreach (var c in cases.GetProperty("replace").EnumerateArray())
            answers[$"replace#{i++}"] = empty.MakeReplacements(c[0].GetString()!, Pairs(c[1]));

        var plain = new TranslatorOptions().Build();
        foreach (var localeElement in cases.GetProperty("locales").EnumerateArray())
        {
            var locale = localeElement.GetString()!;
            var number = new Lang(plain, locale, new TranslatorOptions()).Number;
            i = 0;
            foreach (var c in cases.GetProperty("number").EnumerateArray())
            {
                double D(int k) => c[k].GetDouble();
                int? I(int k) => c.GetArrayLength() > k && c[k].ValueKind == JsonValueKind.Number ? c[k].GetInt32() : null;
                JsonNode? result = c[0].GetString() switch
                {
                    "format" => number.Format(D(1), I(2), I(3)),
                    "percentage" => number.Percentage(D(1), I(2) ?? 0, I(3)),
                    "fileSize" => number.FileSize(D(1), I(2) ?? 0, I(3)),
                    "forHumans" => number.ForHumans(D(1), I(2) ?? 0, I(3)),
                    "abbreviate" => number.Abbreviate(D(1), I(2) ?? 0, I(3)),
                    "ordinal" => number.Ordinal(c[1].GetInt64()),
                    "spell" => number.Spell(D(1)),
                    "spellOrdinal" => Number.SpellOrdinal(c[1].GetInt64(), locale),
                    "currency" => number.Currency(D(1), c[2].GetString()!),
                    "parse" => Number.Parse(c[1].GetString()!, locale) is { } parsed ? JsonValue.Create(parsed) : JsonValue.Create(false),
                    var other => throw new InvalidOperationException(other),
                };
                answers[$"number#{locale}#{i++}"] = result;
            }
        }

        var dates = cases.GetProperty("dates");
        var now = DateTimeOffset.Parse(dates.GetProperty("now").GetString()!, CultureInfo.InvariantCulture);
        var dateOptions = new TranslatorOptions { TimeProvider = new FixedTime(now) };
        var dateTranslator = dateOptions.Build();
        foreach (var locale in new[] { "en", "pt" })
        {
            var lang = new Lang(dateTranslator, locale, dateOptions);
            i = 0;
            foreach (var value in dates.GetProperty("values").EnumerateArray())
            {
                var date = lang.Date(DateTimeOffset.Parse(value.GetString()!, CultureInfo.InvariantCulture));
                answers[$"diff#{locale}#{i}"] = date.DiffForHumans();
                answers[$"diffshort#{locale}#{i}"] = date.DiffForHumans(shortForm: true);
                answers[$"diff2#{locale}#{i}"] = date.DiffForHumans(parts: 2);
                answers[$"diffother#{locale}#{i}"] = date.DiffForHumans(now.AddDays(1));
                var j = 0;
                foreach (var format in dates.GetProperty("formats").EnumerateArray())
                    answers[$"fmt#{locale}#{i}#{j++}"] = date.TranslatedFormat(format.GetString()!);
                i++;
            }
        }

        i = 0;
        foreach (var c in cases.GetProperty("preferred").EnumerateArray())
            answers[$"preferred#{i++}"] = SetLocale.PreferredLanguage(c[0].GetString()!, [.. c[1].EnumerateArray().Select(static s => s.GetString()!)]);

        var translator = cases.GetProperty("translator");
        var lines = Translator(translator.GetProperty("lines"), includeFrameworkLines: false);
        i = 0;
        foreach (var c in translator.GetProperty("choices").EnumerateArray())
        {
            var replace = Pairs(c[2]);
            answers[$"choice#{i++}"] = c[1].TryGetInt64(out var whole)
                ? lines.Choice(c[0].GetString()!, whole, replace)
                : lines.Choice(c[0].GetString()!, c[1].GetDouble(), replace);
        }
        i = 0;
        foreach (var key in translator.GetProperty("gets").EnumerateArray())
        {
            var text = key.GetString()!;
            var line = lines.Get(text);
            // Laravel's get returns a group's lines as an array; LaraNet's Get returns the key and GetGroup the lines.
            answers[$"get#{i++}"] = line == text && lines.GetGroup(text) is { } group ? new JsonObject { ["group"] = group.Count } : line;
        }
        i = 0;
        foreach (var key in translator.GetProperty("has").EnumerateArray())
            answers[$"has#{i++}"] = lines.Has(key.GetString()!);

        var validation = cases.GetProperty("validation");
        var messages = new ValidationMessages(
            Translator(new JsonObject { ["validation"] = JsonNode.Parse(validation.GetProperty("lines").GetRawText()) }, includeFrameworkLines: false), "en");
        i = 0;
        foreach (var c in validation.GetProperty("cases").EnumerateArray())
        {
            var attribute = c[0].GetString()!;
            var rule = c[3].GetString()!;
            var replace = Pairs(c[5]);
            answers[$"validation#{i++}"] = c[4].ValueKind == JsonValueKind.Null
                ? messages.Get(rule, attribute, replace)
                : messages.Get(rule, attribute, Enum.Parse<ValidationAttributeType>(c[4].GetString()!, ignoreCase: true), replace);
        }

        return answers;
    }

    internal static Translator Translator(JsonElement groups, bool includeFrameworkLines)
        => Translator(JsonNode.Parse(groups.GetRawText())!.AsObject(), includeFrameworkLines);

    internal static Translator Translator(JsonObject groups, bool includeFrameworkLines)
    {
        var directory = Path.Combine(Path.GetTempPath(), "laranet-m14-conformance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, "en"));
        try
        {
            foreach (var (group, lines) in groups)
                File.WriteAllText(Path.Combine(directory, "en", group + ".json"), lines!.ToJsonString());
            var options = new TranslatorOptions { IncludeFrameworkLines = includeFrameworkLines };
            options.AddPath(directory);
            return options.Build();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    internal static (string Name, object? Value)[] Pairs(JsonElement pairs)
        => [.. pairs.EnumerateArray().Select(static p => (p[0].GetString()!, Value(p[1])))];

    private static object? Value(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => value.TryGetInt64(out var whole) ? whole : value.GetDouble(),
        _ => value.GetString(),
    };

    private static List<(Regex Pattern, string Reason)> Documented()
    {
        var document = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "documented-differences.json")))!.AsObject();
        return [.. document.Where(static p => p.Key != "_about").Select(static p => (new Regex("^(?:" + p.Key + ")$", RegexOptions.CultureInvariant), p.Value!.GetValue<string>()))];
    }

    // Strings ordinally, numbers by value, objects by their keys, arrays item by item.
    private static bool Same(JsonNode? laravel, JsonNode? laranet)
    {
        if (laravel is null || laranet is null)
            return laravel is null && laranet is null;
        switch (laravel)
        {
            // PHP's empty array is [] in JSON whether it stands for a list or a map ('attributes' => []).
            case JsonArray { Count: 0 } when laranet is JsonObject { Count: 0 }:
                return true;
            case JsonObject expected when laranet is JsonObject actual:
                return expected.Count == actual.Count && expected.All(p => actual.TryGetPropertyValue(p.Key, out var value) && Same(p.Value, value));
            case JsonArray expected when laranet is JsonArray actual:
                return expected.Count == actual.Count && expected.Select((item, k) => Same(item, actual[k])).All(static same => same);
            case JsonValue expected when laranet is JsonValue actual:
                var left = expected.GetValueKind();
                var right = actual.GetValueKind();
                if (left == JsonValueKind.Number && right == JsonValueKind.Number)
                    return expected.GetValue<double>() == actual.GetValue<double>();
                if (left != right)
                    return false;
                return left switch
                {
                    JsonValueKind.String => string.Equals(expected.GetValue<string>(), actual.GetValue<string>(), StringComparison.Ordinal),
                    _ => true,
                };
            default:
                return false;
        }
    }

    private static string ConformanceRoot([CallerFilePath] string path = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "..", "conformance", "m14-laravel"));

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

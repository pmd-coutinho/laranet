// M15: shared by LaraNet.Core and the source generator (linked into LaraNet.Generators, which targets
// netstandard2.0), so the build-time checks and the runtime read rule strings the same way. Keep it free of APIs
// newer than netstandard2.0.
#nullable enable
using System;
using System.Collections.Generic;
using System.Text;

namespace LaraNet.Core.Validation;

/// <summary>What the validator needs to know about a built-in rule (Laravel's <c>Validator</c> lists).</summary>
[Flags]
internal enum RuleFlags
{
    None = 0,

    /// <summary>Runs on a missing or empty value (<c>$implicitRules</c>).</summary>
    Implicit = 1,

    /// <summary>Its parameters name other fields, so <c>*</c> in them takes the attribute's keys (<c>$dependentRules</c>).</summary>
    Dependent = 2,

    /// <summary>A size rule (<c>$sizeRules</c>): its message depends on the value's type.</summary>
    Size = 4,

    /// <summary>Makes size rules compare numbers (<c>$numericRules</c>).</summary>
    Numeric = 8,

    /// <summary>Checks an uploaded file (<c>$fileRules</c>): a failed upload fails with <c>uploaded</c>.</summary>
    File = 16,

    /// <summary>An <c>exclude*</c> rule: a failure removes the attribute instead of reporting it.</summary>
    Exclude = 32,

    /// <summary>The whole parameter text is one parameter (<c>regex</c>, <c>not_regex</c>).</summary>
    RawParameter = 64,

    /// <summary>Every parameter is a number (<c>max:10</c>).</summary>
    NumericParameters = 128,

    /// <summary>Every parameter names another field (<c>required_with:a,b</c>).</summary>
    FieldParameters = 256,

    /// <summary>The first parameter names another field (<c>required_if:a,x</c>).</summary>
    FirstParameterIsField = 512,
}

/// <summary>A built-in rule: its Laravel names and parameter counts.</summary>
internal sealed class RuleInfo
{
    public RuleInfo(string studly, int minParameters, int maxParameters, RuleFlags flags)
    {
        Studly = studly;
        Snake = RuleSyntax.Snake(studly);
        MinParameters = minParameters;
        MaxParameters = maxParameters;
        Flags = flags;
    }

    /// <summary>The name Laravel dispatches on (<c>RequiredIf</c>).</summary>
    public string Studly { get; }

    /// <summary>The name in rule strings and message keys (<c>required_if</c>).</summary>
    public string Snake { get; }

    /// <summary>Laravel's <c>requireParameterCount</c>, or the count the rule needs to mean anything.</summary>
    public int MinParameters { get; }

    /// <summary>The most parameters the rule reads; -1 for any number.</summary>
    public int MaxParameters { get; }

    public RuleFlags Flags { get; }

    public bool Has(RuleFlags flag) => (Flags & flag) != 0;
}

/// <summary>Laravel 12's built-in string rules.</summary>
internal static class RuleCatalog
{
    private const RuleFlags I = RuleFlags.Implicit;
    private const RuleFlags D = RuleFlags.Dependent;
    private const RuleFlags S = RuleFlags.Size;
    private const RuleFlags N = RuleFlags.Numeric;
    private const RuleFlags F = RuleFlags.File;
    private const RuleFlags X = RuleFlags.Exclude;
    private const RuleFlags NP = RuleFlags.NumericParameters;
    private const RuleFlags FP = RuleFlags.FieldParameters;
    private const RuleFlags FF = RuleFlags.FirstParameterIsField;

    private static readonly Dictionary<string, RuleInfo> ByStudly = Build();

    /// <summary>Every built-in rule, by its Laravel (studly) name.</summary>
    public static IEnumerable<RuleInfo> All => ByStudly.Values;

    public static bool TryGet(string studly, out RuleInfo info)
    {
        if (ByStudly.TryGetValue(studly, out var found))
        {
            info = found;
            return true;
        }
        info = null!;
        return false;
    }

    /// <summary>The rule whose name differs only in case (<c>"Required"</c> for <c>"REQUIRED"</c>), for a diagnostic.</summary>
    public static RuleInfo? FindIgnoringCase(string studly)
    {
        foreach (var info in ByStudly.Values)
        {
            if (string.Equals(info.Studly, studly, StringComparison.OrdinalIgnoreCase))
                return info;
        }
        return null;
    }

    /// <summary>
    /// The nearest rule name for a diagnostic: one that differs only in case, or else the closest snake_case name at an
    /// edit distance of at most 2 (<c>requird</c> → <c>required</c>); null when none is that close.
    /// </summary>
    public static RuleInfo? FindNearest(string studly)
    {
        if (FindIgnoringCase(studly) is { } sameLetters)
            return sameLetters;
        var snake = RuleSyntax.Snake(studly).ToLowerInvariant();
        RuleInfo? best = null;
        var bestDistance = 3;
        foreach (var info in ByStudly.Values)
        {
            var distance = EditDistance(snake, info.Snake, bestDistance);
            if (distance < bestDistance || (distance == bestDistance && best is not null && string.CompareOrdinal(info.Snake, best.Snake) < 0))
            {
                best = info;
                bestDistance = distance;
            }
        }
        return bestDistance <= 2 ? best : null;
    }

    // Levenshtein distance, or a value of at least `limit` once it cannot be below it.
    private static int EditDistance(string a, string b, int limit)
    {
        if (Math.Abs(a.Length - b.Length) >= limit)
            return limit;
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
            previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            var rowMin = current[0];
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + cost);
                rowMin = Math.Min(rowMin, current[j]);
            }
            if (rowMin >= limit)
                return limit;
            var swap = previous;
            previous = current;
            current = swap;
        }
        return previous[b.Length];
    }

    private static Dictionary<string, RuleInfo> Build()
    {
        var rules = new Dictionary<string, RuleInfo>(StringComparer.Ordinal);
        void Add(string studly, int min, int max, RuleFlags flags = RuleFlags.None) => rules[studly] = new RuleInfo(studly, min, max, flags);

        Add("Accepted", 0, 0, I);
        Add("AcceptedIf", 2, -1, I | D | FF);
        Add("ActiveUrl", 0, 0);
        Add("After", 1, 1, D);
        Add("AfterOrEqual", 1, 1, D);
        Add("Alpha", 0, 1);
        Add("AlphaDash", 0, 1);
        Add("AlphaNum", 0, 1);
        Add("Array", 0, -1);
        Add("Ascii", 0, 0);
        Add("Bail", 0, 0);
        Add("Before", 1, 1, D);
        Add("BeforeOrEqual", 1, 1, D);
        Add("Between", 2, 2, S | F | NP);
        Add("Boolean", 0, 1);
        Add("Confirmed", 0, 1, D | FP);
        Add("Contains", 1, -1);
        Add("CurrentPassword", 0, 1);
        Add("Date", 0, 0);
        Add("DateEquals", 1, 1);
        Add("DateFormat", 1, -1);
        Add("Decimal", 1, 2, NP);
        Add("Declined", 0, 0, I);
        Add("DeclinedIf", 2, -1, I | D | FF);
        Add("Different", 1, -1, D | FP);
        Add("Digits", 1, 1, NP);
        Add("DigitsBetween", 2, 2, NP);
        Add("Dimensions", 1, -1, F);
        Add("Distinct", 0, 2);
        Add("DoesntContain", 1, -1);
        Add("DoesntEndWith", 1, -1);
        Add("DoesntStartWith", 1, -1);
        Add("Email", 0, -1);
        Add("Encoding", 1, 1, F);
        Add("EndsWith", 1, -1);
        Add("Exclude", 0, 0, X);
        Add("ExcludeIf", 2, -1, X | D | FF);
        Add("ExcludeUnless", 2, -1, X | D | FF);
        Add("ExcludeWith", 1, 1, X | D | FP);
        Add("ExcludeWithout", 1, -1, X | D | FP);
        Add("Exists", 1, -1);
        Add("Extensions", 1, -1, F);
        Add("File", 0, 0, F);
        Add("Filled", 0, 0, I);
        Add("Gt", 1, 1, S | D);
        Add("Gte", 1, 1, S | D);
        Add("HexColor", 0, 0);
        Add("Image", 0, 1, F);
        Add("In", 1, -1);
        Add("InArray", 1, 1);
        Add("InArrayKeys", 1, -1);
        Add("Integer", 0, 1, N);
        Add("Ip", 0, 0);
        Add("Ipv4", 0, 0);
        Add("Ipv6", 0, 0);
        Add("Json", 0, 0);
        Add("List", 0, 0);
        Add("Lowercase", 0, 0);
        Add("Lt", 1, 1, S | D);
        Add("Lte", 1, 1, S | D);
        Add("MacAddress", 0, 0);
        Add("Max", 1, 1, S | F | NP);
        Add("MaxDigits", 1, 1, NP);
        Add("Mimes", 1, -1, F);
        Add("Mimetypes", 1, -1, F);
        Add("Min", 1, 1, S | F | NP);
        Add("MinDigits", 1, 1, NP);
        Add("Missing", 0, 0, I);
        Add("MissingIf", 2, -1, I | D | FF);
        Add("MissingUnless", 2, -1, I | D | FF);
        Add("MissingWith", 1, -1, I | D | FP);
        Add("MissingWithAll", 1, -1, I | D | FP);
        Add("MultipleOf", 1, 1, NP);
        Add("NotIn", 1, -1);
        Add("NotRegex", 1, 1, RuleFlags.RawParameter);
        Add("Nullable", 0, 0);
        Add("Numeric", 0, 1, N);
        Add("Present", 0, 0, I);
        Add("PresentIf", 2, -1, I | D | FF);
        Add("PresentUnless", 2, -1, I | D | FF);
        Add("PresentWith", 1, -1, I | D | FP);
        Add("PresentWithAll", 1, -1, I | D | FP);
        Add("Prohibited", 0, 0, D);
        Add("ProhibitedIf", 2, -1, D | FF);
        Add("ProhibitedIfAccepted", 1, -1, D | FP);
        Add("ProhibitedIfDeclined", 1, -1, D | FP);
        Add("ProhibitedUnless", 2, -1, D | FF);
        Add("Prohibits", 1, -1, D | FP);
        Add("Regex", 1, 1, RuleFlags.RawParameter);
        Add("Required", 0, 0, I);
        Add("RequiredArrayKeys", 1, -1);
        Add("RequiredIf", 2, -1, I | D | FF);
        Add("RequiredIfAccepted", 1, -1, I | D | FP);
        Add("RequiredIfDeclined", 1, -1, I | D | FP);
        Add("RequiredUnless", 2, -1, I | D | FF);
        Add("RequiredWith", 1, -1, I | D | FP);
        Add("RequiredWithAll", 1, -1, I | D | FP);
        Add("RequiredWithout", 1, -1, I | D | FP);
        Add("RequiredWithoutAll", 1, -1, I | D | FP);
        Add("Same", 1, 1, D | FP);
        Add("Size", 1, 1, S | F | NP);
        Add("Sometimes", 0, 0);
        Add("StartsWith", 1, -1);
        Add("String", 0, 0);
        Add("Timezone", 0, 2);
        Add("Ulid", 0, 0);
        Add("Unique", 1, -1, D);
        Add("Uppercase", 0, 0);
        Add("Url", 0, -1);
        Add("Uuid", 0, 1);
        return rules;
    }
}

/// <summary>Reads rule strings as Laravel's <c>ValidationRuleParser</c> does.</summary>
internal static class RuleSyntax
{
    /// <summary>
    /// <c>explode('|', $rules)</c>. A <c>regex</c> containing <c>|</c> must be given in a list, as in Laravel.
    /// </summary>
    public static string[] SplitPipes(string rules) => rules.Split('|');

    /// <summary>
    /// <c>ValidationRuleParser::parseStringRule</c>: the name (studly, <c>Int</c> and <c>Bool</c> normalized) and the
    /// parameters, read with <c>str_getcsv</c> except for <c>regex</c> and <c>not_regex</c>.
    /// </summary>
    public static string Parse(string rule, out string[] parameters)
    {
        parameters = Array.Empty<string>();
        var name = rule;
        var colon = rule.IndexOf(':');
        if (colon >= 0)
        {
            name = rule.Substring(0, colon);
            var parameter = rule.Substring(colon + 1);
            var lower = name.ToLowerInvariant();
            parameters = lower is "regex" or "not_regex" or "notregex" ? new[] { parameter } : StrGetCsv(parameter);
        }
        return Normalize(Studly(PhpTrim(name)));
    }

    /// <summary><c>ValidationRuleParser::parseArrayRule</c>: <c>['max', 10]</c>.</summary>
    public static string NormalizeName(string name) => Normalize(Studly(PhpTrim(name)));

    private static string Normalize(string studly) => studly switch
    {
        "Int" => "Integer",
        "Bool" => "Boolean",
        _ => studly,
    };

    /// <summary>
    /// PHP's <c>str_getcsv($text, ',', '"', '\\')</c>: comma-separated fields, a field may be enclosed in double quotes
    /// (<c>""</c> is one quote); text after the closing quote is kept. An empty text is one empty field.
    /// </summary>
    public static string[] StrGetCsv(string text)
    {
        var fields = new List<string>();
        var i = 0;
        var builder = new StringBuilder();
        while (true)
        {
            builder.Length = 0;
            // Leading whitespace before an enclosure is dropped, as PHP's fgetcsv does.
            var start = i;
            while (i < text.Length && (text[i] == ' ' || text[i] == '\t'))
                i++;
            if (i < text.Length && text[i] == '"')
            {
                i++;
                while (i < text.Length)
                {
                    var c = text[i];
                    if (c == '\\' && i + 1 < text.Length && text[i + 1] == '"')
                    {
                        // The escape character keeps the quote and itself, as PHP does.
                        builder.Append(c).Append('"');
                        i += 2;
                        continue;
                    }
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"')
                        {
                            builder.Append('"');
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    builder.Append(c);
                    i++;
                }
                while (i < text.Length && text[i] != ',')
                    builder.Append(text[i++]);
            }
            else
            {
                i = start;
                while (i < text.Length && text[i] != ',')
                    builder.Append(text[i++]);
            }
            fields.Add(builder.ToString());
            if (i >= text.Length)
                break;
            i++; // the comma
        }
        return fields.ToArray();
    }

    /// <summary><c>Str::studly</c>: words split on <c>-</c>, <c>_</c> and spaces, each with its first letter upper-cased.</summary>
    public static string Studly(string value)
    {
        var builder = new StringBuilder(value.Length);
        var upperNext = true;
        foreach (var c in value)
        {
            if (c is '-' or '_' or ' ')
            {
                upperNext = true;
                continue;
            }
            builder.Append(upperNext ? char.ToUpperInvariant(c) : c);
            upperNext = false;
        }
        return builder.ToString();
    }

    /// <summary>
    /// <c>Str::snake</c>: a value that is not all lower-case loses its whitespace (after <c>ucwords</c>), gets the
    /// delimiter before each upper-case letter, and is lower-cased.
    /// </summary>
    public static string Snake(string value, char delimiter = '_')
    {
        var allLower = value.Length > 0;
        foreach (var c in value)
        {
            if (c < 'a' || c > 'z')
            {
                allLower = false;
                break;
            }
        }
        if (allLower)
            return value;

        // ucwords, then remove whitespace.
        var words = new StringBuilder(value.Length);
        var startOfWord = true;
        foreach (var c in value)
        {
            if (c is ' ' or '\t' or '\r' or '\n' or '\f' or '\v')
            {
                startOfWord = true;
                continue;
            }
            words.Append(startOfWord ? char.ToUpperInvariant(c) : c);
            startOfWord = false;
        }
        var text = words.ToString();
        var builder = new StringBuilder(text.Length + 4);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            builder.Append(char.ToLowerInvariant(c));
            if (i + 1 < text.Length && text[i + 1] >= 'A' && text[i + 1] <= 'Z')
                builder.Append(delimiter);
        }
        return builder.ToString();
    }

    /// <summary>PHP's <c>trim</c>: spaces, tabs, newlines, carriage returns, NUL and vertical tabs.</summary>
    public static string PhpTrim(string value)
    {
        var start = 0;
        var end = value.Length;
        while (start < end && IsPhpTrimChar(value[start]))
            start++;
        while (end > start && IsPhpTrimChar(value[end - 1]))
            end--;
        return start == 0 && end == value.Length ? value : value.Substring(start, end - start);
    }

    public static bool IsPhpTrimChar(char c) => c is ' ' or '\t' or '\n' or '\r' or '\0' or '\x0B';
}

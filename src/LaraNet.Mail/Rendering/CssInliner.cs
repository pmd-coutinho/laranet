// Ported from CssToInlineStyles (tijsverkoyen/css-to-inline-styles), BSD 3-Clause License,
// Copyright (c) Tijs Verkoyen. All rights reserved.
// See THIRD-PARTY-NOTICES.md.
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace LaraNet.Mail.Rendering;

/// <summary>
/// A port of <c>tijsverkoyen/css-to-inline-styles</c> 2.x, which Laravel's Markdown mail runs on every HTML part: the
/// rules of the <c>&lt;style&gt;</c> tags and of the theme are matched against the document and written into each
/// element's <c>style</c> attribute, then the document is written back out the way PHP's DOM writes it.
/// </summary>
internal static partial class CssInliner
{
    private const int MaxCachedStylesheets = 64;
    private static readonly ConcurrentDictionary<string, CompiledStylesheet> StylesheetCache = new(StringComparer.Ordinal);
    private static readonly CompiledStylesheet EmptyStylesheet = new([], []);

    public static string Convert(string html, string? css)
    {
        var document = LibxmlHtmlParser.Parse(html);
        var styleCss = html.Contains("<style", StringComparison.OrdinalIgnoreCase) ? GetCssFromStyleTags(html) : string.Empty;
        var styleSheet = styleCss.Length == 0 ? EmptyStylesheet : GetOrCompileStylesheet(styleCss);
        var themeSheet = string.IsNullOrEmpty(css) ? EmptyStylesheet : GetOrCompileStylesheet(css);

        CompiledCssRule[] sorted;
        if (styleSheet.Rules.Length == 0)
        {
            sorted = themeSheet.Sorted;
        }
        else if (themeSheet.Rules.Length == 0)
        {
            sorted = styleSheet.Sorted;
        }
        else
        {
            sorted = MergeAndSort(styleSheet.Rules, themeSheet.Rules);
        }

        Inline(document, sorted);
        return LibxmlHtmlWriter.WriteDocument(document);
    }

    private static CompiledStylesheet GetOrCompileStylesheet(string css)
    {
        if (StylesheetCache.TryGetValue(css, out var cached))
            return cached;
        var parsed = GetRules(css, []);
        var compiled = new List<CompiledCssRule>(parsed.Count);
        foreach (var rule in parsed)
        {
            CssSelector? selector;
            try
            {
                selector = CssSelector.Parse(rule.Selector);
            }
            catch (CssSelectorException)
            {
                selector = null;
            }
            if (selector is not null)
                compiled.Add(new CompiledCssRule(selector, rule.Properties.ToArray(), rule.Specificity, rule.Order));
        }
        var rulesArray = compiled.ToArray();
        var sortedArray = SortCompiled(rulesArray);
        var sheet = new CompiledStylesheet(rulesArray, sortedArray);
        // Keyed by the CSS text: the theme and each mailable's <style> blocks, which the application's templates fix.
        // A full cache starts over rather than stop caching, so it stays bounded either way.
        if (StylesheetCache.Count >= MaxCachedStylesheets)
            StylesheetCache.Clear();
        StylesheetCache.TryAdd(css, sheet);
        return sheet;
    }

    private static CompiledCssRule[] MergeAndSort(CompiledCssRule[] first, CompiledCssRule[] second)
    {
        var combined = new CompiledCssRule[first.Length + second.Length];
        Array.Copy(first, 0, combined, 0, first.Length);
        Array.Copy(second, 0, combined, first.Length, second.Length);
        return SortCompiled(combined);
    }

    private static CompiledCssRule[] SortCompiled(CompiledCssRule[] rules)
    {
        if (rules.Length <= 1)
            return rules;
        // usort is stable since PHP 8: equal rules keep their original order.
        var indexed = new (CompiledCssRule Rule, int Index)[rules.Length];
        for (var i = 0; i < rules.Length; i++)
            indexed[i] = (rules[i], i);
        Array.Sort(indexed, static (a, b) =>
        {
            var spec = a.Rule.Specificity.CompareTo(b.Rule.Specificity);
            if (spec != 0)
                return spec;
            var ord = a.Rule.Order - b.Rule.Order;
            return ord != 0 ? ord : a.Index - b.Index;
        });
        var sorted = new CompiledCssRule[rules.Length];
        for (var i = 0; i < rules.Length; i++)
            sorted[i] = indexed[i].Rule;
        return sorted;
    }

    private sealed class CompiledStylesheet(CompiledCssRule[] rules, CompiledCssRule[] sorted)
    {
        public readonly CompiledCssRule[] Rules = rules;
        public readonly CompiledCssRule[] Sorted = sorted;
    }

    private sealed class CompiledCssRule(CssSelector selector, CssProperty[] properties, Specificity specificity, int order)
    {
        public readonly CssSelector Selector = selector;
        public readonly CssProperty[] Properties = properties;
        public readonly Specificity Specificity = specificity;
        public readonly int Order = order;
    }

    // ------------------------------------------------------------------------------------------- Css\Processor

    internal static string GetCssFromStyleTags(string html)
    {
        var noComments = HtmlComment().Replace(html, string.Empty);
        var css = new StringBuilder();
        foreach (Match match in StyleTag().Matches(noComments))
            css.Append(match.Groups[1].Value.Trim(LibxmlHtmlWriter.PhpTrim)).Append('\n');
        return css.ToString();
    }

    internal static List<CssRule> GetRules(string css, List<CssRule> existing)
    {
        css = Charset().Replace(css, string.Empty);
        css = MediaQuery().Replace(css, string.Empty);
        css = css.Replace("\r", string.Empty).Replace("\n", string.Empty).Replace('\t', ' ').Replace('"', '\'');
        css = CssComment().Replace(css, string.Empty);
        css = Whitespace2().Replace(css, " ");
        css = css.Trim(LibxmlHtmlWriter.PhpTrim);

        var rules = Cleanup(css).TrimEnd('}').Split('}');
        var result = new List<CssRule>(existing);
        var order = 1;
        foreach (var rule in rules)
        {
            result.AddRange(ConvertToRules(rule, order));
            order++;
        }
        return result;
    }

    /// <summary>The <c>cleanup</c> of the rule and property processors, without their final <c>rtrim</c>.</summary>
    private static string Cleanup(string value)
    {
        value = value.Replace("\r", string.Empty).Replace("\n", string.Empty).Replace('\t', ' ').Replace('"', '\'');
        value = CssComment().Replace(value, string.Empty);
        value = Whitespace2().Replace(value, " ");
        return value.Trim(LibxmlHtmlWriter.PhpTrim);
    }

    private static IEnumerable<CssRule> ConvertToRules(string rule, int order)
    {
        rule = Cleanup(rule).TrimEnd('}');
        var chunks = rule.Split('{');
        if (chunks.Length < 2)
            yield break;
        var properties = SplitIntoSeparateProperties(chunks[1]);
        foreach (var raw in chunks[0].Trim(LibxmlHtmlWriter.PhpTrim).Split(','))
        {
            var selector = raw.Trim(LibxmlHtmlWriter.PhpTrim);
            var specificity = CalculateSpecificity(selector);
            yield return new CssRule(selector, ConvertToProperties(properties, specificity), specificity, order);
        }
    }

    internal static List<string> SplitIntoSeparateProperties(string value)
    {
        value = Cleanup(value).TrimEnd(';');
        var properties = value.Split(';').ToList();
        var remove = new List<int>();
        for (var i = 0; i < properties.Count; i++)
        {
            properties[i] = properties[i].Trim(LibxmlHtmlWriter.PhpTrim);
            if (i + 1 < properties.Count && properties[i + 1].Trim(LibxmlHtmlWriter.PhpTrim).StartsWith("base64,", StringComparison.Ordinal))
            {
                properties[i] += ";" + properties[i + 1].Trim(LibxmlHtmlWriter.PhpTrim);
                remove.Add(i + 1);
            }
        }
        for (var i = remove.Count - 1; i >= 0; i--)
            properties.RemoveAt(remove[i]);
        return properties;
    }

    internal static List<CssProperty> ConvertToProperties(IEnumerable<string> properties, Specificity specificity)
    {
        var result = new List<CssProperty>();
        foreach (var property in properties)
        {
            var colon = property.IndexOf(':');
            if (colon < 0)
                continue;
            var name = property[..colon].Trim(LibxmlHtmlWriter.PhpTrim);
            var value = property[(colon + 1)..].Trim(LibxmlHtmlWriter.PhpTrim);
            if (value.Length == 0)
                continue;
            result.Add(new CssProperty(name, value, specificity));
        }
        return result;
    }

    internal static Specificity CalculateSpecificity(string selector)
        => new(IdCount().Count(selector), ClassCount().Count(selector), ElementCount().Count(selector));

    // ------------------------------------------------------------------------------------------- inlining

    private static void Inline(LxNode document, CompiledCssRule[] sorted)
    {
        if (sorted.Length == 0)
            return;

        var storage = new Dictionary<LxNode, List<CssProperty>>(ReferenceEqualityComparer.Instance);
        var insertion = new List<LxNode>();
        var all = document.Descendants().ToList();
        for (var r = 0; r < sorted.Length; r++)
        {
            var rule = sorted[r];
            var selector = rule.Selector;
            var properties = rule.Properties;
            for (var e = 0; e < all.Count; e++)
            {
                var element = all[e];
                if (!selector.Matches(element))
                    continue;
                if (!storage.TryGetValue(element, out var existing))
                {
                    existing = new List<CssProperty>(properties.Length);
                    storage[element] = existing;
                    insertion.Add(element);
                }
                CalculateInPlace(properties, existing);
            }
        }
        var sb = new StringBuilder(256);
        for (var i = 0; i < insertion.Count; i++)
        {
            var element = insertion[i];
            InlineOnElement(element, storage[element], sb);
        }
    }

    /// <summary>calculatePropertiesToBeApplied: an ordered map by property name, updated in place.</summary>
    private static void CalculateInPlace(CssProperty[] properties, List<CssProperty> result)
    {
        for (var i = 0; i < properties.Length; i++)
        {
            var property = properties[i];
            var index = -1;
            for (var j = 0; j < result.Count; j++)
            {
                if (result[j].Name == property.Name)
                {
                    index = j;
                    break;
                }
            }
            if (index < 0)
            {
                result.Add(property);
                continue;
            }
            var existing = result[index];
            if (existing.IsImportant && !property.IsImportant)
                continue;
            var overrule = !existing.IsImportant && property.IsImportant;
            if (!overrule)
                overrule = existing.Specificity.CompareTo(property.Specificity) <= 0;
            if (overrule)
            {
                result.RemoveAt(index);
                result.Add(property);
            }
        }
    }

    private static void InlineOnElement(LxNode element, List<CssProperty> properties, StringBuilder sb)
    {
        if (properties.Count == 0)
            return;
        var existingStyle = element.GetAttribute("style");
        sb.Clear();
        if (string.IsNullOrEmpty(existingStyle))
        {
            for (var i = 0; i < properties.Count; i++)
            {
                if (i > 0)
                    sb.Append(' ');
                sb.Append(properties[i].Formatted);
            }
            element.SetAttribute("style", sb.ToString());
            return;
        }

        var inline = new List<CssProperty>();
        foreach (var property in ConvertToProperties(SplitIntoSeparateProperties(existingStyle), default))
        {
            var index = -1;
            for (var j = 0; j < inline.Count; j++)
            {
                if (inline[j].Name == property.Name)
                {
                    index = j;
                    break;
                }
            }
            if (index >= 0)
                inline[index] = property;
            else
                inline.Add(property);
        }

        var written = 0;
        for (var i = 0; i < properties.Count; i++)
        {
            var property = properties[i];
            var overridden = false;
            for (var j = 0; j < inline.Count; j++)
            {
                if (inline[j].Name == property.Name)
                {
                    overridden = true;
                    break;
                }
            }
            if (!overridden)
            {
                if (written++ > 0)
                    sb.Append(' ');
                sb.Append(property.Formatted);
            }
        }
        for (var j = 0; j < inline.Count; j++)
        {
            if (written++ > 0)
                sb.Append(' ');
            sb.Append(inline[j].Formatted);
        }
        element.SetAttribute("style", sb.ToString());
    }

    // ------------------------------------------------------------------------------------------- regexes

    [GeneratedRegex("<!--.*?-->", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlComment();

    [GeneratedRegex(@"<style(?:\s.*?)??>(.*?)</style>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StyleTag();

    [GeneratedRegex("@charset \"(?>[^\"]+)\";", RegexOptions.CultureInvariant)]
    private static partial Regex Charset();

    [GeneratedRegex(@"@media (?>[^{]*)\{(?>(?:(?>[^{}]+)|\{(?>[^{}]*)\})*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex MediaQuery();

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.CultureInvariant)]
    private static partial Regex CssComment();

    [GeneratedRegex(@"[ \t\n\v\f\r][ \t\n\v\f\r]+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace2();

    [GeneratedRegex(@"\#", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IdCount();

    [GeneratedRegex(@"(\.[A-Za-z0-9_]+)|\[([A-Za-z0-9_]+)|(\:(link|visited|active|hover|focus|lang|target|enabled|disabled|checked|indeterminate|root|nth-child|nth-last-child|nth-of-type|nth-last-of-type|first-child|last-child|first-of-type|last-of-type|only-child|only-of-type|empty|contains))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClassCount();

    [GeneratedRegex(@"((^|[ \t\n\v\f\r\+\>\~]+)[A-Za-z0-9_]+|\:{1,2}(after|before|first-letter|first-line|selection))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ElementCount();
}

internal readonly record struct Specificity(int A, int B, int C)
{
    public int CompareTo(Specificity other)
    {
        if (A != other.A)
            return A > other.A ? 1 : -1;
        if (B != other.B)
            return B > other.B ? 1 : -1;
        if (C != other.C)
            return C > other.C ? 1 : -1;
        return 0;
    }
}

internal sealed record CssProperty(string Name, string Value, Specificity Specificity)
{
    public bool IsImportant { get; } = Value.Contains("!important", StringComparison.OrdinalIgnoreCase);

    public string Formatted { get; } = Name + ": " + Value + ";";
}

internal sealed record CssRule(string Selector, List<CssProperty> Properties, Specificity Specificity, int Order);

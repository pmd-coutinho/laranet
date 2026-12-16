// Ported from CssToInlineStyles (tijsverkoyen/css-to-inline-styles), BSD 3-Clause License,
// Copyright (c) Tijs Verkoyen. All rights reserved.
// See THIRD-PARTY-NOTICES.md.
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
    public static string Convert(string html, string? css)
    {
        var document = LibxmlHtmlParser.Parse(html);
        var rules = GetRules(GetCssFromStyleTags(html), []);
        if (css is not null)
            rules = GetRules(css, rules);
        Inline(document, rules);
        return LibxmlHtmlWriter.WriteDocument(document);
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

    private static void Inline(LxNode document, List<CssRule> rules)
    {
        if (rules.Count == 0)
            return;
        // usort is stable since PHP 8: equal rules keep their order.
        var sorted = rules
            .Select((rule, index) => (rule, index))
            .OrderBy(x => x.rule, Comparer<CssRule>.Create(static (a, b) =>
            {
                var value = a.Specificity.CompareTo(b.Specificity);
                return value != 0 ? value : a.Order - b.Order;
            }))
            .ThenBy(x => x.index)
            .Select(x => x.rule)
            .ToList();

        var storage = new Dictionary<LxNode, List<CssProperty>>(ReferenceEqualityComparer.Instance);
        var insertion = new List<LxNode>();
        List<LxNode>? all = null;
        foreach (var rule in sorted)
        {
            CssSelector selector;
            try
            {
                selector = CssSelector.Parse(rule.Selector);
            }
            catch (CssSelectorException)
            {
                continue;
            }
            all ??= document.Descendants().ToList();
            foreach (var element in all)
            {
                if (!selector.Matches(element))
                    continue;
                if (!storage.TryGetValue(element, out var existing))
                {
                    existing = [];
                    insertion.Add(element);
                }
                storage[element] = Calculate(rule.Properties, existing);
            }
        }
        foreach (var element in insertion)
            InlineOnElement(element, storage[element]);
    }

    /// <summary>calculatePropertiesToBeApplied: an ordered map by property name.</summary>
    private static List<CssProperty> Calculate(List<CssProperty> properties, List<CssProperty> css)
    {
        if (properties.Count == 0)
            return css;
        var result = new List<CssProperty>(css);
        foreach (var property in properties)
        {
            var index = result.FindIndex(p => p.Name == property.Name);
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
        return result;
    }

    private static void InlineOnElement(LxNode element, List<CssProperty> properties)
    {
        if (properties.Count == 0)
            return;
        var inline = new List<CssProperty>();
        foreach (var property in ConvertToProperties(SplitIntoSeparateProperties(element.GetAttribute("style") ?? string.Empty), default))
        {
            var index = inline.FindIndex(p => p.Name == property.Name);
            if (index >= 0)
                inline[index] = property;
            else
                inline.Add(property);
        }
        var merged = new List<CssProperty>();
        foreach (var property in properties)
        {
            if (inline.All(p => p.Name != property.Name))
                merged.Add(property);
        }
        merged.AddRange(inline);
        element.SetAttribute("style", string.Join(" ", merged.Select(static p => p.Name + ": " + p.Value + ";")));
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
    public bool IsImportant => Value.Contains("!important", StringComparison.OrdinalIgnoreCase);
}

internal sealed record CssRule(string Selector, List<CssProperty> Properties, Specificity Specificity, int Order);

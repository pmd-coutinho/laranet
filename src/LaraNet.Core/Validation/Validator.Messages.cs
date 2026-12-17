// Ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: Illuminate\Validation\Concerns\FormatsMessages and ReplacesAttributes.
// See THIRD-PARTY-NOTICES.md.
using LaraNet.Core.Validation.Internal;

namespace LaraNet.Core.Validation;

// Laravel's FormatsMessages and ReplacesAttributes. Line lookups go through M14's ValidationMessages.
public sealed partial class Validator
{
    // Str::snake of a rule name: a built-in rule's is computed once in the catalog (P4).
    private static string SnakeRule(string rule) => RuleCatalog.TryGet(rule, out var info) ? info.Snake : RuleSyntax.Snake(rule);

    private static bool IsSizeRule(string rule) => rule is "Size" or "Between" or "Min" or "Max" or "Gt" or "Lt" or "Gte" or "Lte";

    // FormatsMessages::getMessage.
    private string GetMessage(string attribute, string rule)
    {
        attribute = ReplacePlaceholderInString(attribute);
        if (GetInlineMessage(attribute, rule) is { } inline)
            return inline;

        var lowerRule = SnakeRule(rule);
        var sizeRule = IsSizeRule(rule);
        if (Messages.CustomLine(attribute, lowerRule, sizeRule ? GetAttributeType(attribute) : null) is { } custom)
            return custom;
        if (sizeRule)
            return Messages.RawLine("validation." + lowerRule + "." + GetAttributeType(attribute)) ?? "validation." + lowerRule + "." + GetAttributeType(attribute);
        var key = "validation." + lowerRule;
        if (Messages.RawLine(key) is { } line)
            return line;
        if (ExtensionMessages.TryGetValue(lowerRule, out var extensionMessage))
            return extensionMessage;
        return (_rare?.FallbackMessages is { Count: > 0 } fallback ? GetFromLocalArray(attribute, lowerRule, fallback) : null) ?? key;
    }

    private string? GetInlineMessage(string attribute, string rule)
    {
        var lowerRule = SnakeRule(rule);
        if (IsSizeRule(rule))
        {
            // A nested ['max' => ['string' => '...']] entry, written flat: "max.string" or "title.max.string".
            var type = GetAttributeType(attribute);
            if (GetFromLocalArray(attribute, lowerRule + "." + type) is { } typed)
                return typed;
        }
        return GetFromLocalArray(attribute, lowerRule);
    }

    // FormatsMessages::getFromLocalArray: "attribute.rule", "rule", "attribute", then "attribute.shortRule".
    private string? GetFromLocalArray(string attribute, string lowerRule, IReadOnlyDictionary<string, string>? source = null)
    {
        source ??= EffectiveCustomMessages;
        if (source is null || source.Count == 0)
            return null;
        var hasWildcards = HasWildcardKey(source);
        var attrRule = attribute + "." + lowerRule;
        if (!hasWildcards)
        {
            if (source.TryGetValue(attrRule, out var m1)) return m1;
            if (source.TryGetValue(lowerRule, out var m2)) return m2;
            if (source.TryGetValue(attribute, out var m3)) return m3;
            if (GetAttributeType(attribute) != "file")
            {
                var shortKey = ShortRuleKey(attribute, lowerRule);
                if (shortKey != attrRule && source.TryGetValue(shortKey, out var m4))
                    return m4;
            }
            return null;
        }
        var keys = new List<string>(4) { attrRule, lowerRule, attribute };
        if (GetAttributeType(attribute) != "file")
        {
            var shortRule = ShortRuleKey(attribute, lowerRule);
            if (!keys.Contains(shortRule))
                keys.Add(shortRule);
        }
        foreach (var key in keys)
        {
            foreach (var (sourceKey, message) in source)
            {
                if (sourceKey.Contains('*'))
                {
                    if (WildcardKey.Matches(sourceKey, key, emptySegment: true))
                        return message;
                    continue;
                }
                if (sourceKey == key)
                    return message;
            }
        }
        return null;
    }

    private static bool HasWildcardKey(IReadOnlyDictionary<string, string> source)
    {
        // A Dictionary's own key enumerator is a struct: no boxed enumerator per message (P4).
        if (source is Dictionary<string, string> dictionary)
        {
            foreach (var key in dictionary.Keys)
            {
                if (key.Contains('*'))
                    return true;
            }
            return false;
        }
        foreach (var key in source.Keys)
        {
            if (key.Contains('*'))
                return true;
        }
        return false;
    }

    private static string ShortRuleKey(string attribute, string lowerRule)
    {
        var basename = lowerRule;
        var cut = Math.Max(basename.LastIndexOf('\\'), Math.Max(basename.LastIndexOf('.'), basename.LastIndexOf('+')));
        if (cut >= 0 && char.IsUpper(basename[cut + 1 < basename.Length ? cut + 1 : cut]))
            basename = basename[(cut + 1)..];
        return attribute + "." + RuleSyntax.Snake(basename);
    }

    // FormatsMessages::getAttributeType.
    private string GetAttributeType(string attribute)
    {
        if (HasNumericRule(attribute))
            return "numeric";
        if (HasRule(attribute, "Array", "List"))
            return "array";
        return GetValue(attribute) is ValidationFile ? "file" : "string";
    }

    private static readonly string[] ReplacementTokens = ["\0laranet0\0", "\0laranet1\0", "\0laranet2\0", "\0laranet3\0"];

    private static void SetReplacement(KeyValuePair<string, string>[] tokens, KeyValuePair<string, string>[] restore, int index, string placeholder, string value)
    {
        tokens[index] = new(placeholder, ReplacementTokens[index]);
        restore[index] = new(ReplacementTokens[index], value);
    }

    // True when the message has ':' followed by an ASCII letter, which every placeholder starts with.
    private static bool HasPlaceholder(string message)
    {
        for (var i = message.IndexOf(':'); i >= 0 && i < message.Length - 1; i = message.IndexOf(':', i + 1))
        {
            if (char.IsAsciiLetter(message[i + 1]))
                return true;
        }
        return false;
    }

    // FormatsMessages::makeReplacements.
    private string MakeReplacements(string message, string attribute, string rule, string[] parameters)
    {
        // Every replacement below starts with ':' and a letter (:attribute, :min, :first-index...), except dimensions,
        // whose keys come from the rule. A message without one (a custom message such as "must be one of: low, high")
        // is returned as is, without the work (P4).
        if (!HasPlaceholder(message) && rule != "Dimensions")
        {
            if (Extensions.TryGetValue(rule, out var ext) && ext.Replacer is { } extReplacer)
                return extReplacer(message, attribute, RuleSyntax.Snake(rule), parameters, this);
            return message;
        }
        var displayable = ReplaceOrdinalPositionPlaceholder(ReplacePositionPlaceholder(ReplaceIndexPlaceholder(GetDisplayableAttribute(attribute), attribute), attribute), attribute);
        var hasInput = message.Contains(":input", StringComparison.Ordinal);

        // Protect the attribute and input from the rule's own replacements with tokens, as Laravel does.
        var tokens = new KeyValuePair<string, string>[hasInput ? 4 : 3];
        var restore = new KeyValuePair<string, string>[tokens.Length];
        SetReplacement(tokens, restore, 0, ":attribute", displayable);
        SetReplacement(tokens, restore, 1, ":ATTRIBUTE", Php.Upper(displayable));
        SetReplacement(tokens, restore, 2, ":Attribute", Php.Ucfirst(displayable));
        if (hasInput)
            SetReplacement(tokens, restore, 3, ":input", ReplaceInputPlaceholder(":input", attribute));
        message = Php.Strtr(message, tokens);
        message = ReplaceIndexPlaceholder(message, attribute);
        message = ReplacePositionPlaceholder(message, attribute);
        message = ReplaceOrdinalPositionPlaceholder(message, attribute);

        if (Extensions.TryGetValue(rule, out var extension) && extension.Replacer is { } replacer)
            return replacer(Php.Strtr(message, restore), attribute, RuleSyntax.Snake(rule), parameters, this);
        message = ReplaceRule(message, attribute, rule, parameters);
        return Php.Strtr(message, restore);
    }

    /// <summary>The name of <paramref name="attribute"/> in messages (Laravel's <c>getDisplayableAttribute</c>).</summary>
    public string GetDisplayableAttribute(string attribute)
    {
        var primary = GetPrimaryAttribute(attribute);
        var customAttributes = EffectiveCustomAttributes;
        // The attribute, then the wildcard key it was expanded from (no array per message, P4).
        for (var pass = 0; pass < 2; pass++)
        {
            var name = pass == 0 ? attribute : primary;
            if (pass == 1 && name == attribute)
                break;
            if (customAttributes is { Count: > 0 } && AttributeFromLocalArray(name, customAttributes) is { Length: > 0 } inline)
                return inline;
            if (AttributeFromTranslations(name) is { Length: > 0 } translated)
                return translated;
        }
        if (_implicitAttributes is not null && _implicitAttributes.ContainsKey(primary))
            return ImplicitAttributesFormatter is { } formatter ? formatter(attribute) : attribute;
        return RuleSyntax.Snake(attribute).Replace('_', ' ');
    }

    private string? AttributeFromTranslations(string name)
    {
        // The flattened lines are cached per translator and locale (P4); they were flattened on every message.
        var lines = Messages.AttributeLines();
        return lines.Count == 0 ? null : AttributeFromLocalArray(name, lines);
    }

    private static string? AttributeFromLocalArray(string attribute, IReadOnlyDictionary<string, string> source)
    {
        if (source.TryGetValue(attribute, out var direct))
            return direct;
        foreach (var (key, value) in source)
        {
            if (!key.Contains('*'))
                continue;
            if (WildcardKey.Matches(key, attribute, emptySegment: true))
                return value;
        }
        return null;
    }

    private string ReplaceIndexPlaceholder(string message, string attribute)
        => ReplaceIndexOrPosition(message, attribute, "index", ":index", "-index", static n => n.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private string ReplacePositionPlaceholder(string message, string attribute)
        => ReplaceIndexOrPosition(message, attribute, "position", ":position", "-position", static n => (n + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));

    private string ReplaceOrdinalPositionPlaceholder(string message, string attribute)
        => ReplaceIndexOrPosition(message, attribute, "ordinal-position", ":ordinal-position", "-ordinal-position", static n => Localization.Number.Ordinal(n + 1));

    private static readonly string[] PositionWords = ["", "first", "second", "third", "fourth", "fifth", "sixth", "seventh", "eighth", "ninth", "tenth"];

    private static string ReplaceIndexOrPosition(string message, string attribute, string placeholder, string colonPlaceholder, string dashPlaceholder, Func<long, string> modifier)
    {
        // Every replacement below matches case-insensitively and contains ":placeholder" or "-placeholder", so this
        // check without lower-casing a copy of the message (P4) skips exactly the messages it cannot change.
        if (!message.Contains(colonPlaceholder, StringComparison.OrdinalIgnoreCase) && !message.Contains(dashPlaceholder, StringComparison.OrdinalIgnoreCase))
            return message;
        var numericIndex = 1;
        foreach (var segment in attribute.Split('.'))
        {
            if (!Php.IsNumericString(segment))
                continue;
            var value = modifier((long)Php.ToDouble(segment));
            if (numericIndex == 1)
                message = Php.ReplaceIgnoreCase(message, ":" + placeholder, value);
            var word = numericIndex < PositionWords.Length ? PositionWords[numericIndex] : "other";
            message = Php.ReplaceIgnoreCase(message, ":" + word + "-" + placeholder, value);
            numericIndex++;
        }
        return message;
    }

    private string ReplaceInputPlaceholder(string message, string attribute)
    {
        var value = GetValue(attribute);
        return value is null or string or long or int or double or bool
            ? Php.Replace(message, ":input", GetDisplayableValue(attribute, value))
            : message;
    }

    /// <summary>A value as messages show it (Laravel's <c>getDisplayableValue</c>).</summary>
    public string GetDisplayableValue(string attribute, object? value)
    {
        if (value is not ValidationArray && _rare?.CustomValues is { } customValues && customValues.TryGetValue(attribute, out var names) && names.TryGetValue(Php.ToString(value), out var custom))
            return custom;
        if (value is ValidationArray)
            return "array";
        if (Messages.RawLine("validation.values." + attribute + "." + Php.ToString(value)) is { } line)
            return line;
        return value switch
        {
            bool flag => flag ? "true" : "false",
            null => "empty",
            _ => Php.ToString(value),
        };
    }

    private List<string> GetAttributeList(IEnumerable<string> values) => values.Select(GetDisplayableAttribute).ToList();

    // The rule's own replacer (ReplacesAttributes::replace{Rule}).
    private string ReplaceRule(string message, string attribute, string rule, string[] p)
    {
        string P(int i) => i < p.Length ? p[i] : string.Empty;
        switch (rule)
        {
            case "AcceptedIf" or "DeclinedIf" or "MissingIf" or "PresentIf" or "RequiredIf" or "ProhibitedIf":
                return ReplaceWhileKeepingCase(message, ("other", GetDisplayableAttribute(P(0))), ("value", GetDisplayableValue(P(0), Arr.Get(_data, P(0)))));
            case "Between" or "DigitsBetween":
                return Php.Replace(Php.Replace(message, ":min", P(0)), ":max", P(1));
            case "DateFormat":
                return Php.Replace(message, ":format", P(0));
            case "Decimal":
                return Php.Replace(message, ":decimal", p.Length > 1 ? P(0) + "-" + P(1) : P(0));
            case "Different" or "Same" or "InArray" or "RequiredIfAccepted" or "RequiredIfDeclined" or "ProhibitedIfAccepted" or "ProhibitedIfDeclined":
                return ReplaceWhileKeepingCase(message, ("other", GetDisplayableAttribute(P(0))));
            case "Digits":
                return Php.Replace(message, ":digits", P(0));
            case "Encoding":
                return Php.Replace(message, ":encoding", P(0));
            case "Extensions" or "Mimetypes" or "Mimes":
                return Php.Replace(message, ":values", string.Join(", ", p));
            case "Min" or "MinDigits":
                return Php.Replace(message, ":min", P(0));
            case "Max" or "MaxDigits":
                return Php.Replace(message, ":max", P(0));
            case "MissingUnless" or "PresentUnless":
                return Php.Strtr(message, [new(":other", GetDisplayableAttribute(P(0))), new(":value", GetDisplayableValue(P(0), P(1)))]);
            case "MissingWith" or "MissingWithAll" or "PresentWith" or "PresentWithAll" or "RequiredWith" or "RequiredWithAll" or "RequiredWithout" or "RequiredWithoutAll":
            {
                var list = GetAttributeList(p);
                var joined = string.Join(" / ", list);
                return Php.Strtr(message, [new(":values", joined), new(":VALUES", Php.Upper(joined)), new(":Values", string.Join(" / ", list.Select(Php.Ucfirst)))]);
            }
            case "MultipleOf":
                return Php.Replace(message, ":value", P(0));
            case "In" or "NotIn" or "InArrayKeys" or "RequiredArrayKeys" or "EndsWith" or "DoesntEndWith" or "StartsWith" or "DoesntStartWith" or "DoesntContain":
            {
                var values = p.Select(v => GetDisplayableValue(attribute, v)).ToList();
                var joined = string.Join(", ", values);
                return Php.Strtr(message, [new(":values", joined), new(":VALUES", Php.Upper(joined)), new(":Values", string.Join(", ", values.Select(Php.Ucfirst)))]);
            }
            case "Size":
                return Php.Replace(message, ":size", P(0));
            case "Gt" or "Lt" or "Gte" or "Lte":
            {
                var other = GetValue(P(0));
                return Php.Replace(message, ":value", other is null ? GetDisplayableAttribute(P(0)) : SizeAsString(attribute, other));
            }
            case "RequiredUnless" or "ProhibitedUnless":
            {
                var other = GetDisplayableAttribute(P(0));
                var values = p.Skip(1).Select(v => GetDisplayableValue(P(0), v)).ToList();
                var joined = string.Join(", ", values);
                return Php.Strtr(message,
                [
                    new(":other", other), new(":OTHER", Php.Upper(other)), new(":Other", Php.Ucfirst(other)),
                    new(":values", joined), new(":VALUES", Php.Upper(joined)), new(":Values", string.Join(", ", values.Select(Php.Ucfirst))),
                ]);
            }
            case "Prohibits":
            {
                var list = GetAttributeList(p);
                var joined = string.Join(" / ", list);
                return Php.Strtr(message, [new(":other", joined), new(":OTHER", Php.Upper(joined)), new(":Other", string.Join(" / ", list.Select(Php.Ucfirst)))]);
            }
            case "Before" or "BeforeOrEqual" or "After" or "AfterOrEqual" or "DateEquals":
                return PhpDate.StrToTime(P(0), DateTimeOffset.UtcNow) is null
                    ? Php.Replace(message, ":date", GetDisplayableAttribute(P(0)))
                    : Php.Replace(message, ":date", GetDisplayableValue(attribute, P(0)));
            case "Dimensions":
                foreach (var (key, value) in ParseNamedParameters(p))
                    message = Php.Replace(message, ":" + key, value ?? string.Empty);
                return message;
            default:
                return message;
        }
    }

    private static string ReplaceWhileKeepingCase(string message, params (string Placeholder, string Value)[] mapping)
    {
        var pairs = new List<KeyValuePair<string, string>>(mapping.Length * 3);
        foreach (var (placeholder, value) in mapping)
        {
            pairs.Add(new(":" + placeholder, value));
            pairs.Add(new(":" + Php.Upper(placeholder), Php.Upper(value)));
            pairs.Add(new(":" + Php.Ucfirst(placeholder), Php.Ucfirst(value)));
        }
        return Php.Strtr(message, pairs);
    }
}

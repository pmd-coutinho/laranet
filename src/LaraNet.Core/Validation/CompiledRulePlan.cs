using LaraNet.Core.Validation.Internal;

namespace LaraNet.Core.Validation;

/// <summary>
/// A compiled, immutable validation plan for one exact <see cref="RuleSet"/>: the parsed rules and per-attribute flags
/// of rule sets with no wildcards and no conditional, <c>forEach</c>, object, database or extension rules.
/// </summary>
/// <remarks>
/// <see cref="FormValidation"/> still calls <c>Rules()</c> on every run, as Laravel calls <c>rules()</c> on every
/// request, and reuses a plan only when <see cref="Matches"/> finds that the rules it returned are the rules the plan
/// was compiled from: the same attributes in the same order, and the same rule strings, with each rule object's
/// strings computed again for this run. Rules that read the current tenant, the clock or configuration therefore
/// follow it on every run; a different result compiles (or finds) a different plan.
/// </remarks>
internal sealed class CompiledRulePlan
{
    public readonly CompiledAttributePlan[] Attributes;
    public readonly bool HasExcludeRules;
    public readonly bool HasDependentRules;

    // What the plan was compiled from: per attribute, its key, whether the list was one pipe-separated string, and
    // the rule strings in order (a rule object's exploded strings in its place).
    private readonly SourceAttribute[] _source;

    [ThreadStatic]
    private static RuleExplosion? t_explosion;

    private CompiledRulePlan(CompiledAttributePlan[] attributes, SourceAttribute[] source, bool hasExcludeRules, bool hasDependentRules)
    {
        Attributes = attributes;
        _source = source;
        HasExcludeRules = hasExcludeRules;
        HasDependentRules = hasDependentRules;
    }

    private readonly record struct SourceAttribute(string Key, bool FromString, string[] Tokens);

    /// <summary>True when <paramref name="rules"/> is exactly the rule set this plan was compiled from.</summary>
    public bool Matches(RuleSet rules)
    {
        if (rules.Count != _source.Length)
            return false;
        var entries = rules.Entries;
        for (var index = 0; index < entries.Count; index++)
        {
            var (key, list) = entries[index];
            var source = _source[index];
            if (!string.Equals(key, source.Key, StringComparison.Ordinal) || list.FromString != source.FromString)
                return false;
            var tokens = source.Tokens;
            var position = 0;
            foreach (var item in list.ItemSpan)
            {
                switch (item.Value)
                {
                    case string text:
                        if (position >= tokens.Length || !string.Equals(text, tokens[position++], StringComparison.Ordinal))
                            return false;
                        break;
                    case InRule inRule:
                        if (position >= tokens.Length || !inRule.HasText(tokens[position++]))
                            return false;
                        break;
                    case StringRule { IsLazy: true }:
                        return false;
                    case StringRule stringRule:
                        if (position >= tokens.Length || !string.Equals(stringRule.ToString(), tokens[position++], StringComparison.Ordinal))
                            return false;
                        break;
                    case Rule rule:
                        if (!IsPlannable(rule))
                            return false;
                        var explosion = t_explosion ??= new RuleExplosion();
                        explosion.Items.Clear();
                        rule.Explode(explosion);
                        foreach (var exploded in explosion.Items)
                        {
                            if (exploded is not string part || position >= tokens.Length || !string.Equals(part, tokens[position++], StringComparison.Ordinal))
                            {
                                explosion.Items.Clear();
                                return false;
                            }
                        }
                        explosion.Items.Clear();
                        break;
                    default:
                        return false;
                }
            }
            if (position != tokens.Length)
                return false;
        }
        return true;
    }

    public static CompiledRulePlan? TryCompile(RuleSet rules)
    {
        var attributes = new CompiledAttributePlan[rules.Count];
        var source = new SourceAttribute[rules.Count];
        var index = 0;
        var hasExclude = false;
        var hasDependent = false;
        var tokens = new List<string>();

        foreach (var (rawKey, list) in rules)
        {
            var encodedKey = Validator.EncodeAttributeWithPlaceholder(rawKey);
            if (encodedKey.Contains('*'))
                return null;

            tokens.Clear();
            if (!TryCollectTokens(list, tokens))
                return null;

            var parsedList = new List<ParsedRule>(tokens.Count);
            foreach (var token in tokens)
            {
                if (list.FromString)
                {
                    foreach (var part in RuleSyntax.SplitPipes(token))
                        parsedList.Add(Validator.Parse(part));
                }
                else
                {
                    parsedList.Add(Validator.Parse(token));
                }
            }

            var parsed = parsedList.ToArray();
            var hasSometimes = false;
            var hasNullable = false;
            var hasBail = false;
            var hasImplicit = false;
            var hasFileOrImplicit = false;
            var hasNumeric = false;
            var hasArrayOrList = false;

            foreach (var rule in parsed)
            {
                if (rule.Object is not null)
                    return null;
                if (rule.Name.Length == 0)
                    continue;
                if (rule.Info is not { } info)
                    return null; // Custom extension or unknown rule: stay on dynamic path

                if (rule.Name == "Sometimes") hasSometimes = true;
                else if (rule.Name == "Nullable") hasNullable = true;
                else if (rule.Name == "Bail") hasBail = true;

                if (rule.Name is "Numeric" or "Integer" or "Decimal") hasNumeric = true;
                if (rule.Source is "array" or "list" || rule.Name is "Array" or "List") hasArrayOrList = true;

                if (info.Has(RuleFlags.Implicit))
                {
                    hasImplicit = true;
                    hasFileOrImplicit = true;
                }
                else if (info.Has(RuleFlags.File))
                {
                    hasFileOrImplicit = true;
                }

                if (info.Has(RuleFlags.Exclude)) hasExclude = true;
                if (info.Has(RuleFlags.Dependent)) hasDependent = true;
            }

            var cleanKey = Validator.ReplacePlaceholderInString(encodedKey);
            source[index] = new SourceAttribute(rawKey, list.FromString, tokens.ToArray());
            attributes[index++] = new CompiledAttributePlan(
                encodedKey,
                cleanKey,
                parsed,
                hasSometimes,
                hasNullable,
                hasBail,
                hasImplicit,
                hasFileOrImplicit,
                hasNumeric,
                hasArrayOrList);
        }

        return new CompiledRulePlan(attributes, source, hasExclude, hasDependent);
    }

    // Rule objects whose explosion is plain rule strings fixed when Rules() built them; the rest keep the dynamic path:
    // rules that run as objects or need the data, and lazy rules (Rule.RequiredIf(Func<bool>) and the like), whose
    // string must be computed when the validator explodes the rules, after PrepareForValidation, as on base.
    private static bool IsPlannable(Rule rule)
        => rule is not (ConditionalRule or ForEachRule or DatabaseRule or ObjectRule or ValidationRule or StringRule { IsLazy: true });

    private static bool TryCollectTokens(RuleList list, List<string> into)
    {
        foreach (var item in list.Items)
        {
            switch (item.Value)
            {
                case string text:
                    into.Add(text);
                    break;
                case Rule rule when IsPlannable(rule):
                {
                    var explosion = new RuleExplosion();
                    rule.Explode(explosion);
                    foreach (var exploded in explosion.Items)
                    {
                        if (exploded is not string part)
                            return false;
                        into.Add(part);
                    }
                    break;
                }
                default:
                    return false;
            }
        }
        return true;
    }

    public bool TryGetAttribute(string attribute, out CompiledAttributePlan plan)
    {
        for (var i = 0; i < Attributes.Length; i++)
        {
            if (string.Equals(Attributes[i].Attribute, attribute, StringComparison.Ordinal))
            {
                plan = Attributes[i];
                return true;
            }
        }
        plan = default;
        return false;
    }
}

internal readonly struct CompiledAttributePlan(
    string attribute,
    string cleanAttribute,
    ParsedRule[] rules,
    bool hasSometimes,
    bool hasNullable,
    bool hasBail,
    bool hasImplicit,
    bool hasFileOrImplicit,
    bool hasNumeric,
    bool hasArrayOrList)
{
    public readonly string Attribute = attribute;
    public readonly string CleanAttribute = cleanAttribute;
    public readonly ParsedRule[] Rules = rules;
    public readonly bool HasSometimes = hasSometimes;
    public readonly bool HasNullable = hasNullable;
    public readonly bool HasBail = hasBail;
    public readonly bool HasImplicit = hasImplicit;
    public readonly bool HasFileOrImplicit = hasFileOrImplicit;
    public readonly bool HasNumeric = hasNumeric;
    public readonly bool HasArrayOrList = hasArrayOrList;
}

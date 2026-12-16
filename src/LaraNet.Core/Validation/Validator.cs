// Ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: Illuminate\Validation\Validator.
// See THIRD-PARTY-NOTICES.md.
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using LaraNet.Core.Localization;
using LaraNet.Core.Validation.Internal;

namespace LaraNet.Core.Validation;

/// <summary>
/// Laravel's validator, ported from <c>Illuminate\Validation\Validator</c> (12.x): rules by attribute with wildcards,
/// implicit rules, <c>bail</c>, <c>sometimes</c>, <c>nullable</c>, <c>exclude_*</c>, after hooks, <c>validated()</c>
/// and <c>safe()</c>. Messages come from <c>validation.json</c> (M14) through <see cref="ValidationMessages"/>.
/// No reflection: built-in rules are a switch, rule objects are classes.
/// </summary>
/// <example>
/// <code>
/// var validator = Validator.Make(data, new() { ["email"] = "required|email", ["age"] = "nullable|integer|min:18" });
/// if (validator.Fails())
///     return Response.ValidationFailed(validator.Errors.ToDictionary());
/// var input = validator.Validated();
/// </code>
/// </example>
public sealed partial class Validator
{
    // Laravel replaces "." and "*" inside data keys (and "\." in rule keys) with placeholders.
    internal const string DotPlaceholder = "__dot__laranet⁣";
    internal const string AsteriskPlaceholder = "__asterisk__laranet⁣";

    private static readonly ConcurrentDictionary<string, ParsedRule> ParseCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Extension> Extensions = new(StringComparer.Ordinal);

    private ValidationArray _data;
    private RuleSet _initialRules;
    private readonly RuleTable _rules = new();
    private readonly Dictionary<string, List<string>> _implicitAttributes = new(StringComparer.Ordinal);
    private Dictionary<string, string>? _primaryAttributes;
    private Dictionary<string, Dictionary<string, string[]>> _failedRules = new(StringComparer.Ordinal);
    private readonly HashSet<string> _excludeAttributes = new(StringComparer.Ordinal);
    private readonly List<Action<Validator>> _after = [];
    private Dictionary<string, ValueIndex> _distinctValues = new(StringComparer.Ordinal);
    private Dictionary<string, ValueIndex?> _inArrayValues = new(StringComparer.Ordinal);

    // The regex time of one run (review V1-1): shared by every backtracking regex, not_regex and url match.
    private RegexBudget _regexBudget = new();
    private MessageBag? _messages;
    private bool _stopOnFirstFailure;
    private IPresenceVerifier? _presenceVerifier;
    private ParsedRule? _currentRule;
    // Laravel's $numericRules grows when gt/gte/lt/lte meet a numeric value (shouldBeNumeric), for the validator's life.
    private readonly HashSet<string> _addedNumericRules = new(StringComparer.Ordinal);

    /// <summary>
    /// A validator over <paramref name="data"/>. Prefer <see cref="Make(ValidationArray, RuleSet, IReadOnlyDictionary{string, string}?, IReadOnlyDictionary{string, string}?, ValidationMessages?, IServiceProvider?)"/>.
    /// </summary>
    public Validator(
        ValidationArray data,
        RuleSet rules,
        IReadOnlyDictionary<string, string>? messages = null,
        IReadOnlyDictionary<string, string>? attributes = null,
        ValidationMessages? translator = null,
        IServiceProvider? services = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(rules);
        Messages = translator ?? ValidationMessages.Default;
        Services = services;
        CustomMessages = messages is null ? new(StringComparer.Ordinal) : new(messages, StringComparer.Ordinal);
        CustomAttributes = attributes is null ? new(StringComparer.Ordinal) : new(attributes, StringComparer.Ordinal);
        _data = ParseData(data);
        _initialRules = rules;
        SetRules(rules);
    }

    /// <summary>Laravel's <c>Validator::make</c>.</summary>
    public static Validator Make(
        ValidationArray data,
        RuleSet rules,
        IReadOnlyDictionary<string, string>? messages = null,
        IReadOnlyDictionary<string, string>? attributes = null,
        ValidationMessages? translator = null,
        IServiceProvider? services = null)
        => new(data, rules, messages, attributes, translator, services);

    /// <summary>The message lines (locale and translator).</summary>
    public ValidationMessages Messages { get; private set; }

    /// <summary>Services for rules that need them (presence verifier, current password, uncompromised passwords).</summary>
    public IServiceProvider? Services { get; }

    /// <summary>Messages by <c>attribute.rule</c>, <c>rule</c> or <c>attribute</c> (Laravel's <c>messages()</c>).</summary>
    public Dictionary<string, string> CustomMessages { get; }

    /// <summary>Display names by attribute (Laravel's <c>attributes()</c>).</summary>
    public Dictionary<string, string> CustomAttributes { get; }

    /// <summary>Display names of values by attribute, for <c>:input</c>, <c>:value</c> and <c>:values</c>.</summary>
    public Dictionary<string, Dictionary<string, string>> CustomValues { get; } = new(StringComparer.Ordinal);

    /// <summary>Messages used when no other is found (Laravel's <c>setFallbackMessages</c>).</summary>
    public Dictionary<string, string> FallbackMessages { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Leaves array keys without their own rules out of <see cref="Validated"/> (Laravel's factory default: true).
    /// </summary>
    public bool ExcludeUnvalidatedArrayKeys { get; set; } = true;

    /// <summary>Formats the display name of an attribute expanded from a wildcard (<c>items.0.name</c>).</summary>
    public Func<string, string>? ImplicitAttributesFormatter { get; set; }

    /// <summary>The data under validation (keys with <c>.</c> or <c>*</c> hold placeholders).</summary>
    public ValidationArray Data => _data;

    /// <summary>The messages of the last run; runs the validation when it has not run yet.</summary>
    public MessageBag Errors => _messages ?? RunAndGetMessages();

    /// <summary>The failed rules by attribute, with their parameters.</summary>
    public IReadOnlyDictionary<string, Dictionary<string, string[]>> Failed => _failedRules;

    private MessageBag RunAndGetMessages()
    {
        Passes();
        return _messages!;
    }

    /// <summary>Stops at the first attribute that fails (Laravel's <c>stopOnFirstFailure()</c>).</summary>
    public Validator StopOnFirstFailure(bool stop = true)
    {
        _stopOnFirstFailure = stop;
        return this;
    }

    /// <summary>Runs <paramref name="callback"/> after the rules, to add more failures (Laravel's <c>after()</c>).</summary>
    public Validator After(Action<Validator> callback)
    {
        _after.Add(callback);
        return this;
    }

    /// <summary>The verifier for <c>exists</c> and <c>unique</c>.</summary>
    public void SetPresenceVerifier(IPresenceVerifier verifier) => _presenceVerifier = verifier;

    internal T? GetService<T>() where T : class => Services?.GetService(typeof(T)) as T;

    // ------------------------------------------------------------------------------------------------- running

    /// <summary>Runs the rules; true when nothing failed.</summary>
    public bool Passes()
    {
        _messages = new MessageBag();
        _distinctValues = new(StringComparer.Ordinal);
        _inArrayValues = new(StringComparer.Ordinal);
        _regexBudget = RegexBudget.Start();
        _failedRules = new(StringComparer.Ordinal);

        // PHP iterates a copy of the rules: removals during the loop do not change it.
        foreach (var (attribute, rules) in _rules.Snapshot())
        {
            if (ShouldBeExcluded(attribute))
            {
                RemoveAttribute(attribute);
                continue;
            }
            if (_stopOnFirstFailure && !_messages.IsEmpty)
                break;
            foreach (var rule in rules)
            {
                ValidateAttribute(attribute, rule);
                if (ShouldBeExcluded(attribute))
                    break;
                if (ShouldStopValidating(attribute))
                    break;
            }
        }

        foreach (var (attribute, _) in _rules.Snapshot())
        {
            if (ShouldBeExcluded(attribute))
                RemoveAttribute(attribute);
        }

        foreach (var after in _after)
            after(this);

        return _messages.IsEmpty;
    }

    /// <summary>True when a rule failed.</summary>
    public bool Fails() => !Passes();

    /// <summary>Validates and returns the validated data; throws <see cref="ValidationException"/> on failure.</summary>
    public ValidationArray Validate()
    {
        if (Fails())
            throw new ValidationException(this);
        return Validated();
    }

    /// <summary>Like <see cref="Validate"/>, with the error bag named on the exception.</summary>
    public ValidationArray ValidateWithBag(string errorBag)
    {
        if (Fails())
            throw new ValidationException(this, errorBag);
        return Validated();
    }

    /// <summary>
    /// The data that has rules (Laravel's <c>validated()</c>): excluded attributes and, by default, array keys
    /// without rules are left out. Throws <see cref="ValidationException"/> when validation failed.
    /// </summary>
    public ValidationArray Validated()
    {
        if (_messages is null)
            Passes();
        if (!_messages!.IsEmpty)
            throw new ValidationException(this);

        var results = new ValidationArray();
        // Every key that some longer rule key extends ("a" and "a.b" for "a.b.c"), built once: Laravel's
        // Str::startsWith($ruleKey, "$key.") over every rule key, in O(total key length).
        HashSet<string>? parents = null;
        if (ExcludeUnvalidatedArrayKeys)
        {
            parents = new HashSet<string>(StringComparer.Ordinal);
            foreach (var k in _rules.Keys)
            {
                for (var dot = k.IndexOf('.'); dot >= 0; dot = k.IndexOf('.', dot + 1))
                {
                    if (dot < k.Length - 1)
                        parents.Add(k[..dot]);
                }
            }
        }
        foreach (var (key, rules) in _rules.Snapshot())
        {
            var value = Arr.DataGet(_data, key, Arr.Missing);
            if (parents is not null &&
                rules.Any(static r => r.Source is "array" or "list") &&
                value is not null &&
                parents.Contains(key))
                continue;
            if (!ReferenceEquals(value, Arr.Missing))
                Arr.Set(results, key, value);
        }
        return ReplacePlaceholders(results);
    }

    /// <summary>The validated data (Laravel's <c>safe()</c>).</summary>
    public ValidatedInput Safe() => new(Validated());

    /// <summary>The attributes without messages (Laravel's <c>valid()</c>).</summary>
    public ValidationArray Valid()
    {
        if (_messages is null)
            Passes();
        var failed = _messages!.Keys.Select(static k => k.Split('.')[0]).ToHashSet(StringComparer.Ordinal);
        var result = new ValidationArray();
        foreach (var (key, value) in _data)
        {
            if (!failed.Contains(key))
                result.Set(key, value);
        }
        return result;
    }

    /// <summary>
    /// Adds rules to <paramref name="attribute"/> when <paramref name="callback"/> returns true (Laravel's
    /// <c>sometimes($attribute, $rules, $callback)</c>). The callback gets the input and, for a nested or wildcard
    /// attribute, the item it belongs to.
    /// </summary>
    public Validator Sometimes(string attribute, RuleList rules, Func<ValidationInput, object?, bool> callback)
    {
        var payload = new ValidationInput(_data);
        var exploded = ExplodeRuleList([new(attribute, rules)], out var implicitAttributes);
        foreach (var (key, list) in implicitAttributes)
            _implicitAttributes.TryAdd(key, list);
        _primaryAttributes = null;
        foreach (var (ruleKey, ruleValue) in exploded)
        {
            if (callback(payload, DataForSometimesIteration(ruleKey, !attribute.EndsWith(".*", StringComparison.Ordinal))))
                AddExplodedRules(EncodeAttributeWithPlaceholder(ruleKey), ruleValue);
        }
        return this;
    }

    private object? DataForSometimesIteration(string attribute, bool removeLastSegment)
    {
        var lastDot = attribute.LastIndexOf('.');
        if (lastDot >= 0 && removeLastSegment)
            attribute = attribute[..lastDot];
        var data = Arr.DataGet(_data, attribute, null);
        return data is ValidationArray array ? new ValidationInput(array) : data;
    }

    /// <summary>Records a failure of <paramref name="rule"/> (a rule name such as <c>required</c> or <c>password.mixed</c>).</summary>
    public void AddFailure(string attribute, string rule, string[]? parameters = null)
    {
        _messages ??= new MessageBag();
        parameters ??= [];
        var studly = NormalizeFailureRule(rule);
        var withPlaceholders = attribute;
        attribute = ReplacePlaceholderInString(attribute);
        var info = RuleCatalog.TryGet(studly, out var found) ? found : null;
        if (info?.Has(RuleFlags.Exclude) == true)
        {
            ExcludeAttribute(withPlaceholders);
            return;
        }
        if (info?.Has(RuleFlags.Dependent) == true)
            parameters = parameters.Select(static p => p.Replace(DotPlaceholder, ".", StringComparison.Ordinal)).ToArray();
        _messages.Add(attribute, MakeReplacements(GetMessage(withPlaceholders, studly), attribute, studly, parameters));
        if (!_failedRules.TryGetValue(attribute, out var failed))
            _failedRules[attribute] = failed = new(StringComparer.Ordinal);
        failed[studly] = parameters;
    }

    // addFailure($attribute, 'required') from user code: Laravel passes rule names through as given ("password.mixed"
    // stays as is). A snake-cased built-in name is matched to its studly form so its replacer and size type apply.
    private static string NormalizeFailureRule(string rule)
    {
        if (rule.Contains('.'))
            return rule;
        var studly = RuleSyntax.Studly(rule);
        return RuleCatalog.TryGet(studly, out _) ? studly : rule;
    }

    /// <summary>A validator for nested rules (<c>File</c>, <c>Email</c>, <c>Password</c>) over the same data and messages.</summary>
    internal Validator CreateChild(RuleSet rules)
    {
        var child = new Validator(new ValidationArray(), rules, CustomMessages, CustomAttributes, Messages, Services)
        {
            _presenceVerifier = _presenceVerifier,
        };
        // Same data, placeholders kept (Laravel passes $this->data).
        child._data = _data;
        child.SetRules(rules);
        return child;
    }

    // ------------------------------------------------------------------------------------------------ rules setup

    /// <summary>Replaces the rules (Laravel's <c>setRules</c>).</summary>
    public Validator SetRules(RuleSet rules)
    {
        _initialRules = rules;
        _rules.Clear();
        _implicitAttributes.Clear();
        _primaryAttributes = null;
        var encoded = new List<KeyValuePair<string, RuleList>>();
        foreach (var (key, value) in rules)
            encoded.Add(new(EncodeAttributeWithPlaceholder(key), value));
        AddRules(encoded);
        return this;
    }

    /// <summary>
    /// Keeps only the attributes <paramref name="keep"/> accepts, after wildcards are expanded (Precognition's
    /// <c>Precognition-Validate-Only</c>).
    /// </summary>
    public Validator FilterRules(Func<string, bool> keep)
    {
        foreach (var key in _rules.Keys.ToList())
        {
            if (!keep(ReplacePlaceholderInString(key)))
                _rules.Remove(key);
        }
        return this;
    }

    private void AddRules(List<KeyValuePair<string, RuleList>> rules)
    {
        var exploded = Explode(FilterConditionalRules(rules), out var implicitAttributes);
        foreach (var (key, list) in exploded)
            AddExplodedRules(key, list);
        foreach (var (key, list) in implicitAttributes)
        {
            if (_implicitAttributes.TryGetValue(key, out var existing))
                existing.AddRange(list);
            else
                _implicitAttributes[key] = list;
        }
        _primaryAttributes = null;
    }

    private void AddExplodedRules(string key, List<ParsedRule> rules) => _rules.Append(key, rules);

    // ValidationRuleParser::filterConditionalRules.
    private List<KeyValuePair<string, List<object>>> FilterConditionalRules(List<KeyValuePair<string, RuleList>> rules)
    {
        var input = new ValidationInput(_data);
        var result = new List<KeyValuePair<string, List<object>>>(rules.Count);
        foreach (var (attribute, list) in rules)
        {
            var items = new List<object>();
            var fromString = list.FromString;
            foreach (var item in list.Items)
            {
                if (item.Value is ConditionalRule conditional)
                {
                    var chosen = conditional.Condition(input) ? conditional.Rules : conditional.DefaultRules;
                    foreach (var inner in chosen.Items)
                        AddItem(items, inner.Value, explodeStrings: chosen.FromString);
                }
                else
                {
                    AddItem(items, item.Value, explodeStrings: fromString);
                }
            }
            result.Add(new(attribute, items));
        }
        return result;
    }

    private static void AddItem(List<object> items, object value, bool explodeStrings)
    {
        if (value is string text && explodeStrings)
            items.AddRange(RuleSyntax.SplitPipes(text));
        else
            items.Add(value);
    }

    // ValidationRuleParser::explode: wildcard keys expand over the data, the rest become parsed rules.
    private List<KeyValuePair<string, List<ParsedRule>>> ExplodeRuleList(
        List<KeyValuePair<string, RuleList>> rules, out Dictionary<string, List<string>> implicitAttributes)
        => Explode(FilterConditionalRules(rules), out implicitAttributes);

    // The rules of a key that explodeRules has not reached yet. Laravel's results start as the whole rule array, so
    // every key keeps its place; a wildcard expansion merging into such a key is overwritten when the loop reaches it.
    private static readonly List<ParsedRule> PendingRules = [];

    private List<KeyValuePair<string, List<ParsedRule>>> Explode(
        List<KeyValuePair<string, List<object>>> rules, out Dictionary<string, List<string>> implicitAttributes)
    {
        implicitAttributes = new(StringComparer.Ordinal);
        var results = new OrderedMap<List<ParsedRule>>();
        foreach (var (key, _) in rules)
            results.Set(key, PendingRules);
        foreach (var (key, items) in rules)
        {
            if (key.Contains('*'))
            {
                ExplodeWildcardRules(results, key, items, implicitAttributes);
                results.Remove(key);
            }
            else
            {
                results.Set(key, ExplodeExplicitRule(items, key, implicitAttributes));
            }
        }
        var exploded = results.Snapshot();
        exploded.RemoveAll(static r => ReferenceEquals(r.Value, PendingRules));
        return exploded;
    }

    private List<ParsedRule> ExplodeExplicitRule(List<object> items, string attribute, Dictionary<string, List<string>> implicitAttributes)
    {
        var parsed = new List<ParsedRule>(items.Count);
        foreach (var item in items)
            PrepareRule(item, attribute, parsed, implicitAttributes);
        return parsed;
    }

    private void PrepareRule(object item, string attribute, List<ParsedRule> into, Dictionary<string, List<string>> implicitAttributes)
    {
        switch (item)
        {
            case string text:
                into.Add(Parse(text));
                return;
            case ForEachRule nested:
            {
                // CompilableRules on an explicit key: compiled with the attribute's own value.
                var compiled = CompileNested(nested, attribute, Arr.Get(_data, attribute), implicitAttributes);
                foreach (var (key, rules) in compiled)
                {
                    if (key == attribute)
                        into.AddRange(rules);
                }
                return;
            }
            case DatabaseRule database:
                into.Add(ParsedRule.ForDatabase(database));
                return;
            case ObjectRule or ValidationRule:
                into.Add(ParsedRule.ForObject((Rule)item));
                return;
            case Rule rule:
            {
                var explosion = new RuleExplosion();
                rule.Explode(explosion);
                foreach (var exploded in explosion.Items)
                    PrepareRule(exploded, attribute, into, implicitAttributes);
                return;
            }
            default:
                throw new ArgumentException($"Unsupported rule {item.GetType().Name}.");
        }
    }

    private List<KeyValuePair<string, List<ParsedRule>>> CompileNested(ForEachRule nested, string attribute, object? value, Dictionary<string, List<string>> implicitAttributes)
    {
        var rules = nested.Callback(value is ValidationArray array ? ReplacePlaceholders(array) : value, ReplacePlaceholderInString(attribute));
        var compiled = ExplodeRuleList([new(attribute, rules)], out var nestedImplicit);
        foreach (var (key, list) in nestedImplicit)
        {
            if (implicitAttributes.TryGetValue(key, out var existing))
                existing.AddRange(list);
            else
                implicitAttributes[key] = list;
        }
        return compiled;
    }

    // ValidationRuleParser::explodeWildcardRules.
    private void ExplodeWildcardRules(OrderedMap<List<ParsedRule>> results, string attribute, List<object> items, Dictionary<string, List<string>> implicitAttributes)
    {
        var data = WildcardData.InitializeAndGatherData(attribute, _data);
        foreach (var (key, value) in data)
        {
            // preg_match('/^'.str_replace('\*', '[^\.]*', preg_quote($attribute)).'\z/', $key), without a regex.
            if (!key.StartsWith(attribute, StringComparison.Ordinal) && !WildcardKey.Matches(attribute, key, emptySegment: true))
                continue;
            foreach (var item in items)
            {
                if (item is ForEachRule nested)
                {
                    var compiled = CompileNested(nested, key, value, implicitAttributes);
                    AddImplicit(implicitAttributes, attribute, key);
                    foreach (var (compiledKey, compiledRules) in compiled)
                        MergeRulesInto(results, compiledKey, compiledRules);
                }
                else
                {
                    AddImplicit(implicitAttributes, attribute, key);
                    var parsed = new List<ParsedRule>();
                    PrepareRule(item, key, parsed, implicitAttributes);
                    MergeRulesInto(results, key, parsed);
                }
            }
        }
    }

    private static void AddImplicit(Dictionary<string, List<string>> implicitAttributes, string attribute, string key)
    {
        if (!implicitAttributes.TryGetValue(attribute, out var list))
            implicitAttributes[attribute] = list = [];
        list.Add(key);
    }

    private static void MergeRulesInto(OrderedMap<List<ParsedRule>> results, string attribute, List<ParsedRule> rules)
    {
        if (results.TryGetValue(attribute, out var existing))
        {
            if (ReferenceEquals(existing, PendingRules))
                return;
            var merged = new List<ParsedRule>(existing);
            merged.AddRange(rules);
            results.Set(attribute, merged);
        }
        else
        {
            results.Set(attribute, rules);
        }
    }

    /// <summary>Parses one rule string, cached.</summary>
    internal static ParsedRule Parse(string rule) => ParseCache.GetOrAdd(rule, static r => ParsedRule.FromString(r));

    // ------------------------------------------------------------------------------------------- one attribute

    private void ValidateAttribute(string attribute, ParsedRule rule)
    {
        _currentRule = rule;
        if (rule.Object is null && rule.Name.Length == 0)
            return;

        var parameters = rule.Parameters;
        if (rule.Object is null && DependsOnOtherFields(rule.Name))
        {
            parameters = ReplaceDotInParameters(parameters);
            if (GetExplicitKeys(attribute) is { Count: > 0 } keys)
                parameters = ReplaceAsterisksInParameters(parameters, keys);
        }

        var value = GetValue(attribute);

        if (value is ValidationFile { IsValid: false } && HasRule(attribute, FileOrImplicitRule))
        {
            AddFailure(attribute, "Uploaded", []);
            return;
        }

        var validatable = IsValidatable(rule, attribute, value);

        if (rule.Object is ObjectRule or ValidationRule)
        {
            if (validatable)
                ValidateUsingCustomRule(attribute, value, rule.Object);
            return;
        }

        if (validatable && !ValidateBuiltIn(rule.Name, attribute, value, parameters))
            AddFailure(attribute, rule.Name, parameters);
    }

    private static bool FileOrImplicitRule(string name) => RuleCatalog.TryGet(name, out var info) && info.Has(RuleFlags.File | RuleFlags.Implicit);

    private bool DependsOnOtherFields(string rule)
        => RuleCatalog.TryGet(rule, out var info) ? info.Has(RuleFlags.Dependent) : Extensions.TryGetValue(rule, out var extension) && extension.Dependent;

    private bool IsImplicit(ParsedRule rule)
    {
        if (rule.Object is ObjectRule objectRule)
            return objectRule.IsImplicit;
        if (rule.Object is ValidationRule)
            return rule.Object is IImplicitRule;
        return IsImplicitName(rule.Name);
    }

    private static bool IsImplicitName(string name)
        => RuleCatalog.TryGet(name, out var info) ? info.Has(RuleFlags.Implicit) : Extensions.TryGetValue(name, out var extension) && extension.Implicit;

    private bool IsValidatable(ParsedRule rule, string attribute, object? value)
    {
        if (rule.Info?.Has(RuleFlags.Exclude) == true)
            return true;
        return PresentOrRuleIsImplicit(rule, attribute, value) &&
               PassesOptionalCheck(attribute) &&
               IsNotNullIfMarkedAsNullable(rule, attribute) &&
               HasNotFailedPreviousRuleIfPresenceRule(rule, attribute);
    }

    private bool PresentOrRuleIsImplicit(ParsedRule rule, string attribute, object? value)
    {
        if (value is string text && RuleSyntax.PhpTrim(text).Length == 0)
            return IsImplicit(rule);
        return Arr.Has(_data, attribute) || IsImplicit(rule);
    }

    private bool PassesOptionalCheck(string attribute)
    {
        if (!HasRule(attribute, "Sometimes"))
            return true;
        var data = WildcardData.InitializeAndGatherData(attribute, _data);
        return data.Exists(p => p.Key == attribute) || _data.ContainsKey(attribute);
    }

    private bool IsNotNullIfMarkedAsNullable(ParsedRule rule, string attribute)
    {
        if (IsImplicit(rule) || !HasRule(attribute, "Nullable"))
            return true;
        return Arr.Get(_data, attribute, 0L) is not null;
    }

    private bool HasNotFailedPreviousRuleIfPresenceRule(ParsedRule rule, string attribute)
        => rule.Name is not ("Unique" or "Exists") || !_messages!.Has(attribute);

    private bool ShouldStopValidating(string attribute)
    {
        var cleaned = ReplacePlaceholderInString(attribute);
        if (HasRule(attribute, "Bail"))
            return _messages!.Has(cleaned);
        if (_failedRules.TryGetValue(cleaned, out var failed))
        {
            if (failed.ContainsKey("Uploaded"))
                return true;
            if (HasRule(attribute, static name => IsImplicitName(name)))
            {
                foreach (var key in failed.Keys)
                {
                    if (IsImplicitName(key))
                        return true;
                }
            }
        }
        return false;
    }

    private bool ShouldBeExcluded(string attribute)
    {
        // The attribute, or one of its dot prefixes, was excluded: O(attribute length), not O(excluded count).
        if (_excludeAttributes.Count == 0)
            return false;
        if (_excludeAttributes.Contains(attribute))
            return true;
        for (var dot = attribute.IndexOf('.'); dot >= 0; dot = attribute.IndexOf('.', dot + 1))
        {
            if (_excludeAttributes.Contains(attribute[..dot]))
                return true;
        }
        return false;
    }

    private void ExcludeAttribute(string attribute)
    {
        _excludeAttributes.Add(attribute);
    }

    private void RemoveAttribute(string attribute)
    {
        Arr.Forget(_data, attribute);
        _rules.Remove(attribute);
        if (_inArrayValues.Count > 0)
            _inArrayValues.Clear();
    }

    private void ValidateUsingCustomRule(string attribute, object? value, Rule rule)
    {
        var originalAttribute = ReplacePlaceholderInString(attribute);
        attribute = rule is EmailRule or FileRule or PasswordRule ? attribute : originalAttribute;
        if (value is ValidationArray array)
            value = ReplacePlaceholders(array);

        if (rule is IValidatorAwareRule validatorAware)
        {
            if (attribute != originalAttribute)
                CustomAttributes[attribute] = CustomAttributes.TryGetValue(originalAttribute, out var name) ? name : originalAttribute;
            validatorAware.SetValidator(this);
        }
        if (rule is IDataAwareRule dataAware)
            dataAware.SetData(_data);

        var messages = new List<string>();
        bool passes;
        if (rule is ObjectRule objectRule)
        {
            passes = objectRule.Passes(this, attribute, value, messages);
        }
        else
        {
            var failed = false;
            ((ValidationRule)rule).Validate(attribute, value, message =>
            {
                failed = true;
                messages.Add(message);
            });
            passes = !failed;
        }
        if (passes)
            return;

        var ruleClass = RuleClass(rule);
        if (!_failedRules.TryGetValue(originalAttribute, out var failedRules))
            _failedRules[originalAttribute] = failedRules = new(StringComparer.Ordinal);
        failedRules[ruleClass] = [];
        var local = GetFromLocalArray(originalAttribute, ruleClass);
        IEnumerable<string> lines = local is not null ? [local] : messages.Count > 0 ? messages : [ruleClass];
        foreach (var message in lines)
            _messages!.Add(originalAttribute, MakeReplacements(message, originalAttribute, ruleClass, []));
    }

    // The class name a custom message can name (Laravel: the rule's class; built-in rule objects by their Laravel name).
    private static string RuleClass(Rule rule) => rule switch
    {
        FileRule => "File",
        PasswordRule => "Password",
        EmailRule => "Email",
        AnyOfRule => "AnyOf",
        ClosureRule => "Closure",
        _ when rule.GetType().IsGenericType => "Enum",
        _ => rule.GetType().FullName ?? rule.GetType().Name,
    };

    // ------------------------------------------------------------------------------------------------- helpers

    /// <summary>The value of <paramref name="attribute"/> (dot path).</summary>
    public object? GetValue(string attribute) => Arr.Get(_data, attribute);

    /// <summary>True when <paramref name="attribute"/> has one of the rules named (studly: <c>Nullable</c>).</summary>
    public bool HasRule(string attribute, params ReadOnlySpan<string> rules)
    {
        if (!_rules.TryGet(attribute, out var list))
            return false;
        foreach (var rule in list)
        {
            foreach (var name in rules)
            {
                if (rule.Object is null or DatabaseRule && rule.Name == name)
                    return true;
            }
        }
        return false;
    }

    private bool HasRule(string attribute, Func<string, bool> predicate)
    {
        if (!_rules.TryGet(attribute, out var list))
            return false;
        foreach (var rule in list)
        {
            if (rule.Object is null or DatabaseRule && predicate(rule.Name))
                return true;
        }
        return false;
    }

    private ParsedRule? GetRule(string attribute, string name)
    {
        if (!_rules.TryGet(attribute, out var list))
            return null;
        foreach (var rule in list)
        {
            if (rule.Object is null && rule.Name == name)
                return rule;
        }
        return null;
    }

    private bool HasNumericRule(string attribute)
        => HasRule(attribute, "Numeric", "Integer", "Decimal") || (_addedNumericRules.Count > 0 && HasRule(attribute, _addedNumericRules.Contains));

    /// <summary>The expanded rule keys (Laravel's <c>getRules()</c>), with their rule names.</summary>
    public IReadOnlyList<KeyValuePair<string, IReadOnlyList<string>>> GetRules()
        => _rules.Snapshot().Select(static r => new KeyValuePair<string, IReadOnlyList<string>>(r.Key, r.Value.Select(static p => p.Source).ToList())).ToList();

    private string GetPrimaryAttribute(string attribute)
        => PrimaryAttributes().TryGetValue(attribute, out var unparsed) ? unparsed : attribute;

    // The reverse of _implicitAttributes (expanded key -> first wildcard key that produced it), built when first needed
    // after a change: Laravel's linear search per attribute, in O(1).
    private Dictionary<string, string> PrimaryAttributes()
    {
        if (_primaryAttributes is { } built)
            return built;
        built = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (unparsed, parsed) in _implicitAttributes)
        {
            foreach (var key in parsed)
                built.TryAdd(key, unparsed);
        }
        return _primaryAttributes = built;
    }

    /// <summary>True when <paramref name="attribute"/> was expanded from a wildcard key.</summary>
    private bool IsImplicitAttribute(string attribute) => PrimaryAttributes().ContainsKey(attribute);

    private List<string>? GetExplicitKeys(string attribute)
    {
        var primary = GetPrimaryAttribute(attribute);
        var pattern = Regex.Escape(primary).Replace("\\*", "([^.]*)", StringComparison.Ordinal);
        var match = Regex.Match(attribute, "^" + pattern, RegexOptions.CultureInvariant);
        if (!match.Success)
            return null;
        var keys = new List<string>(match.Groups.Count - 1);
        for (var i = 1; i < match.Groups.Count; i++)
            keys.Add(match.Groups[i].Value);
        return keys;
    }

    private static string[] ReplaceDotInParameters(string[] parameters)
    {
        string[]? copy = null;
        for (var i = 0; i < parameters.Length; i++)
        {
            if (!parameters[i].Contains("\\.", StringComparison.Ordinal))
                continue;
            copy ??= (string[])parameters.Clone();
            copy[i] = parameters[i].Replace("\\.", DotPlaceholder, StringComparison.Ordinal);
        }
        return copy ?? parameters;
    }

    // vsprintf(str_replace('*', '%s', $field), $keys).
    private static string[] ReplaceAsterisksInParameters(string[] parameters, List<string> keys)
    {
        var result = new string[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            if (!parameter.Contains('*'))
            {
                result[i] = parameter;
                continue;
            }
            var builder = new System.Text.StringBuilder(parameter.Length + 8);
            var next = 0;
            foreach (var c in parameter)
            {
                if (c == '*')
                {
                    if (next >= keys.Count)
                        throw new ArgumentException($"The rule parameter '{parameter}' has more wildcards than its attribute.");
                    builder.Append(keys[next++]);
                }
                else
                {
                    builder.Append(c);
                }
            }
            result[i] = builder.ToString();
        }
        return result;
    }

    internal static string EncodeAttributeWithPlaceholder(string attribute)
        => attribute.Contains("\\.", StringComparison.Ordinal) ? attribute.Replace("\\.", DotPlaceholder, StringComparison.Ordinal) : attribute;

    internal static string ReplacePlaceholderInString(string value)
        => value.Contains("__", StringComparison.Ordinal)
            ? value.Replace(DotPlaceholder, ".", StringComparison.Ordinal).Replace(AsteriskPlaceholder, "*", StringComparison.Ordinal)
            : value;

    private static ValidationArray ParseData(ValidationArray data)
    {
        var parsed = new ValidationArray(data.Count);
        foreach (var (key, value) in data)
        {
            var encoded = key.Contains('.') || key.Contains('*')
                ? key.Replace(".", DotPlaceholder, StringComparison.Ordinal).Replace("*", AsteriskPlaceholder, StringComparison.Ordinal)
                : key;
            parsed.Set(encoded, value is ValidationArray nested ? ParseData(nested) : value);
        }
        return parsed;
    }

    internal static ValidationArray ReplacePlaceholders(ValidationArray data)
    {
        var original = new ValidationArray(data.Count);
        foreach (var (key, value) in data)
            original.Set(ReplacePlaceholderInString(key), value is ValidationArray nested ? ReplacePlaceholders(nested) : value);
        return original;
    }

    /// <summary>Laravel's <c>blank()</c>.</summary>
    internal static bool IsBlank(object? value) => value switch
    {
        null => true,
        string text => text.Trim().Length == 0,
        ValidationArray array => array.Count == 0,
        _ => false,
    };

    // -------------------------------------------------------------------------------------------- extensions

    private sealed record Extension(Func<string, object?, string[], Validator, bool> Callback, bool Implicit, bool Dependent, Func<string, string, string, string[], Validator, string>? Replacer);

    /// <summary>
    /// Adds a string rule <paramref name="rule"/> for every validator (Laravel's <c>Validator::extend</c>). The
    /// callback receives the attribute, the value, the parameters and the validator. The message is
    /// <c>validation.{rule}</c>, or <paramref name="message"/> when given.
    /// </summary>
    public static void Extend(string rule, Func<string, object?, string[], Validator, bool> callback, string? message = null)
        => AddExtension(rule, callback, false, false, message);

    /// <summary>An extension that also runs on missing and empty values (Laravel's <c>extendImplicit</c>).</summary>
    public static void ExtendImplicit(string rule, Func<string, object?, string[], Validator, bool> callback, string? message = null)
        => AddExtension(rule, callback, true, false, message);

    /// <summary>An extension whose parameters name fields (Laravel's <c>extendDependent</c>).</summary>
    public static void ExtendDependent(string rule, Func<string, object?, string[], Validator, bool> callback, string? message = null)
        => AddExtension(rule, callback, false, true, message);

    /// <summary>A message replacer for an extension (Laravel's <c>Validator::replacer</c>).</summary>
    public static void Replacer(string rule, Func<string, string, string, string[], Validator, string> replacer)
    {
        var studly = RuleSyntax.NormalizeName(rule);
        if (!Extensions.TryGetValue(studly, out var extension))
            throw new InvalidOperationException($"No extension '{rule}'.");
        Extensions[studly] = extension with { Replacer = replacer };
    }

    private static readonly ConcurrentDictionary<string, string> ExtensionMessages = new(StringComparer.Ordinal);

    private static void AddExtension(string rule, Func<string, object?, string[], Validator, bool> callback, bool @implicit, bool dependent, string? message)
    {
        var studly = RuleSyntax.NormalizeName(rule);
        if (RuleCatalog.TryGet(studly, out _))
            throw new ArgumentException($"'{rule}' is a built-in rule.", nameof(rule));
        Extensions[studly] = new Extension(callback, @implicit, dependent, null);
        if (message is not null)
            ExtensionMessages[RuleSyntax.Snake(studly)] = message;
    }

    /// <summary>Removes every extension (tests).</summary>
    internal static void ClearExtensions()
    {
        Extensions.Clear();
        ExtensionMessages.Clear();
    }

    // ------------------------------------------------------------------------------------------- rule storage

    /// <summary>The exploded rules, by attribute, in Laravel's order (an ordered map: O(1) per lookup and update).</summary>
    private sealed class RuleTable
    {
        private readonly OrderedMap<List<ParsedRule>> _items = new();

        public IEnumerable<string> Keys => _items.Keys;

        public void Clear() => _items.Clear();

        public List<KeyValuePair<string, List<ParsedRule>>> Snapshot() => _items.Snapshot();

        public bool TryGet(string key, out List<ParsedRule> rules) => _items.TryGetValue(key, out rules);

        public void Append(string key, List<ParsedRule> rules)
        {
            if (_items.TryGetValue(key, out var existing))
            {
                var merged = new List<ParsedRule>(existing);
                merged.AddRange(rules);
                _items.Set(key, merged);
                return;
            }
            _items.Set(key, rules);
        }

        public void Remove(string key) => _items.Remove(key);
    }
}

/// <summary>One rule after parsing: a built-in name with parameters, or a rule object.</summary>
internal sealed class ParsedRule
{
    private ParsedRule(string name, string[] parameters, RuleInfo? info, Rule? @object, string source)
    {
        Name = name;
        Parameters = parameters;
        Info = info;
        Object = @object;
        Source = source;
    }

    /// <summary>The studly name (<c>RequiredIf</c>), or empty.</summary>
    public string Name { get; }

    public string[] Parameters { get; }

    public RuleInfo? Info { get; }

    /// <summary>The rule object, for object rules and database rules.</summary>
    public Rule? Object { get; }

    /// <summary>The rule as written (<c>"max:10"</c>), for <c>validated()</c>.</summary>
    public string Source { get; }

    public static ParsedRule FromString(string rule)
    {
        var name = RuleSyntax.Parse(rule, out var parameters);
        RuleCatalog.TryGet(name, out var info);
        return new ParsedRule(name, parameters, info, null, rule);
    }

    public static ParsedRule ForObject(Rule rule) => new(string.Empty, [], null, rule, rule.GetType().Name);

    public static ParsedRule ForDatabase(DatabaseRule rule)
    {
        var text = rule.ToString() ?? string.Empty;
        var name = RuleSyntax.Parse(text, out var parameters);
        RuleCatalog.TryGet(name, out var info);
        return new ParsedRule(name, parameters, info, rule, text);
    }
}

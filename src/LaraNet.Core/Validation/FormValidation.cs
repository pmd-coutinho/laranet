using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using Microsoft.AspNetCore.Http;

namespace LaraNet.Core.Validation;

/// <summary>
/// M15: runs an <see cref="IFormRequest"/>'s <see cref="IFormRequest.Rules()"/> the way Laravel's <c>FormRequest</c>
/// does: <c>prepareForValidation()</c>, the validator with the form's <c>messages()</c> and <c>attributes()</c>,
/// <c>withValidator()</c>, then the hand-written <see cref="IFormRequest.Validate()"/> as an after hook. On a
/// precognitive request with <c>Precognition-Validate-Only</c>, only the matching rule keys run, as Laravel's
/// <c>filterPrecognitiveRules</c> keeps them.
/// </summary>
/// <remarks>
/// The data is the bound form: its members by JSON name, converted by code the generator writes (no reflection).
/// A member that is null is left out, as if the key had not been sent: a typed form cannot tell a missing key from a
/// null one, and leaving it out keeps <c>sometimes</c> working.
/// </remarks>
public static class FormValidation
{
    private const string ValidatedKey = "LaraNet.Validation.Validated";

    /// <summary>
    /// The errors of <paramref name="form"/>'s rules and its <see cref="IFormRequest.Validate()"/> (or the localized
    /// <see cref="ILocalizedFormRequest.Validate(ValidationMessages)"/>), or null when both pass. Without rules this is
    /// the hand-written validation alone.
    /// </summary>
    public static Dictionary<string, string[]>? Run(IFormRequest form, ValidationMessages messages, Request? request = null)
    {
        ArgumentNullException.ThrowIfNull(form);
        // P4: a form whose Rules() the generator proved constant (literal keys and rule strings only) reuses its plan
        // without building the same RuleSet again.
        if (!IsPrecognitiveValidateOnly(request) && FormValidationData.TryGetConstantPlan(form, out var constantConvert, out var constantPlan))
            return RunPlan(form, constantConvert, constantPlan, messages, request);
        // Otherwise Rules() runs on every call, as Laravel calls rules() on every request: rules built from the current
        // tenant, the clock or configuration follow it. Only the compiled form of the exact rules returned is reused.
        var rules = request is not null ? form.Rules(request) : form.Rules();
        if (rules is null)
        {
            Authorize(form, request);
            return HandWritten(form, messages);
        }
        return RunWithRules(form, rules, messages, request);
    }

    /// <summary>
    /// M24: Laravel's <c>passesAuthorization()</c>, which <c>validateResolved()</c> calls after
    /// <c>prepareForValidation()</c> and before the validator runs. A denial throws <see cref="Auth.AuthorizationException"/>.
    /// Without a request (the request-less helpers) there is nothing to authorize against.
    /// </summary>
    internal static void Authorize(IFormRequest form, Request? request)
    {
        if (request is not null)
            form.Authorize(request).Authorize();
    }

    /// <summary>
    /// <see cref="Run"/> once <c>Rules()</c> has run: the compiled plan of these exact rules when there is one, else
    /// the dynamic path. The dispatchers' localized validation comes here too (P4: it used the dynamic path only).
    /// </summary>
    internal static Dictionary<string, string[]>? RunWithRules(IFormRequest form, RuleSet rules, ValidationMessages messages, Request? request)
    {
        if (!IsPrecognitiveValidateOnly(request) && FormValidationData.TryGetPlan(form, rules, out var convert, out var plan))
            return RunPlan(form, convert, plan, messages, request);
        return RunRules(form, rules, messages, request);
    }

    // A precognitive request that validates only some keys filters the rules, so it never takes a plan.
    internal static bool IsPrecognitiveValidateOnly(Request? request)
        => request is not null && Web.Precognition.IsGuarded(request) && request.Header("Precognition-Validate-Only") is not null;

    /// <summary>
    /// The localized validation of generated dispatchers (<see cref="LocalizedValidation.Run"/>): the constant plan
    /// when the form has one, with <paramref name="messages"/> built only then; false to take the general path.
    /// </summary>
    internal static bool TryRunConstant(IFormRequest form, Request request, Func<Request, ValidationMessages> messages, out Dictionary<string, string[]>? errors)
    {
        if (!IsPrecognitiveValidateOnly(request) && FormValidationData.TryGetConstantPlan(form, out var convert, out var plan))
        {
            errors = RunPlan(form, convert, plan, messages(request), request);
            return true;
        }
        errors = null;
        return false;
    }

    private static Dictionary<string, string[]>? RunPlan(IFormRequest form, Func<object, ValidationArray> convert, CompiledRulePlan plan, ValidationMessages messages, Request? request)
    {
        var data = convert(form);
        form.PrepareForValidation(data);
        Authorize(form, request);
        var validator = Validator.MakeWithPlan(data, plan, form.Messages(), form.Attributes(), messages, request?.Services);
        if (form.StopOnFirstFailure)
            validator.StopOnFirstFailure(true);
        form.WithValidator(validator);
        var passes = validator.Passes();
        var errors = passes ? null : validator.Errors.ToDictionary();
        var extra = HandWritten(form, messages);
        if (extra is { Count: > 0 })
        {
            errors ??= new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var (key, list) in extra)
                errors[key] = errors.TryGetValue(key, out var existing) ? [.. existing, .. list] : list;
        }
        if (errors is { Count: > 0 })
            return errors;
        request?.SetItem(ValidatedKey, validator);
        return null;
    }

    internal static Dictionary<string, string[]>? RunRules(IFormRequest form, RuleSet rules, ValidationMessages messages, Request? request)
    {
        // CreateValidator prepares the data; authorization comes after that and before the rules run, as in Laravel.
        var validator = CreateValidator(form, rules, messages, request);
        Authorize(form, request);
        var passes = validator.Passes();
        var errors = passes ? null : validator.Errors.ToDictionary();
        var extra = HandWritten(form, messages);
        if (extra is { Count: > 0 })
        {
            errors ??= new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var (key, list) in extra)
                errors[key] = errors.TryGetValue(key, out var existing) ? [.. existing, .. list] : list;
        }
        if (errors is { Count: > 0 })
            return errors;
        request?.SetItem(ValidatedKey, validator);
        return null;
    }

    /// <summary>
    /// The validator <see cref="Run"/> uses for <paramref name="form"/>, before it runs: data prepared, rules filtered
    /// for Precognition, <see cref="IFormRequest.WithValidator"/> applied.
    /// </summary>
    public static Validator CreateValidator(IFormRequest form, RuleSet rules, ValidationMessages messages, Request? request = null)
    {
        ArgumentNullException.ThrowIfNull(form);
        ArgumentNullException.ThrowIfNull(rules);
        var data = FormValidationData.For(form);
        form.PrepareForValidation(data);
        // Only when the router guarantees that no action follows (Web.Precognition.Guard): a filtered rule set must
        // never let input through to a controller.
        if (request is not null && Web.Precognition.IsGuarded(request) && request.Header("Precognition-Validate-Only") is { } only)
            rules = FilterPrecognitiveRules(rules, only);
        var validator = Validator.Make(data, rules, form.Messages(), form.Attributes(), messages, request?.Services);
        validator.StopOnFirstFailure(form.StopOnFirstFailure);
        form.WithValidator(validator);
        return validator;
    }

    /// <summary>The data the last successful <see cref="Run"/> validated on this request (Laravel's <c>$request-&gt;validated()</c>).</summary>
    public static ValidationArray? Validated(this Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var item = request.GetItem<object>(ValidatedKey);
        if (item is ValidationArray validated)
            return validated;
        if (item is Validator validator)
        {
            validated = validator.Validated();
            request.SetItem(ValidatedKey, validated);
            return validated;
        }
        return null;
    }

    /// <summary>Laravel's <c>filterPrecognitiveRules</c>: the rule keys that match a pattern of the header.</summary>
    public static RuleSet FilterPrecognitiveRules(RuleSet rules, string validateOnly)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(validateOnly);
        // Matched per request, without a cache: the patterns come from a request header (Laravel builds its regex per
        // request too).
        var patterns = validateOnly.Split(',');
        var kept = new RuleSet();
        foreach (var (key, list) in rules)
        {
            if (Internal.WildcardKey.MatchesAny(patterns, key))
                kept.Add(key, list);
        }
        return kept;
    }

    private static Dictionary<string, string[]>? HandWritten(IFormRequest form, ValidationMessages messages)
        => form is ILocalizedFormRequest localized ? localized.Validate(messages) : form.Validate();
}

/// <summary>
/// The validation data of form types, registered by generated code (a module initializer per assembly) so the
/// conversion needs no reflection. Members convert as JSON would write them: numbers, strings, booleans, enums as
/// their number, dates and GUIDs as ISO strings, collections as lists, dictionaries and nested types as arrays,
/// uploads as <see cref="ValidationFile"/>.
/// </summary>
public static class FormValidationData
{
    private sealed class Entry(Func<object, ValidationArray> convert, bool constantRules)
    {
        public readonly Func<object, ValidationArray> Convert = convert;
        // The plans compiled for this form's rule sets, newest first. Each plan is reused only for the exact rules it
        // was compiled from (CompiledRulePlan.Matches), never for whatever Rules() returns next.
        public CompiledRulePlan[] Plans = [];
        // Set when a rule set of this form could not be compiled (wildcards, conditional or object rules): the form
        // keeps the dynamic path, which gives the same results.
        public volatile bool NotPlannable;
        // P4: the generator proved that Rules() always returns the same rules (a RuleSet literal of constants), so once
        // compiled, this plan is used without calling Rules() again.
        public readonly bool ConstantRules = constantRules;
        public volatile CompiledRulePlan? ConstantPlan;
    }

    // A form whose Rules() varies (per tenant, per day) keeps this many plans; another variant replaces the oldest.
    private const int MaxPlansPerForm = 4;

    private static readonly ConcurrentDictionary<Type, Entry> Converters = new();

    /// <summary>Registers the conversion of <typeparamref name="T"/> (generated code calls this).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void Register<T>(Func<T, ValidationArray> convert) where T : class => Register(convert, constantRules: false);

    /// <summary>
    /// Registers the conversion of <typeparamref name="T"/> (generated code calls this). <paramref name="constantRules"/>
    /// is true when the generator proved that <typeparamref name="T"/>'s <c>Rules()</c> returns a RuleSet literal of
    /// constants only, so its compiled plan is reused without calling <c>Rules()</c> on every run.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void Register<T>(Func<T, ValidationArray> convert, bool constantRules) where T : class
    {
        ArgumentNullException.ThrowIfNull(convert);
        Converters[typeof(T)] = new Entry(value => convert((T)value), constantRules);
    }

    internal static bool TryGetConstantPlan(IFormRequest form, out Func<object, ValidationArray> convert, [NotNullWhen(true)] out CompiledRulePlan? plan)
    {
        if (Converters.TryGetValue(form.GetType(), out var entry) && entry.ConstantPlan is { } constant)
        {
            convert = entry.Convert;
            plan = constant;
            return true;
        }
        convert = default!;
        plan = null;
        return false;
    }

    internal static bool TryGetPlan(IFormRequest form, RuleSet rules, out Func<object, ValidationArray> convert, [NotNullWhen(true)] out CompiledRulePlan? plan)
    {
        convert = default!;
        plan = null;
        if (!Converters.TryGetValue(form.GetType(), out var entry) || entry.NotPlannable)
            return false;
        convert = entry.Convert;
        var plans = Volatile.Read(ref entry.Plans);
        foreach (var candidate in plans)
        {
            if (candidate.Matches(rules))
            {
                plan = candidate;
                if (entry.ConstantRules)
                    entry.ConstantPlan = candidate;
                return true;
            }
        }
        if (CompiledRulePlan.TryCompile(rules) is not { } compiled)
        {
            entry.NotPlannable = true;
            return false;
        }
        if (entry.ConstantRules)
            entry.ConstantPlan = compiled;
        // Racing threads may each add a plan; any of them is correct for the rules it matches.
        var next = new CompiledRulePlan[Math.Min(plans.Length + 1, MaxPlansPerForm)];
        next[0] = compiled;
        Array.Copy(plans, 0, next, 1, next.Length - 1);
        Volatile.Write(ref entry.Plans, next);
        plan = compiled;
        return true;
    }

    /// <summary>True when a conversion of <paramref name="type"/> is registered.</summary>
    public static bool IsRegistered(Type type) => Converters.ContainsKey(type);

    /// <summary>The validation data of <paramref name="form"/>; a new array on each call.</summary>
    public static ValidationArray For(object form)
    {
        ArgumentNullException.ThrowIfNull(form);
        if (form is ValidationArray array)
            return array.Clone();
        return Converters.TryGetValue(form.GetType(), out var entry)
            ? entry.Convert(form)
            : throw new InvalidOperationException(
                $"{form.GetType().Name} has Rules() but no generated validation data. Build it with the LaraNet generator, " +
                "or give the form a member it can convert (public properties of supported types).");
    }

    /// <summary>
    /// The validation data of a submitted HTML form, as PHP reads it into Laravel's request: <c>a[b][]</c> names nest
    /// (<c>[]</c> appends), a repeated plain name keeps its last value, <c>.</c> and spaces in a top-level name become
    /// <c>_</c>, and each upload is a <see cref="ValidationFile"/> (a file input left empty arrives as an empty field).
    /// </summary>
    public static ValidationArray FromForm(IFormCollection form)
    {
        ArgumentNullException.ThrowIfNull(form);
        var data = new ValidationArray();
        foreach (var (name, values) in form)
        {
            foreach (var value in values)
                SetFormValue(data, name, value ?? string.Empty);
        }
        foreach (var file in form.Files)
            SetFormValue(data, file.Name, ValidationFile.FromFormFile(file), upload: true);
        return data;
    }

    // php_register_variable_ex: the base name up to the first '[', then each [segment]; an empty segment appends.
    private static void SetFormValue(ValidationArray data, string name, object value, bool upload = false)
    {
        if (TryParseFormName(name, out var baseName, out var segments, upload))
            SetParsedFormValue(data, baseName, segments, value);
    }

    /// <summary>
    /// PHP's rule for an uploaded file's name (rfc1867, "never repair potential malicious user input"): brackets are
    /// balanced, never close more than they opened, and a <c>]</c> is followed only by <c>[</c> or the end of the name.
    /// PHP skips an upload whose name breaks it (<c>photos[a]x</c>, <c>photos[a]]</c>, <c>photos[</c>).
    /// </summary>
    internal static bool IsWellFormedUploadName(string name)
    {
        var depth = 0;
        for (var i = 0; i < name.Length; i++)
        {
            if (name[i] == '[')
            {
                depth++;
            }
            else if (name[i] == ']')
            {
                depth--;
                if (depth < 0 || (i + 1 < name.Length && name[i + 1] != '['))
                    return false;
            }
        }
        return depth == 0;
    }

    /// <summary>The PHP base name of a field: up to the first <c>[</c>, leading spaces dropped, spaces and dots made <c>_</c>.</summary>
    internal static string FormBaseName(string name)
    {
        var open = name.IndexOf('[', StringComparison.Ordinal);
        return (open < 0 ? name : name[..open]).TrimStart(' ').Replace(' ', '_').Replace('.', '_');
    }

    /// <summary>
    /// Splits a form field name as PHP's <c>php_register_variable_ex</c> does: the base name up to the first <c>[</c>
    /// (leading spaces dropped, spaces and dots made <c>_</c>), then each <c>[segment]</c>, where an empty segment
    /// (null here) appends. Text after the last closed bracket is ignored; an unclosed first bracket becomes <c>_</c> in
    /// the base name. False when the base name is empty (PHP drops the field). For an <paramref name="upload"/>, as
    /// PHP's multipart reader does: false when the name is not well formed (<see cref="IsWellFormedUploadName"/>),
    /// and leading whitespace is dropped from each index (<c>photos[ 1]</c> is <c>photos[1]</c>, <c>photos[ ]</c>
    /// appends).
    /// </summary>
    internal static bool TryParseFormName(string name, out string baseName, out List<string?> segments, bool upload = false)
    {
        baseName = FormBaseName(name);
        segments = [];
        if (baseName.Length == 0 || (upload && !IsWellFormedUploadName(name)))
            return false;
        var open = name.IndexOf('[', StringComparison.Ordinal);
        var i = open;
        while (i >= 0 && i < name.Length && name[i] == '[')
        {
            var close = name.IndexOf(']', i + 1);
            if (close < 0)
            {
                // An unclosed bracket: PHP turns it into '_' and keeps the rest of the name in the base name.
                if (segments.Count == 0)
                {
                    baseName = (baseName + "_" + name[(i + 1)..]).Replace(' ', '_').Replace('.', '_');
                }
                break;
            }
            var segment = name[(i + 1)..close];
            if (upload)
                segment = segment.TrimStart(' ', '\t', '\n', '\r', '\v', '\f');
            segments.Add(segment.Length == 0 ? null : segment);
            i = close + 1;
        }
        return true;
    }

    /// <summary>
    /// Stores <paramref name="value"/> under a parsed name, as PHP does: <c>[]</c> appends, a later value replaces.
    /// False, with the value dropped as PHP drops it, when <c>[]</c> has no integer key left after the largest one
    /// (<c>a[9223372036854775807]</c> then <c>a[]</c>).
    /// </summary>
    internal static bool SetParsedFormValue(ValidationArray data, string baseName, List<string?> segments, object value)
    {
        var target = data;
        var key = baseName;
        foreach (var segment in segments)
        {
            if (target[key] is not ValidationArray child)
            {
                child = new ValidationArray();
                target.Set(key, child);
            }
            target = child;
            if (segment is null)
            {
                if (!target.TryAppend(null))
                    return false;
                key = Last(target);
            }
            else
            {
                key = segment;
            }
        }
        target.Set(key, value);
        return true;
    }

    private static string Last(ValidationArray array)
    {
        string last = string.Empty;
        foreach (var key in array.Keys)
            last = key;
        return last;
    }

    // ---------------------------------------------------------------------------------------- generated helpers

    /// <summary>Sets <paramref name="key"/> unless <paramref name="value"/> is null (a null member counts as missing).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void Set(ValidationArray data, string key, object? value)
    {
        if (value is not null)
            data.Set(key, value);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object Value(long value) => value;

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object Value(ulong value) => value <= long.MaxValue ? (long)value : (double)value;

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object Value(double value) => value;

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object Value(decimal value)
        => decimal.Truncate(value) == value && value is >= long.MinValue and <= long.MaxValue ? (long)value : (double)value;

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object Value(bool value) => value;

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object? Value(string? value) => value;

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object Value(char value) => value.ToString();

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object Value(Guid value) => value.ToString("D");

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object Value(DateTime value) => JsonText(value);

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object Value(DateTimeOffset value) => JsonText(value);

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object Value(DateOnly value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object Value(TimeOnly value) => value.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object Value(TimeSpan value) => value.ToString("c", CultureInfo.InvariantCulture);

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object? Value(JsonElement value) => ValidationArray.FromJsonValue(value);

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object? Value(JsonElement? value) => value is { } element ? ValidationArray.FromJsonValue(element) : null;

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object? Value(IFormFile? value) => value is null ? null : ValidationFile.FromFormFile(value);

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object? Value(ValidationFile? value) => value;

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object? Value(ValidationArray? value) => value?.Clone();

    // The PHP keys of bound file collections whose keys are not 0, 1, 2… (photos[a], photos[5]), so photos.* rules
    // and error keys use the keys PHP would give. Only the binder's own collection instances are keyed.
    private static readonly ConditionalWeakTable<object, string[]> FileKeys = new();

    internal static void SetFileKeys(object collection, string[] keys) => FileKeys.AddOrUpdate(collection, keys);

    /// <summary>A list of converted items (null items stay, as JSON keeps them).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object? List<T>(IEnumerable<T>? items, Func<T, object?> convert)
    {
        if (items is null)
            return null;
        if ((typeof(T) == typeof(IFormFile) || typeof(T) == typeof(ValidationFile)) &&
            FileKeys.TryGetValue(items, out var keys) && items.TryGetNonEnumeratedCount(out var count) && count == keys.Length)
        {
            var keyed = new ValidationArray(count);
            var i = 0;
            foreach (var item in items)
                keyed.Set(keys[i++], item is null ? null : convert(item));
            return keyed;
        }
        var list = new ValidationArray();
        foreach (var item in items)
            list.Append(item is null ? null : convert(item));
        return list;
    }

    /// <summary>A keyed array of converted values.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static object? Map<TKey, T>(IEnumerable<KeyValuePair<TKey, T>>? items, Func<T, object?> convert)
    {
        if (items is null)
            return null;
        var map = new ValidationArray();
        foreach (var (key, item) in items)
            map.Set(Convert.ToString(key, CultureInfo.InvariantCulture) ?? string.Empty, item is null ? null : convert(item));
        return map;
    }

    private static string JsonText<T>(T value)
    {
        var text = value switch
        {
            DateTime d => JsonSerializer.Serialize(d, FormValidationJsonContext.Default.DateTime),
            DateTimeOffset d => JsonSerializer.Serialize(d, FormValidationJsonContext.Default.DateTimeOffset),
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };
        return text[1..^1];
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(DateTime))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DateTimeOffset))]
internal sealed partial class FormValidationJsonContext : System.Text.Json.Serialization.JsonSerializerContext;

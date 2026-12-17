using LaraNet.Core.Http;

namespace LaraNet.Core.Localization;

/// <summary>The type of value a size rule (<c>max</c>, <c>min</c>, <c>between</c>, ...) checks, which picks its line.</summary>
public enum ValidationAttributeType
{
    /// <summary><c>validation.max.string</c>: characters.</summary>
    String,

    /// <summary><c>validation.max.numeric</c>: the value itself.</summary>
    Numeric,

    /// <summary><c>validation.max.array</c>: items.</summary>
    Array,

    /// <summary><c>validation.max.file</c>: kilobytes.</summary>
    File,
}

/// <summary>
/// Validation messages from <c>lang/{locale}/validation.json</c> in one locale, resolved as Laravel's validator
/// resolves them (<c>FormatsMessages::getMessage</c>):
/// <list type="number">
/// <item><c>validation.custom.{attribute}.{rule}</c>, also with wildcards (<c>custom.items.*.name</c>); for a size rule,
/// first <c>custom.{attribute}.{rule}.{type}</c>;</item>
/// <item>for a size rule, <c>validation.{rule}.{type}</c>;</item>
/// <item><c>validation.{rule}</c>;</item>
/// <item>otherwise the key <c>validation.{rule}</c> itself.</item>
/// </list>
/// <c>:attribute</c> (and <c>:Attribute</c>, <c>:ATTRIBUTE</c>) is the name from <c>validation.attributes</c>, else
/// the attribute as written.
/// </summary>
/// <remarks>
/// Use it in an <see cref="ILocalizedFormRequest"/>'s <c>Validate(messages)</c>: the dispatcher passes the messages of
/// the request's locale. Laravel turns <c>first_name</c> into "first name" when no attribute line exists; LaraNet keeps
/// the attribute as written, because its keys are JSON names and existing API messages name them exactly.
/// </remarks>
public readonly struct ValidationMessages
{
    private static readonly string[] SizeRules = ["size", "between", "min", "max", "gt", "lt", "gte", "lte"];

    private readonly Translator? _translator;
    private readonly string? _locale;

    /// <summary>Messages from <paramref name="translator"/> in <paramref name="locale"/>.</summary>
    public ValidationMessages(Translator translator, string locale)
    {
        ArgumentNullException.ThrowIfNull(translator);
        ArgumentNullException.ThrowIfNull(locale);
        _translator = translator;
        _locale = locale;
    }

    /// <summary>The framework's English messages (Laravel's <c>lang/en/validation.php</c>), for code with no request.</summary>
    public static ValidationMessages Default => new(FrameworkLines.Default, "en");

    /// <summary>The messages of <paramref name="request"/>'s locale; <see cref="Default"/> when no translator is registered.</summary>
    public static ValidationMessages For(Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RequestLocalization.TranslatorOf(request) is { } translator
            ? new ValidationMessages(translator, request.CurrentLocale())
            : Default;
    }

    /// <summary>The translator the messages come from.</summary>
    public Translator Translator => _translator ?? FrameworkLines.Default;

    /// <summary>The locale.</summary>
    public string Locale => _locale ?? "en";

    /// <summary>
    /// The message for <paramref name="rule"/> (Laravel's rule name: <c>required</c>, <c>email</c>, <c>max</c>, or a
    /// custom one) on <paramref name="attribute"/>, with the rule's parameters as replacements (<c>("max", 200)</c>).
    /// A size rule is read as a string rule; pass a <see cref="ValidationAttributeType"/> for another type.
    /// </summary>
    public string Get(string rule, string attribute, params ReadOnlySpan<(string Name, object? Value)> replace)
        => Get(rule, attribute, ValidationAttributeType.String, replace);

    /// <summary>The message for a size rule on a value of <paramref name="type"/>.</summary>
    public string Get(string rule, string attribute, ValidationAttributeType type, params ReadOnlySpan<(string Name, object? Value)> replace)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(attribute);
        var lowerRule = Snake(rule);
        var isSizeRule = Array.IndexOf(SizeRules, lowerRule) >= 0;
        var typeName = TypeName(type);
        var message = Custom(attribute, lowerRule, isSizeRule ? typeName : null)
            ?? (isSizeRule ? Line("validation." + lowerRule + "." + typeName) : null)
            ?? Line("validation." + lowerRule)
            ?? "validation." + lowerRule;
        return Replace(message, attribute, replace);
    }

    /// <summary>
    /// The message of a LaraNet line that is not one of Laravel's rules (<c>validation.binding.integer</c>): the custom
    /// message for <paramref name="customRule"/> wins, then <paramref name="key"/>, then <paramref name="fallback"/>.
    /// </summary>
    public string Line(string key, string customRule, string attribute, string fallback, params ReadOnlySpan<(string Name, object? Value)> replace)
    {
        var message = Custom(attribute, Snake(customRule), null) ?? Line(key);
        return message is null ? fallback : Replace(message, attribute, replace);
    }

    /// <summary>The name of <paramref name="attribute"/> in messages: <c>validation.attributes.{attribute}</c>, else the attribute.</summary>
    public string Attribute(string attribute)
        => Line("validation.attributes." + attribute) is { Length: > 0 } name ? name : attribute;

    /// <summary>M15: the raw line at <paramref name="key"/> (no replacements), or null when the locale has none.</summary>
    internal string? RawLine(string key) => Line(key);

    /// <summary>
    /// M15: Laravel's <c>getCustomMessageFromTranslator</c> for <paramref name="attribute"/> and
    /// <paramref name="lowerRule"/> (typed key first for a size rule), or null.
    /// </summary>
    internal string? CustomLine(string attribute, string lowerRule, string? type) => Custom(attribute, lowerRule, type);

    /// <summary>
    /// M15: <c>validation.attributes</c> flattened with dots (the first line of a key wins), for wildcard attribute
    /// names; built once per translator and locale (P4).
    /// </summary>
    internal IReadOnlyDictionary<string, string> AttributeLines()
        => Translator.LocaleCache(Locale, static (translator, locale) => new FlatLines(translator, locale)).Attributes;

    // The validation.custom and validation.attributes lines of one locale, flattened with dots: they depend only on
    // the translator's immutable catalog, so the translator keeps them per locale (Translator.LocaleCache).
    private sealed class FlatLines
    {
        public readonly (string Key, string Value)[]? Custom;
        public readonly Dictionary<string, string> Attributes = new(StringComparer.Ordinal);

        public FlatLines(Translator translator, string locale)
        {
            if (translator.GetGroup("validation.custom", locale) is { } custom)
                Custom = [.. Dot(custom, string.Empty)];
            if (translator.GetGroup("validation.attributes", locale) is { } attributes)
            {
                foreach (var (key, value) in Dot(attributes, string.Empty))
                    Attributes.TryAdd(key, value);
            }
        }
    }

    private string? Line(string key)
    {
        var translator = Translator;
        if (!translator.Has(key, Locale))
            return null;
        var line = translator.Get(key, default, Locale);
        return string.Equals(line, key, StringComparison.Ordinal) ? null : line;
    }

    // FormatsMessages::getCustomMessageFromTranslator, which walks its keys in order (for a size rule the typed key,
    // then the untyped one) and for each tries the exact line and then the wildcard search before the next key:
    //
    //     foreach (Arr::wrap($keys) as $key) {
    //         if (($message = $this->translator->get($key)) !== $key) return $message;
    //         $shortKey = preg_replace('/^validation\.custom\./', '', $key);
    //         $message = $this->getWildcardCustomMessages(Arr::dot((array) $this->translator->get('validation.custom')), $shortKey, $key);
    //         if ($message !== $key) return $message;
    //     }
    private string? Custom(string attribute, string lowerRule, string? type)
    {
        var shortKey = attribute + "." + lowerRule;
        (string Key, string Value)[]? custom = null;
        var customRead = false;
        for (var pass = type is null ? 1 : 0; pass < 2; pass++)
        {
            var search = pass == 0 ? shortKey + "." + type : shortKey;
            if (Line("validation.custom." + search) is { } exact)
                return exact;
            if (!customRead)
            {
                // Flattened once per translator and locale (P4), in the same order as flattening the group each time.
                custom = Translator.LocaleCache(Locale, static (translator, locale) => new FlatLines(translator, locale)).Custom;
                customRead = true;
            }
            if (custom is null)
                continue;
            // getWildcardCustomMessages: the custom lines, flattened with dots, matched with '*' as a wildcard.
            foreach (var (flatKey, message) in custom)
            {
                if (flatKey == search || flatKey.Contains('*') && StrIs(flatKey, search))
                    return message;
            }
        }
        return null;
    }

    private static IEnumerable<(string Key, string Value)> Dot(IReadOnlyDictionary<string, object> lines, string prefix)
    {
        foreach (var (key, value) in lines)
        {
            if (value is string text)
                yield return (prefix + key, text);
            else if (value is IReadOnlyDictionary<string, object> nested)
            {
                foreach (var item in Dot(nested, prefix + key + "."))
                    yield return item;
            }
        }
    }

    // Str::is: '*' matches any run of characters (including dots), the rest literally, case-sensitive.
    private static bool StrIs(string pattern, string value)
    {
        var parts = pattern.Split('*');
        if (!value.StartsWith(parts[0], StringComparison.Ordinal))
            return false;
        var position = parts[0].Length;
        for (var i = 1; i < parts.Length; i++)
        {
            if (i == parts.Length - 1)
                return value.Length - position >= parts[i].Length && value.EndsWith(parts[i], StringComparison.Ordinal);
            var found = value.IndexOf(parts[i], position, StringComparison.Ordinal);
            if (found < 0)
                return false;
            position = found + parts[i].Length;
        }
        return position == value.Length;
    }

    private string Replace(string message, string attribute, ReadOnlySpan<(string Name, object? Value)> replace)
    {
        if (!message.Contains(':'))
            return message;
        var all = new (string Name, object? Value)[replace.Length + 1];
        replace.CopyTo(all);
        all[^1] = ("attribute", Attribute(attribute));
        return Translator.MakeReplacements(message, all);
    }

    private static string TypeName(ValidationAttributeType type) => type switch
    {
        ValidationAttributeType.Numeric => "numeric",
        ValidationAttributeType.Array => "array",
        ValidationAttributeType.File => "file",
        _ => "string",
    };

    // Str::snake for a rule name: "requiredIf" is "required_if"; an already snake-cased name is unchanged.
    private static string Snake(string rule)
    {
        var hasUpper = false;
        foreach (var c in rule)
            hasUpper |= char.IsAsciiLetterUpper(c);
        if (!hasUpper)
            return rule;
        var builder = new System.Text.StringBuilder(rule.Length + 4);
        for (var i = 0; i < rule.Length; i++)
        {
            var c = rule[i];
            if (char.IsAsciiLetterUpper(c))
            {
                if (i > 0)
                    builder.Append('_');
                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }
        return builder.ToString();
    }
}

/// <summary>
/// An <see cref="IFormRequest"/> whose messages come from <c>lang/{locale}/validation.json</c>: the generated
/// dispatcher calls <see cref="Validate(ValidationMessages)"/> with the messages of the request's locale.
/// </summary>
/// <example>
/// <code>
/// public sealed record LoginRequest(string Email, string Password) : ILocalizedFormRequest
/// {
///     public Dictionary&lt;string, string[]&gt;? Validate(ValidationMessages messages)
///         => string.IsNullOrWhiteSpace(Email) ? new() { ["email"] = [messages.Get("required", "email")] } : null;
/// }
/// </code>
/// </example>
public interface ILocalizedFormRequest : IFormRequest
{
    /// <summary>Returns field errors with messages from <paramref name="messages"/>, or null on success.</summary>
    Dictionary<string, string[]>? Validate(ValidationMessages messages);

    /// <summary>Validates with the framework's English messages, for a caller without a request.</summary>
    Dictionary<string, string[]>? IFormRequest.Validate() => Validate(ValidationMessages.Default);
}

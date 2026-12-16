using System.Globalization;
using System.Text;

namespace LaraNet.Core.Validation;

/// <summary>
/// A rule object, and Laravel's <c>Rule</c> builder: <c>Rule.In(...)</c>, <c>Rule.Unique(...)</c>,
/// <c>Rule.Exists(...)</c>, <c>Rule.Enum&lt;T&gt;()</c>, <c>Rule.File()</c>, <c>Rule.Password</c>,
/// <c>Rule.Dimensions()</c>, <c>Rule.When(...)</c>, <c>Rule.ForEach(...)</c> and the rest.
/// </summary>
public abstract class Rule
{
    internal Rule()
    {
    }

    /// <summary>Adds the rule's parsed rules (or itself, for a rule that runs as an object) to <paramref name="into"/>.</summary>
    internal abstract void Explode(RuleExplosion into);

    /// <summary><c>in:...</c>: the value is one of <paramref name="values"/>.</summary>
    public static InRule In(params IEnumerable<object?> values) => new("In", values);

    /// <summary><c>not_in:...</c>.</summary>
    public static InRule NotIn(params IEnumerable<object?> values) => new("NotIn", values);

    /// <summary><c>contains:...</c>: the array holds every one of <paramref name="values"/>.</summary>
    public static InRule Contains(params IEnumerable<object?> values) => new("Contains", values);

    /// <summary><c>doesnt_contain:...</c>.</summary>
    public static InRule DoesntContain(params IEnumerable<object?> values) => new("DoesntContain", values);

    /// <summary><c>array:keys</c>: an array whose keys are all among <paramref name="keys"/> (any keys when none are given).</summary>
    public static StringRule Array(params IEnumerable<string> keys)
    {
        var list = keys.ToList();
        return new StringRule(list.Count == 0 ? "array" : "array:" + string.Join(",", list));
    }

    /// <summary><c>unique:table,column</c>, with <c>Ignore</c> and extra conditions.</summary>
    public static UniqueRule Unique(string table, string column = "NULL") => new(table, column, null);

    /// <summary><c>unique</c> on the table EF Core maps <typeparamref name="TEntity"/> to.</summary>
    public static UniqueRule Unique<TEntity>(string column = "NULL") => new(typeof(TEntity).Name, column, typeof(TEntity));

    /// <summary><c>exists:table,column</c>, with extra conditions.</summary>
    public static ExistsRule Exists(string table, string column = "NULL") => new(table, column, null);

    /// <summary><c>exists</c> on the table EF Core maps <typeparamref name="TEntity"/> to.</summary>
    public static ExistsRule Exists<TEntity>(string column = "NULL") => new(typeof(TEntity).Name, column, typeof(TEntity));

    /// <summary>
    /// The value is a member of <typeparamref name="TEnum"/>: its name (as declared, or camelCase as JSON writes it),
    /// its number, or a value of the enum itself. Laravel's backed-enum rule.
    /// </summary>
    public static EnumRule<TEnum> Enum<TEnum>() where TEnum : struct, Enum => new();

    /// <summary>An uploaded file, with types, extensions and size limits (<c>File::types([...])->max('1mb')</c>).</summary>
    public static FileRule File() => new();

    /// <summary>An uploaded image (<c>File::image()</c>).</summary>
    public static FileRule ImageFile(bool allowSvg = false) => FileRule.Image(allowSvg);

    /// <summary><c>dimensions:...</c> for an image.</summary>
    public static DimensionsRule Dimensions() => new();

    /// <summary><c>date</c> with fluent comparisons (<c>Rule.Date().After("today")</c>).</summary>
    public static DateRule Date() => new();

    /// <summary><c>date_format:Y-m-d H:i:s</c>.</summary>
    public static DateRule DateTime() => new DateRule().Format("Y-m-d H:i:s");

    /// <summary><c>numeric</c> with fluent constraints.</summary>
    public static NumericRule Numeric() => new();

    /// <summary><c>string</c> with fluent constraints.</summary>
    public static StringConstraints String() => new();

    /// <summary><c>email</c> with its validation modes.</summary>
    public static EmailRule Email() => new();

    /// <summary>A password rule (Laravel's <c>Password::min(8)</c>).</summary>
    public static PasswordRule Password => PasswordRule.Default();

    /// <summary>The value must pass at least one of <paramref name="alternatives"/>.</summary>
    public static AnyOfRule AnyOf(params RuleList[] alternatives) => new(alternatives);

    /// <summary><c>required</c> when <paramref name="condition"/> is true.</summary>
    public static StringRule RequiredIf(bool condition) => new(condition ? "required" : string.Empty);

    /// <summary><c>required</c> when <paramref name="condition"/> returns true at validation time.</summary>
    public static StringRule RequiredIf(Func<bool> condition) => new(() => condition() ? "required" : string.Empty);

    /// <summary><c>required</c> unless <paramref name="condition"/> is true.</summary>
    public static StringRule RequiredUnless(bool condition) => new(condition ? string.Empty : "required");

    public static StringRule RequiredUnless(Func<bool> condition) => new(() => condition() ? string.Empty : "required");

    /// <summary><c>exclude</c> when <paramref name="condition"/> is true.</summary>
    public static StringRule ExcludeIf(bool condition) => new(condition ? "exclude" : string.Empty);

    public static StringRule ExcludeIf(Func<bool> condition) => new(() => condition() ? "exclude" : string.Empty);

    public static StringRule ExcludeUnless(bool condition) => new(condition ? string.Empty : "exclude");

    public static StringRule ExcludeUnless(Func<bool> condition) => new(() => condition() ? string.Empty : "exclude");

    /// <summary><c>prohibited</c> when <paramref name="condition"/> is true.</summary>
    public static StringRule ProhibitedIf(bool condition) => new(condition ? "prohibited" : string.Empty);

    public static StringRule ProhibitedIf(Func<bool> condition) => new(() => condition() ? "prohibited" : string.Empty);

    public static StringRule ProhibitedUnless(bool condition) => new(condition ? string.Empty : "prohibited");

    public static StringRule ProhibitedUnless(Func<bool> condition) => new(() => condition() ? string.Empty : "prohibited");

    /// <summary>
    /// <paramref name="rules"/> when <paramref name="condition"/> is true, else <paramref name="defaultRules"/>
    /// (Laravel's <c>Rule::when</c>).
    /// </summary>
    public static ConditionalRule When(bool condition, RuleList rules, RuleList? defaultRules = null)
        => new(_ => condition, rules, defaultRules ?? RuleList.Empty);

    /// <summary><c>Rule::when</c> with a condition that reads the data under validation.</summary>
    public static ConditionalRule When(Func<ValidationInput, bool> condition, RuleList rules, RuleList? defaultRules = null)
        => new(condition, rules, defaultRules ?? RuleList.Empty);

    /// <summary><c>Rule::unless</c>.</summary>
    public static ConditionalRule Unless(bool condition, RuleList rules, RuleList? defaultRules = null)
        => new(_ => !condition, rules, defaultRules ?? RuleList.Empty);

    public static ConditionalRule Unless(Func<ValidationInput, bool> condition, RuleList rules, RuleList? defaultRules = null)
        => new(input => !condition(input), rules, defaultRules ?? RuleList.Empty);

    /// <summary>
    /// Rules for each element of a wildcard attribute, chosen from its value (Laravel's <c>Rule::forEach</c>).
    /// The callback receives the value and the attribute (<c>items.0</c>).
    /// </summary>
    public static ForEachRule ForEach(Func<object?, string, RuleList> rules) => new(rules);

    /// <summary>A rule from a closure: call <c>fail</c> to reject the value (Laravel's closure rules).</summary>
    public static ValidationRule Closure(Action<string, object?, Action<string>> rule) => new ClosureRule(rule);

    /// <summary>Formats a value as a rule parameter, quoted for <c>str_getcsv</c> as Laravel's <c>In</c> does.</summary>
    internal static string Quote(object? value) => "\"" + Php.ToString(value).Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}

/// <summary>Collects the rules a rule object stands for.</summary>
internal sealed class RuleExplosion
{
    public List<object> Items { get; } = [];

    /// <summary>A single rule string (<c>"in:a,b"</c>), kept whole as Laravel keeps <c>(string) $rule</c>.</summary>
    public void AddString(string rule) => Items.Add(rule);

    /// <summary>Several rules separated by <c>|</c> (Laravel explodes <c>Date</c>, <c>Numeric</c> and <c>StringRule</c>).</summary>
    public void AddPiped(string rules)
    {
        foreach (var rule in rules.Split('|'))
            Items.Add(rule);
    }

    /// <summary>A rule that runs as an object.</summary>
    public void AddObject(Rule rule) => Items.Add(rule);
}

/// <summary>A rule that stands for one rule string, possibly computed at validation time.</summary>
public sealed class StringRule : Rule
{
    private readonly string? _rule;
    private readonly Func<string>? _factory;

    internal StringRule(string rule) => _rule = rule;

    internal StringRule(Func<string> factory) => _factory = factory;

    /// <summary>True when the rule string is computed at validation time (<c>Rule.RequiredIf(Func&lt;bool&gt;)</c> and the like).</summary>
    internal bool IsLazy => _factory is not null;

    internal override void Explode(RuleExplosion into) => into.AddString(_factory?.Invoke() ?? _rule!);

    public override string ToString() => _factory?.Invoke() ?? _rule!;
}

/// <summary><c>in</c>, <c>not_in</c>, <c>contains</c> or <c>doesnt_contain</c> with a list of values.</summary>
public sealed class InRule : Rule
{
    private readonly string _rule;
    private readonly List<object?> _values;

    internal InRule(string rule, IEnumerable<object?> values)
    {
        _rule = rule;
        _values = [];
        var all = values.ToList();
        // Rule.In(list) with one collection argument is the list of values, as Rule::in($array) is.
        if (all is [System.Collections.IEnumerable list and not string])
        {
            foreach (var item in list)
                _values.Add(EnumValue(item));
            return;
        }
        foreach (var value in all)
            _values.Add(EnumValue(value));
    }

    private static object? EnumValue(object? value) => value is Enum e ? Convert.ToInt64(e, CultureInfo.InvariantCulture) : value;

    internal override void Explode(RuleExplosion into) => into.AddString(ToString());

    private static readonly string SnakeIn = RuleSyntax.Snake("In");
    private static readonly string SnakeNotIn = RuleSyntax.Snake("NotIn");
    private static readonly string SnakeContains = RuleSyntax.Snake("Contains");
    private static readonly string SnakeDoesntContain = RuleSyntax.Snake("DoesntContain");

    private static string SnakeName(string rule) => rule switch
    {
        "In" => SnakeIn,
        "NotIn" => SnakeNotIn,
        "Contains" => SnakeContains,
        "DoesntContain" => SnakeDoesntContain,
        _ => RuleSyntax.Snake(rule),
    };

    /// <summary>
    /// True when <paramref name="text"/> is exactly what <see cref="ToString"/> returns, compared without building it
    /// (a compiled validation plan checks its source this way on every run).
    /// </summary>
    internal bool HasText(string text)
    {
        var rest = text.AsSpan();
        var name = SnakeName(_rule);
        if (!rest.StartsWith(name, StringComparison.Ordinal) || rest.Length == name.Length || rest[name.Length] != ':')
            return false;
        rest = rest[(name.Length + 1)..];
        for (var i = 0; i < _values.Count; i++)
        {
            if (i > 0)
            {
                if (rest.IsEmpty || rest[0] != ',')
                    return false;
                rest = rest[1..];
            }
            if (rest.IsEmpty || rest[0] != '"')
                return false;
            rest = rest[1..];
            foreach (var c in Php.ToString(_values[i]))
            {
                if (c == '"')
                {
                    if (!rest.StartsWith("\"\"", StringComparison.Ordinal))
                        return false;
                    rest = rest[2..];
                }
                else
                {
                    if (rest.IsEmpty || rest[0] != c)
                        return false;
                    rest = rest[1..];
                }
            }
            if (rest.IsEmpty || rest[0] != '"')
                return false;
            rest = rest[1..];
        }
        return rest.IsEmpty;
    }

    public override string ToString()
    {
        var builder = new StringBuilder(RuleSyntax.Snake(_rule)).Append(':');
        for (var i = 0; i < _values.Count; i++)
        {
            if (i > 0)
                builder.Append(',');
            builder.Append(Quote(_values[i]));
        }
        return builder.ToString();
    }
}

/// <summary>Shared parts of <c>exists</c> and <c>unique</c>: the table, the column and extra conditions.</summary>
public abstract class DatabaseRule : Rule
{
    private protected DatabaseRule(string table, string column, Type? entity)
    {
        ArgumentException.ThrowIfNullOrEmpty(table);
        Table = table;
        Column = column;
        Entity = entity;
    }

    /// <summary>The table (or <c>connection.table</c>).</summary>
    public string Table { get; }

    /// <summary>The column; <c>NULL</c> means the attribute's name.</summary>
    public string Column { get; }

    /// <summary>The entity type whose table EF Core resolves, for <c>Rule.Unique&lt;T&gt;()</c>.</summary>
    public Type? Entity { get; }

    internal List<PresenceCondition> Conditions { get; } = [];

    private protected void AddCondition(PresenceCondition condition) => Conditions.Add(condition);
}

/// <summary><c>unique:table,column</c>.</summary>
public sealed class UniqueRule : DatabaseRule
{
    internal UniqueRule(string table, string column, Type? entity) : base(table, column, entity)
    {
    }

    /// <summary>The id of the row to leave out (the one being updated).</summary>
    public object? IgnoreId { get; private set; }

    /// <summary>The id column, <c>id</c> by default.</summary>
    public string IdColumn { get; private set; } = "id";

    /// <summary>Leaves out the row whose <paramref name="idColumn"/> is <paramref name="id"/>.</summary>
    public UniqueRule Ignore(object? id, string? idColumn = null)
    {
        IgnoreId = id;
        IdColumn = idColumn ?? "id";
        return this;
    }

    /// <summary>Only rows where <paramref name="column"/> equals <paramref name="value"/> (null: <c>IS NULL</c>).</summary>
    public UniqueRule Where(string column, object? value)
    {
        AddCondition(value is null ? new(column, PresenceOperator.Null, null) : new(column, PresenceOperator.Equal, Php.ToString(value)));
        return this;
    }

    public UniqueRule WhereNot(string column, object? value)
    {
        AddCondition(new(column, PresenceOperator.NotEqual, Php.ToString(value)));
        return this;
    }

    public UniqueRule WhereNull(string column)
    {
        AddCondition(new(column, PresenceOperator.Null, null));
        return this;
    }

    public UniqueRule WhereNotNull(string column)
    {
        AddCondition(new(column, PresenceOperator.NotNull, null));
        return this;
    }

    public UniqueRule WhereIn(string column, params IEnumerable<object?> values)
    {
        AddCondition(new(column, PresenceOperator.In, values.ToList()));
        return this;
    }

    public UniqueRule WhereNotIn(string column, params IEnumerable<object?> values)
    {
        AddCondition(new(column, PresenceOperator.NotIn, values.ToList()));
        return this;
    }

    /// <summary>Only rows not soft-deleted.</summary>
    public UniqueRule WithoutTrashed(string deletedAtColumn = "deleted_at") => WhereNull(deletedAtColumn);

    public UniqueRule OnlyTrashed(string deletedAtColumn = "deleted_at") => WhereNotNull(deletedAtColumn);

    internal override void Explode(RuleExplosion into) => into.AddObject(this);

    public override string ToString()
        => $"unique:{Table},{Column},{(IgnoreId is null ? "NULL" : Quote(IgnoreId))},{IdColumn}";
}

/// <summary><c>exists:table,column</c>.</summary>
public sealed class ExistsRule : DatabaseRule
{
    internal ExistsRule(string table, string column, Type? entity) : base(table, column, entity)
    {
    }

    public ExistsRule Where(string column, object? value)
    {
        AddCondition(value is null ? new(column, PresenceOperator.Null, null) : new(column, PresenceOperator.Equal, Php.ToString(value)));
        return this;
    }

    public ExistsRule WhereNot(string column, object? value)
    {
        AddCondition(new(column, PresenceOperator.NotEqual, Php.ToString(value)));
        return this;
    }

    public ExistsRule WhereNull(string column)
    {
        AddCondition(new(column, PresenceOperator.Null, null));
        return this;
    }

    public ExistsRule WhereNotNull(string column)
    {
        AddCondition(new(column, PresenceOperator.NotNull, null));
        return this;
    }

    public ExistsRule WhereIn(string column, params IEnumerable<object?> values)
    {
        AddCondition(new(column, PresenceOperator.In, values.ToList()));
        return this;
    }

    public ExistsRule WhereNotIn(string column, params IEnumerable<object?> values)
    {
        AddCondition(new(column, PresenceOperator.NotIn, values.ToList()));
        return this;
    }

    public ExistsRule WithoutTrashed(string deletedAtColumn = "deleted_at") => WhereNull(deletedAtColumn);

    public ExistsRule OnlyTrashed(string deletedAtColumn = "deleted_at") => WhereNotNull(deletedAtColumn);

    internal override void Explode(RuleExplosion into) => into.AddObject(this);

    public override string ToString() => $"exists:{Table},{Column}";
}

/// <summary>Base of rules that run as objects and report their own messages (Laravel's <c>Rule</c> contract).</summary>
public abstract class ObjectRule : Rule
{
    internal abstract bool Passes(Validator validator, string attribute, object? value, List<string> messages);

    internal virtual bool IsImplicit => false;

    internal override void Explode(RuleExplosion into) => into.AddObject(this);
}

/// <summary>Laravel's <c>Enum</c> rule for a .NET enum.</summary>
public sealed class EnumRule<TEnum> : ObjectRule where TEnum : struct, Enum
{
    private TEnum[] _only = [];
    private TEnum[] _except = [];

    /// <summary>Only these members pass.</summary>
    public EnumRule<TEnum> Only(params TEnum[] values)
    {
        _only = values;
        return this;
    }

    /// <summary>These members fail.</summary>
    public EnumRule<TEnum> Except(params TEnum[] values)
    {
        _except = values;
        return this;
    }

    internal override bool Passes(Validator validator, string attribute, object? value, List<string> messages)
    {
        if (TryFrom(value, out var member) && IsDesirable(member))
            return true;
        var message = validator.Messages.RawLine("validation.enum");
        messages.Add(message ?? "The selected :attribute is invalid.");
        return false;
    }

    private bool IsDesirable(TEnum value)
        => _only.Length > 0 ? System.Array.IndexOf(_only, value) >= 0 : System.Array.IndexOf(_except, value) < 0;

    private static bool TryFrom(object? value, out TEnum member)
    {
        member = default;
        switch (value)
        {
            case TEnum typed:
                member = typed;
                return System.Enum.IsDefined(typed);
            case string text:
                foreach (var name in System.Enum.GetNames<TEnum>())
                {
                    if (name == text || (name.Length > 0 && text.Length == name.Length && char.ToLowerInvariant(name[0]) == text[0] && string.CompareOrdinal(name, 1, text, 1, name.Length - 1) == 0))
                        return System.Enum.TryParse(name, out member);
                }
                // An int-backed enum's tryFrom coerces numeric strings ("1", " 1", "1.0", "1e0") and truncates.
                return Php.IsNumericString(text) && FromDouble(Php.ToDouble(text), out member);
            case long number:
                return FromNumber(number, out member);
            case int number:
                return FromNumber(number, out member);
            case double number:
                return FromDouble(number, out member);
            case bool flag:
                return FromNumber(flag ? 1 : 0, out member);
            default:
                return false;
        }
    }

    private static bool FromDouble(double number, out TEnum member)
    {
        member = default;
        return double.IsFinite(number) && Math.Abs(number) < 9.2e18 && FromNumber((long)Math.Truncate(number), out member);
    }

    private static bool FromNumber(long number, out TEnum member)
    {
        foreach (var candidate in System.Enum.GetValues<TEnum>())
        {
            if (Convert.ToInt64(candidate, CultureInfo.InvariantCulture) == number)
            {
                member = candidate;
                return true;
            }
        }
        member = default;
        return false;
    }
}

/// <summary>Laravel's <c>File</c> rule builder.</summary>
public sealed class FileRule : ObjectRule
{
    private readonly List<string> _types = [];
    private readonly List<string> _extensions = [];
    private readonly List<RuleItem> _custom = [];
    private double? _min;
    private double? _max;
    private string? _encoding;
    private static Func<FileRule>? s_defaults;

    /// <summary>Sets what <see cref="Default"/> returns (Laravel's <c>File::defaults</c>).</summary>
    public static void Defaults(Func<FileRule>? callback) => s_defaults = callback;

    /// <summary>The application's default file rule, or an unconstrained one (Laravel's <c>File::default()</c>).</summary>
    public static FileRule Default() => s_defaults?.Invoke() ?? new FileRule();

    /// <summary>Only these types: MIME types (<c>image/png</c>) or extensions (<c>pdf</c>, checked by content).</summary>
    public static FileRule Types(params IEnumerable<string> types)
    {
        var rule = new FileRule();
        rule._types.AddRange(types);
        return rule;
    }

    /// <summary>An image (<c>File::image()</c>).</summary>
    public static FileRule Image(bool allowSvg = false)
    {
        var rule = new FileRule();
        rule._custom.Add(allowSvg ? "image:allow_svg" : "image");
        return rule;
    }

    /// <summary>Only these client extensions (<c>extensions:...</c>).</summary>
    public FileRule Extensions(params IEnumerable<string> extensions)
    {
        _extensions.Clear();
        _extensions.AddRange(extensions);
        return this;
    }

    /// <summary>Exactly this size: kilobytes as a number, or a string with <c>kb</c>, <c>mb</c>, <c>gb</c> or <c>tb</c>.</summary>
    public FileRule Size(object size)
    {
        _min = _max = ToKilobytes(size);
        return this;
    }

    public FileRule Between(object min, object max)
    {
        _min = ToKilobytes(min);
        _max = ToKilobytes(max);
        return this;
    }

    public FileRule Min(object size)
    {
        _min = ToKilobytes(size);
        return this;
    }

    public FileRule Max(object size)
    {
        _max = ToKilobytes(size);
        return this;
    }

    /// <summary>The content must be valid in <paramref name="encoding"/>.</summary>
    public FileRule Encoding(string encoding)
    {
        _encoding = encoding;
        return this;
    }

    /// <summary>The image's dimensions (<c>File::image()->dimensions(...)</c>).</summary>
    public FileRule Dimensions(DimensionsRule dimensions)
    {
        _custom.Add(dimensions);
        return this;
    }

    /// <summary>More rules for the file.</summary>
    public FileRule Rules(params RuleItem[] rules)
    {
        _custom.AddRange(rules);
        return this;
    }

    private static double ToKilobytes(object size)
    {
        if (size is not string text)
            return Convert.ToDouble(size, CultureInfo.InvariantCulture);
        text = text.Trim().ToLowerInvariant();
        var number = LeadingNumber(text);
        var factor = text.EndsWith("kb", StringComparison.Ordinal) ? 1
            : text.EndsWith("mb", StringComparison.Ordinal) ? 1_000
            : text.EndsWith("gb", StringComparison.Ordinal) ? 1_000_000
            : text.EndsWith("tb", StringComparison.Ordinal) ? 1_000_000_000
            : throw new ArgumentException("Invalid file size suffix.", nameof(size));
        return Math.Round(number * factor, MidpointRounding.AwayFromZero);
    }

    // PHP's (float) cast: the longest numeric prefix.
    private static double LeadingNumber(string text)
    {
        var end = 0;
        while (end < text.Length && (char.IsAsciiDigit(text[end]) || text[end] is '.' or '-' or '+'))
            end++;
        return double.TryParse(text.AsSpan(0, end), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    internal RuleList BuildRules()
    {
        var items = new List<RuleItem> { "file" };
        var mimetypes = _types.Where(static t => t.Contains('/')).ToList();
        var mimes = _types.Where(static t => !t.Contains('/')).ToList();
        if (mimetypes.Count > 0)
            items.Add("mimetypes:" + string.Join(",", mimetypes));
        if (mimes.Count > 0)
            items.Add("mimes:" + string.Join(",", mimes));
        if (_extensions.Count > 0)
            items.Add("extensions:" + string.Join(",", _extensions.Select(static e => e.ToLowerInvariant())));
        string? size = (_min, _max) switch
        {
            (null, null) => null,
            (_, null) => "min:" + Php.FloatToString(_min!.Value),
            (null, _) => "max:" + Php.FloatToString(_max!.Value),
            _ when _min != _max => "between:" + Php.FloatToString(_min!.Value) + "," + Php.FloatToString(_max!.Value),
            _ => "size:" + Php.FloatToString(_min!.Value),
        };
        if (size is not null)
            items.Add(size);
        if (_encoding is not null)
            items.Add("encoding:" + _encoding);
        items.AddRange(_custom);
        return RuleList.Create(items.ToArray());
    }

    internal override bool Passes(Validator validator, string attribute, object? value, List<string> messages)
    {
        var inner = validator.CreateChild(new RuleSet { [attribute] = BuildRules() });
        if (!inner.Fails())
            return true;
        messages.AddRange(inner.Errors.All());
        return false;
    }
}

/// <summary><c>dimensions:...</c>.</summary>
public sealed class DimensionsRule : Rule
{
    private readonly List<KeyValuePair<string, string>> _constraints = [];

    private DimensionsRule Set(string key, object value)
    {
        var text = Php.ToString(value);
        for (var i = 0; i < _constraints.Count; i++)
        {
            if (_constraints[i].Key == key)
            {
                _constraints[i] = new(key, text);
                return this;
            }
        }
        _constraints.Add(new(key, text));
        return this;
    }

    public DimensionsRule Width(int value) => Set("width", value);
    public DimensionsRule Height(int value) => Set("height", value);
    public DimensionsRule MinWidth(int value) => Set("min_width", value);
    public DimensionsRule MinHeight(int value) => Set("min_height", value);
    public DimensionsRule MaxWidth(int value) => Set("max_width", value);
    public DimensionsRule MaxHeight(int value) => Set("max_height", value);

    /// <summary>The width divided by the height, as a number or <c>"3/2"</c>.</summary>
    public DimensionsRule Ratio(object value) => Set("ratio", value);
    public DimensionsRule MinRatio(object value) => Set("min_ratio", value);
    public DimensionsRule MaxRatio(object value) => Set("max_ratio", value);
    public DimensionsRule RatioBetween(object min, object max) => Set("min_ratio", min).Set("max_ratio", max);

    internal override void Explode(RuleExplosion into) => into.AddString(ToString());

    public override string ToString() => "dimensions:" + string.Join(",", _constraints.Select(static c => c.Key + "=" + c.Value));
}

/// <summary>Laravel's <c>Rule::date()</c> builder.</summary>
public sealed class DateRule : Rule
{
    private string? _format;
    private readonly List<string> _constraints = [];

    public DateRule Format(string format)
    {
        _format = format;
        return this;
    }

    public DateRule BeforeToday() => Before("today");
    public DateRule AfterToday() => After("today");
    public DateRule TodayOrBefore() => BeforeOrEqual("today");
    public DateRule TodayOrAfter() => AfterOrEqual("today");
    public DateRule Past() => Before("now");
    public DateRule Future() => After("now");
    public DateRule NowOrPast() => BeforeOrEqual("now");
    public DateRule NowOrFuture() => AfterOrEqual("now");
    public DateRule Before(object date) => Add("before:" + FormatDate(date));
    public DateRule After(object date) => Add("after:" + FormatDate(date));
    public DateRule BeforeOrEqual(object date) => Add("before_or_equal:" + FormatDate(date));
    public DateRule AfterOrEqual(object date) => Add("after_or_equal:" + FormatDate(date));
    public DateRule Between(object from, object to) => After(from).Before(to);
    public DateRule BetweenOrEqual(object from, object to) => AfterOrEqual(from).BeforeOrEqual(to);

    private DateRule Add(string rule)
    {
        _constraints.Add(rule);
        return this;
    }

    private string FormatDate(object date) => date switch
    {
        DateTimeOffset offset => Internal.PhpDate.Format(_format ?? "Y-m-d", offset),
        System.DateTime dateTime => Internal.PhpDate.Format(_format ?? "Y-m-d", new DateTimeOffset(System.DateTime.SpecifyKind(dateTime, DateTimeKind.Utc))),
        DateOnly dateOnly => Internal.PhpDate.Format(_format ?? "Y-m-d", new DateTimeOffset(dateOnly.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)),
        _ => Php.ToString(date),
    };

    internal override void Explode(RuleExplosion into) => into.AddPiped(ToString());

    public override string ToString()
        => string.Join("|", new[] { _format is null ? "date" : "date_format:" + _format }.Concat(_constraints));
}

/// <summary>Laravel's <c>Rule::numeric()</c> builder.</summary>
public sealed class NumericRule : Rule
{
    private readonly List<string> _constraints = ["numeric"];

    private NumericRule Add(string rule)
    {
        if (!_constraints.Contains(rule))
            _constraints.Add(rule);
        return this;
    }

    private static string N(double value) => Php.FloatToString(value);

    public NumericRule Between(double min, double max) => Add("between:" + N(min) + "," + N(max));
    public NumericRule Decimal(int min, int? max = null) => Add("decimal:" + min + (max is null ? string.Empty : "," + max));
    public NumericRule Different(string field) => Add("different:" + field);
    public NumericRule Digits(int length) => Integer().Add("digits:" + length);
    public NumericRule DigitsBetween(int min, int max) => Integer().Add("digits_between:" + min + "," + max);
    public NumericRule GreaterThan(string field) => Add("gt:" + field);
    public NumericRule GreaterThanOrEqualTo(string field) => Add("gte:" + field);
    public NumericRule Integer(bool strict = false) => Add(strict ? "integer:strict" : "integer");
    public NumericRule LessThan(string field) => Add("lt:" + field);
    public NumericRule LessThanOrEqualTo(string field) => Add("lte:" + field);
    public NumericRule Max(double value) => Add("max:" + N(value));
    public NumericRule MaxDigits(int value) => Add("max_digits:" + value);
    public NumericRule Min(double value) => Add("min:" + N(value));
    public NumericRule MinDigits(int value) => Add("min_digits:" + value);
    public NumericRule MultipleOf(double value) => Add("multiple_of:" + N(value));
    public NumericRule Same(string field) => Add("same:" + field);
    public NumericRule Exactly(int value) => Integer().Add("size:" + value);

    internal override void Explode(RuleExplosion into) => into.AddPiped(ToString());

    public override string ToString() => string.Join("|", _constraints);
}

/// <summary>Laravel's <c>Rule::string()</c> builder.</summary>
public sealed class StringConstraints : Rule
{
    private readonly List<string> _constraints = ["string"];

    private StringConstraints Add(string rule)
    {
        if (!_constraints.Contains(rule))
            _constraints.Add(rule);
        return this;
    }

    public StringConstraints Alpha(bool ascii = false) => Add(ascii ? "alpha:ascii" : "alpha");
    public StringConstraints AlphaDash(bool ascii = false) => Add(ascii ? "alpha_dash:ascii" : "alpha_dash");
    public StringConstraints AlphaNumeric(bool ascii = false) => Add(ascii ? "alpha_num:ascii" : "alpha_num");
    public StringConstraints Ascii() => Add("ascii");
    public StringConstraints Between(int min, int max) => Add("between:" + min + "," + max);
    public StringConstraints DoesntEndWith(params string[] values) => Add("doesnt_end_with:" + string.Join(",", values));
    public StringConstraints DoesntStartWith(params string[] values) => Add("doesnt_start_with:" + string.Join(",", values));
    public StringConstraints EndsWith(params string[] values) => Add("ends_with:" + string.Join(",", values));
    public StringConstraints Exactly(int value) => Add("size:" + value);
    public StringConstraints Lowercase() => Add("lowercase");
    public StringConstraints Max(int value) => Add("max:" + value);
    public StringConstraints Min(int value) => Add("min:" + value);
    public StringConstraints StartsWith(params string[] values) => Add("starts_with:" + string.Join(",", values));
    public StringConstraints Uppercase() => Add("uppercase");

    internal override void Explode(RuleExplosion into) => into.AddPiped(ToString());

    public override string ToString() => string.Join("|", _constraints);
}

/// <summary>Laravel's <c>Rule::email()</c> builder.</summary>
public sealed class EmailRule : ObjectRule
{
    private bool _rfc, _strict, _dns, _spoof, _filter, _filterUnicode;
    private readonly List<RuleItem> _custom = [];

    public EmailRule RfcCompliant(bool strict = false)
    {
        if (strict)
            _strict = true;
        else
            _rfc = true;
        return this;
    }

    public EmailRule Strict() => RfcCompliant(true);

    public EmailRule ValidateMxRecord()
    {
        _dns = true;
        return this;
    }

    public EmailRule PreventSpoofing()
    {
        _spoof = true;
        return this;
    }

    public EmailRule WithNativeValidation(bool allowUnicode = false)
    {
        if (allowUnicode)
            _filterUnicode = true;
        else
            _filter = true;
        return this;
    }

    public EmailRule Rules(params RuleItem[] rules)
    {
        _custom.AddRange(rules);
        return this;
    }

    internal RuleList BuildRules()
    {
        var modes = new List<string>();
        if (_rfc) modes.Add("rfc");
        if (_strict) modes.Add("strict");
        if (_dns) modes.Add("dns");
        if (_spoof) modes.Add("spoof");
        if (_filter) modes.Add("filter");
        if (_filterUnicode) modes.Add("filter_unicode");
        var items = new List<RuleItem> { modes.Count > 0 ? "email:" + string.Join(",", modes) : "email" };
        items.AddRange(_custom);
        return RuleList.Create(items.ToArray());
    }

    internal override bool Passes(Validator validator, string attribute, object? value, List<string> messages)
    {
        var inner = validator.CreateChild(new RuleSet { [attribute] = BuildRules() });
        if (!inner.Fails())
            return true;
        messages.AddRange(inner.Errors.All());
        return false;
    }
}

/// <summary>Laravel's <c>Password</c> rule.</summary>
public sealed class PasswordRule : ObjectRule
{
    private static Func<PasswordRule>? s_defaults;

    private int _min;
    private int? _max;
    private bool _required, _sometimes, _mixedCase, _letters, _numbers, _symbols, _uncompromised;
    private int _threshold;
    private readonly List<RuleItem> _custom = [];

    private PasswordRule(int min) => _min = Math.Max(min, 1);

    /// <summary>Sets the rule <c>Rule.Password</c> returns (Laravel's <c>Password::defaults(...)</c>).</summary>
    public static void Defaults(Func<PasswordRule> callback) => s_defaults = callback;

    /// <summary>The default rule: the one from <see cref="Defaults"/>, else at least 8 characters.</summary>
    public static PasswordRule Default() => s_defaults?.Invoke() ?? new PasswordRule(8);

    /// <summary>At least <paramref name="size"/> characters.</summary>
    public static PasswordRule Min(int size) => new(size);

    /// <summary>The default rule, also required.</summary>
    public static PasswordRule Required()
    {
        var rule = Default();
        rule._required = true;
        return rule;
    }

    /// <summary>The default rule, only when present.</summary>
    public static PasswordRule Sometimes()
    {
        var rule = Default();
        rule._sometimes = true;
        return rule;
    }

    public PasswordRule Max(int size)
    {
        _max = size;
        return this;
    }

    public PasswordRule MixedCase()
    {
        _mixedCase = true;
        return this;
    }

    public PasswordRule Letters()
    {
        _letters = true;
        return this;
    }

    public PasswordRule Numbers()
    {
        _numbers = true;
        return this;
    }

    public PasswordRule Symbols()
    {
        _symbols = true;
        return this;
    }

    /// <summary>Not seen in more than <paramref name="threshold"/> breaches; needs an <see cref="IUncompromisedVerifier"/> service.</summary>
    public PasswordRule Uncompromised(int threshold = 0)
    {
        _uncompromised = true;
        _threshold = threshold;
        return this;
    }

    public PasswordRule Rules(params RuleItem[] rules)
    {
        _custom.Clear();
        _custom.AddRange(rules);
        return this;
    }

    internal override bool IsImplicit => true;

    internal RuleList BuildRules()
    {
        var items = new List<RuleItem>();
        if (_required) items.Add("required");
        if (_sometimes) items.Add("sometimes");
        items.Add("string");
        items.Add("min:" + _min);
        if (_max is { } max && max != 0) items.Add("max:" + max);
        items.AddRange(_custom);
        return RuleList.Create(items.ToArray());
    }

    // preg_match('/(\p{Ll}+.*\p{Lu})|(\p{Lu}+.*\p{Ll})/u'): a lower-case and an upper-case letter on one line ('.'
    // stops at "\n"), in either order.
    private static bool HasMixedCase(string text)
    {
        bool lower = false, upper = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value == '\n')
            {
                lower = upper = false;
                continue;
            }
            var category = System.Text.Rune.GetUnicodeCategory(rune);
            lower |= category == System.Globalization.UnicodeCategory.LowercaseLetter;
            upper |= category == System.Globalization.UnicodeCategory.UppercaseLetter;
            if (lower && upper)
                return true;
        }
        return false;
    }

    private static bool HasCategory(string text, Func<System.Globalization.UnicodeCategory, bool> accept)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (accept(System.Text.Rune.GetUnicodeCategory(rune)))
                return true;
        }
        return false;
    }

    internal override bool Passes(Validator validator, string attribute, object? value, List<string> messages)
    {
        if (!_required && !_sometimes && !Internal.Arr.Has(validator.Data, attribute))
            return true;
        if (Validator.IsBlank(value) && !_required && validator.HasRule(attribute, "Nullable"))
            return true;
        var inner = validator.CreateChild(new RuleSet { [attribute] = BuildRules() });
        inner.After(v =>
        {
            if (value is not string text)
                return;
            // Laravel's /u patterns, as linear scans over code points (the mixed-case pattern backtracks on a long
            // password with one case only).
            if (_mixedCase && !HasMixedCase(text))
                v.AddFailure(attribute, "password.mixed");
            if (_letters && !HasCategory(text, static c => c is >= System.Globalization.UnicodeCategory.UppercaseLetter and <= System.Globalization.UnicodeCategory.OtherLetter))
                v.AddFailure(attribute, "password.letters");
            if (_symbols && !HasCategory(text, static c => c is >= System.Globalization.UnicodeCategory.SpaceSeparator and <= System.Globalization.UnicodeCategory.ParagraphSeparator
                    or >= System.Globalization.UnicodeCategory.ConnectorPunctuation and <= System.Globalization.UnicodeCategory.OtherSymbol))
                v.AddFailure(attribute, "password.symbols");
            if (_numbers && !HasCategory(text, static c => c is >= System.Globalization.UnicodeCategory.DecimalDigitNumber and <= System.Globalization.UnicodeCategory.OtherNumber))
                v.AddFailure(attribute, "password.numbers");
        });
        if (inner.Fails())
        {
            messages.AddRange(inner.Errors.All());
            return false;
        }
        if (_uncompromised)
        {
            var verifier = validator.GetService<IUncompromisedVerifier>()
                ?? throw new InvalidOperationException("Password.Uncompromised() needs an IUncompromisedVerifier service.");
            if (!verifier.Verify(Php.ToString(value), _threshold))
            {
                inner.AddFailure(attribute, "password.uncompromised");
                messages.AddRange(inner.Errors.All());
                return false;
            }
        }
        return true;
    }
}

/// <summary>Laravel's <c>Rule::anyOf</c>: the value passes one of several rule lists.</summary>
public sealed class AnyOfRule : ObjectRule
{
    private readonly RuleList[] _alternatives;

    internal AnyOfRule(RuleList[] alternatives) => _alternatives = alternatives;

    internal override bool Passes(Validator validator, string attribute, object? value, List<string> messages)
    {
        foreach (var alternative in _alternatives)
        {
            // Validator::make(isAssoc(wrap($value)) ? $value : [$value], [$rule]).
            var data = value is ValidationArray array && !array.IsList ? array : ValidationArray.List([value]);
            var inner = new Validator(data, new RuleSet { ["0"] = alternative }, validator.CustomMessages, validator.CustomAttributes, validator.Messages, validator.Services);
            if (inner.Passes())
                return true;
        }
        messages.Add(validator.Messages.RawLine("validation.any_of") ?? "The :attribute field is invalid.");
        return false;
    }
}

/// <summary>Laravel's closure rule.</summary>
internal sealed class ClosureRule(Action<string, object?, Action<string>> rule) : ValidationRule
{
    public override void Validate(string attribute, object? value, Action<string> fail) => rule(attribute, value, fail);
}

/// <summary>Laravel's <c>ConditionalRules</c> (<c>Rule::when</c>).</summary>
public sealed class ConditionalRule : Rule
{
    internal ConditionalRule(Func<ValidationInput, bool> condition, RuleList rules, RuleList defaultRules)
    {
        Condition = condition;
        Rules = rules;
        DefaultRules = defaultRules;
    }

    internal Func<ValidationInput, bool> Condition { get; }

    internal RuleList Rules { get; }

    internal RuleList DefaultRules { get; }

    // Resolved by the validator before rules are exploded (ValidationRuleParser::filterConditionalRules).
    internal override void Explode(RuleExplosion into) => throw new InvalidOperationException("Conditional rules are resolved before exploding.");
}

/// <summary>Laravel's <c>NestedRules</c> (<c>Rule::forEach</c>).</summary>
public sealed class ForEachRule : Rule
{
    internal ForEachRule(Func<object?, string, RuleList> callback) => Callback = callback;

    internal Func<object?, string, RuleList> Callback { get; }

    internal override void Explode(RuleExplosion into) => into.AddObject(this);
}

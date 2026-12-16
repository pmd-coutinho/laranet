using System.Collections;
using System.Runtime.CompilerServices;

namespace LaraNet.Core.Validation;

/// <summary>
/// The rules of a validation, by attribute, in order (Laravel's <c>rules()</c> array). Keys are dot paths with
/// <c>*</c> wildcards (<c>items.*.name</c>); a literal dot is written <c>\.</c>.
/// </summary>
/// <example>
/// <code>
/// public RuleSet Rules() => new()
/// {
///     ["title"] = "required|string|max:255",
///     ["tags"] = ["array", "max:5"],
///     ["tags.*"] = ["string", Rule.In("news", "blog")],
///     ["slug"] = ["required", Rule.Unique("posts", "slug").Ignore(Id)],
/// };
/// </code>
/// </example>
public sealed class RuleSet : IEnumerable<KeyValuePair<string, RuleList>>
{
    private readonly List<KeyValuePair<string, RuleList>> _rules = [];

    /// <summary>The number of attributes.</summary>
    public int Count => _rules.Count;

    /// <summary>The rules of <paramref name="attribute"/>; setting replaces them.</summary>
    public RuleList this[string attribute]
    {
        get
        {
            foreach (var (key, rules) in _rules)
            {
                if (key == attribute)
                    return rules;
            }
            throw new KeyNotFoundException($"No rules for '{attribute}'.");
        }
        set
        {
            ArgumentNullException.ThrowIfNull(attribute);
            ArgumentNullException.ThrowIfNull(value);
            for (var i = 0; i < _rules.Count; i++)
            {
                if (_rules[i].Key == attribute)
                {
                    _rules[i] = new(attribute, value);
                    return;
                }
            }
            _rules.Add(new(attribute, value));
        }
    }

    /// <summary>Adds the rules of <paramref name="attribute"/> (collection initializer).</summary>
    public void Add(string attribute, RuleList rules) => this[attribute] = rules;

    /// <summary>True when <paramref name="attribute"/> has rules.</summary>
    public bool ContainsKey(string attribute)
    {
        foreach (var (key, _) in _rules)
        {
            if (key == attribute)
                return true;
        }
        return false;
    }

    public IEnumerator<KeyValuePair<string, RuleList>> GetEnumerator() => _rules.GetEnumerator();

    /// <summary>The entries in order, read without an enumerator allocation.</summary>
    internal List<KeyValuePair<string, RuleList>> Entries => _rules;

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// The rules of one attribute: a pipe-separated string (<c>"required|max:255"</c>), a rule object
/// (<c>Rule.In(...)</c>), or a list of both (<c>["required", Rule.Unique("posts")]</c>).
/// </summary>
[CollectionBuilder(typeof(RuleList), nameof(Create))]
public sealed class RuleList : IEnumerable<RuleItem>
{
    private static readonly RuleItem[] None = [];
    private readonly RuleItem[] _items;

    private RuleList(RuleItem[] items, bool fromString = false)
    {
        _items = items;
        FromString = fromString;
    }

    /// <summary>True when the list came from one pipe-separated string, which is split on <c>|</c>.</summary>
    internal bool FromString { get; }

    /// <summary>The items, read without an enumerator allocation.</summary>
    internal ReadOnlySpan<RuleItem> ItemSpan => _items;

    /// <summary>The items as written.</summary>
    public IReadOnlyList<RuleItem> Items => _items;

    /// <summary>No rules.</summary>
    public static RuleList Empty { get; } = new(None);

    /// <summary>Collection expressions: <c>["required", Rule.In("a", "b")]</c>.</summary>
    public static RuleList Create(ReadOnlySpan<RuleItem> items) => new(items.ToArray());

    /// <summary>Rules from a pipe-separated string.</summary>
    public static implicit operator RuleList(string rules) => new([rules ?? throw new ArgumentNullException(nameof(rules))], fromString: true);

    /// <summary>A single rule object.</summary>
    public static implicit operator RuleList(Rule rule) => new([rule]);

    /// <summary>A list of items.</summary>
    public static implicit operator RuleList(RuleItem[] items) => new((RuleItem[])items.Clone());

    public IEnumerator<RuleItem> GetEnumerator() => ((IEnumerable<RuleItem>)_items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>One entry of a <see cref="RuleList"/>: a rule string (which may hold several rules separated by <c>|</c>) or a rule object.</summary>
public readonly struct RuleItem
{
    private RuleItem(object value) => Value = value;

    /// <summary>A <see cref="string"/> or a <see cref="Rule"/>.</summary>
    public object Value { get; }

    public static implicit operator RuleItem(string rule) => new(rule ?? throw new ArgumentNullException(nameof(rule)));

    public static implicit operator RuleItem(Rule rule) => new(rule ?? throw new ArgumentNullException(nameof(rule)));

    public override string ToString() => Value.ToString() ?? string.Empty;
}

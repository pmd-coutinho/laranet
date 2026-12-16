// Ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: Illuminate\Testing\Fluent\AssertableJson (its rules and failure messages).
// See THIRD-PARTY-NOTICES.md.
using System.Text.Json.Nodes;

namespace LaraNet.Testing.Json;

/// <summary>
/// Laravel's fluent JSON assertions (<c>Illuminate\Testing\Fluent\AssertableJson</c>), for
/// <c>response.AssertJson(json =&gt; json.Where("id", 1).Missing("password").Etc())</c>. Keys are dot paths.
/// </summary>
/// <remarks>
/// The rules are Laravel 12's (<c>Concerns/Interaction.php</c>, <c>Concerns/Has.php</c>):
/// <list type="bullet">
/// <item>A scope (<c>Has(key, fn)</c>, <c>First</c>, <c>Each</c>) can only be opened on an object or a list; anything
/// else fails with <c>Property [path] is not scopeable.</c></item>
/// <item>At the end of every scope, every key must have been checked unless <see cref="Etc"/> was called. A list's keys
/// are its indexes, so a scope that checks only <c>0</c> of a two-item list fails.</item>
/// <item>The root is checked only when it is an object (<c>TestResponse::assertJson</c> calls <c>interacted()</c> only
/// when <c>Arr::isAssoc</c>).</item>
/// <item><c>Count(key, n)</c> does not mark <c>key</c> as checked; <c>Has(key, n)</c> does.</item>
/// </list>
/// </remarks>
public abstract class AssertableJsonBase<TSelf> where TSelf : AssertableJsonBase<TSelf>
{
    private readonly JsonNode? _node;
    private readonly string? _path;
    private readonly HashSet<string> _interacted = new(StringComparer.Ordinal);
    private bool _etc;

    private protected AssertableJsonBase(JsonNode? node, string? path)
    {
        _node = node;
        _path = path;
    }

    private TSelf Self => (TSelf)this;

    /// <summary>The JSON in this scope.</summary>
    public JsonNode? Node => _node;

    // ---------------------------------------------------------------- has, missing, count

    /// <summary>Asserts that <paramref name="key"/> exists.</summary>
    public TSelf Has(string key)
    {
        Interact(key);
        Check.That(JsonPath.Has(_node, key), $"Property [{Dotted(key)}] does not exist.");
        return Self;
    }

    /// <summary>Asserts that the scope has <paramref name="count"/> items (Laravel's <c>has(3)</c> at the root).</summary>
    public TSelf Has(int count) => Count(count);

    /// <summary>Asserts that <paramref name="key"/> has <paramref name="count"/> items.</summary>
    public TSelf Has(string key, int count)
    {
        Has(key);
        return Count(key, count);
    }

    /// <summary>Asserts that <paramref name="key"/> exists and runs <paramref name="scope"/> on its value (Laravel's <c>has('key', fn)</c>).</summary>
    public TSelf Has(string key, Action<TSelf> scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        Has(key);
        return Scope(JsonPath.Get(_node, key), key, scope);
    }

    /// <summary>
    /// Asserts that <paramref name="key"/> has <paramref name="count"/> items and runs <paramref name="scope"/> on the
    /// first (Laravel's <c>has('key', 3, fn)</c>); the list's other items need not be checked.
    /// </summary>
    public TSelf Has(string key, int count, Action<TSelf> scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        Has(key, count);
        return Has(key, list => list.First(scope).Etc());
    }

    /// <summary>Asserts that every key exists (Laravel's <c>hasAll</c>).</summary>
    public TSelf HasAll(params string[] keys)
    {
        foreach (var key in keys)
            Has(key);
        return Self;
    }

    /// <summary>Asserts that at least one of the keys exists (Laravel's <c>hasAny</c>).</summary>
    public TSelf HasAny(params string[] keys)
    {
        foreach (var key in keys)
            Interact(key);
        Check.That(keys.Any(key => JsonPath.Has(_node, key)), $"None of properties [{string.Join(", ", keys.Select(Dotted))}] exist.");
        return Self;
    }

    /// <summary>Asserts that <paramref name="key"/> does not exist.</summary>
    public TSelf Missing(string key)
    {
        Check.That(!JsonPath.Has(_node, key), $"Property [{Dotted(key)}] was found while it was expected to be missing.");
        return Self;
    }

    /// <summary>Asserts that none of the keys exists (Laravel's <c>missingAll</c>).</summary>
    public TSelf MissingAll(params string[] keys)
    {
        foreach (var key in keys)
            Missing(key);
        return Self;
    }

    /// <summary>Asserts that the scope (an array or object) has <paramref name="count"/> items.</summary>
    public TSelf Count(int count)
    {
        var actual = Size(_node);
        Check.That(actual == count, $"{(_path is null ? "Root level" : $"Property [{_path}]")} does not have the expected size. Expected {count}, got {actual?.ToString() ?? "no array"}.");
        return Self;
    }

    /// <summary>Asserts that <paramref name="key"/> has <paramref name="count"/> items. As in Laravel, this does not mark the key as checked.</summary>
    public TSelf Count(string key, int count)
    {
        var actual = Size(JsonPath.Get(_node, key));
        Check.That(actual == count, $"Property [{Dotted(key)}] does not have the expected size. Expected {count}, got {actual?.ToString() ?? "no array"}.");
        return Self;
    }

    // ---------------------------------------------------------------- where

    /// <summary>Asserts that <paramref name="key"/> equals <paramref name="expected"/>: types must match, object key order does not.</summary>
    public TSelf Where(string key, JsonNode? expected)
    {
        Has(key);
        var actual = JsonPath.Get(_node, key);
        Check.That(JsonCompare.Equal(expected, actual), $"Property [{Dotted(key)}] does not match the expected value.\nExpected: {JsonPath.Show(expected)}\nActual: {JsonPath.Show(actual)}");
        return Self;
    }

    /// <summary>Asserts that <paramref name="key"/> passes <paramref name="predicate"/> (Laravel's <c>where($key, fn ...)</c>).</summary>
    public TSelf Where(string key, Func<JsonNode?, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        Has(key);
        var actual = JsonPath.Get(_node, key);
        Check.That(predicate(actual), $"Property [{Dotted(key)}] was marked as invalid using a closure. Actual: {JsonPath.Show(actual)}");
        return Self;
    }

    /// <summary>Asserts that <paramref name="key"/> exists and is null.</summary>
    public TSelf WhereNull(string key) => Where(key, (JsonNode?)null);

    /// <summary>Asserts that <paramref name="key"/> does not equal <paramref name="unexpected"/> (Laravel's <c>whereNot</c>).</summary>
    public TSelf WhereNot(string key, JsonNode? unexpected)
    {
        Has(key);
        var actual = JsonPath.Get(_node, key);
        Check.That(!JsonCompare.Equal(unexpected, actual), $"Property [{Dotted(key)}] contains a value that should be missing: {JsonPath.Show(unexpected)}");
        return Self;
    }

    /// <summary>Asserts every key and value (Laravel's <c>whereAll</c>).</summary>
    public TSelf WhereAll(IEnumerable<KeyValuePair<string, JsonNode?>> values)
    {
        foreach (var (key, value) in values)
            Where(key, value);
        return Self;
    }

    /// <summary>
    /// Asserts the type of <paramref name="key"/>: <c>string</c>, <c>integer</c>, <c>double</c>, <c>boolean</c>,
    /// <c>array</c> or <c>null</c>, several separated by <c>|</c> (Laravel's <c>whereType</c>).
    /// </summary>
    public TSelf WhereType(string key, string types)
    {
        Has(key);
        var actual = JsonPath.TypeOf(JsonPath.Get(_node, key));
        var allowed = types.Split('|', StringSplitOptions.TrimEntries);
        Check.That(allowed.Contains(actual), $"Property [{Dotted(key)}] is not of expected type [{types}]: it is [{actual}].");
        return Self;
    }

    /// <summary>Asserts the type of every key (Laravel's <c>whereAllType</c>).</summary>
    public TSelf WhereAllType(IEnumerable<KeyValuePair<string, string>> types)
    {
        foreach (var (key, type) in types)
            WhereType(key, type);
        return Self;
    }

    /// <summary>
    /// Asserts that the value at <paramref name="key"/> contains <paramref name="expected"/> (Laravel's
    /// <c>whereContains</c>): every item of <paramref name="expected"/> (or the value itself, when it is not a list) must
    /// be strictly equal to an item of the list or object at <paramref name="key"/>, or to the value there when it is
    /// not a list. As in Laravel, a string is not searched for a substring: <c>"Ada Lovelace"</c> does not contain
    /// <c>"Ada"</c>.
    /// </summary>
    public TSelf WhereContains(string key, JsonNode? expected)
    {
        Has(key);
        var actual = JsonPath.Get(_node, key);
        var haystack = actual switch
        {
            JsonArray array => array.ToList(),
            JsonObject obj => obj.Select(static p => p.Value).ToList(),
            _ => [actual],
        };
        var needles = expected is JsonArray list ? list.ToList() : [expected];
        var missing = needles.Where(n => !haystack.Any(item => JsonCompare.Equal(n, item, strict: true))).ToList();
        Check.That(missing.Count == 0, $"Property [{Dotted(key)}] does not contain [{string.Join(", ", missing.Select(JsonCompare.Canonical))}].");
        return Self;
    }

    // ---------------------------------------------------------------- scopes

    /// <summary>Runs <paramref name="scope"/> on the first item of this list or object (Laravel's <c>first</c>).</summary>
    public TSelf First(Action<TSelf> scope)
    {
        var items = Items(_node);
        Check.That(items.Count > 0, $"Cannot scope directly onto the first element of the {(_path is null ? "root level" : $"property [{_path}]")} because it is empty.");
        _interacted.Add(items[0].Key);
        return Scope(items[0].Value, items[0].Key, scope);
    }

    /// <summary>Runs <paramref name="scope"/> on every item of this list or object (Laravel's <c>each</c>).</summary>
    public TSelf Each(Action<TSelf> scope)
    {
        var items = Items(_node);
        Check.That(items.Count > 0, $"Cannot scope directly onto each element of the {(_path is null ? "root level" : $"property [{_path}]")} because it is empty.");
        foreach (var (key, value) in items)
        {
            _interacted.Add(key);
            Scope(value, key, scope);
        }
        return Self;
    }

    /// <summary>Allows keys this scope did not check (Laravel's <c>etc</c>).</summary>
    public TSelf Etc()
    {
        _etc = true;
        return Self;
    }

    /// <summary>
    /// Asserts that every key of this scope was checked (Laravel's <c>interacted</c>): an object's properties, or a
    /// list's indexes. Does nothing after <see cref="Etc"/>, or when the scope is not an object or a list.
    /// </summary>
    public void Interacted()
    {
        if (_etc)
            return;
        var keys = Items(_node).Select(static p => p.Key);
        var unchecked_ = keys.Where(key => !_interacted.Contains(key)).ToList();
        if (unchecked_.Count == 0)
            return;
        var where = _path is null ? "Unexpected properties were found on the root level." : $"Unexpected properties were found in scope [{_path}].";
        throw new AssertionFailedException($"{where} Not checked: [{string.Join(", ", unchecked_.Select(Join))}]. Check them, or call Etc() to allow properties the test does not check.");
    }

    /// <summary>Writes this scope's JSON to standard output (Laravel's <c>dump</c>).</summary>
    public TSelf Dump()
    {
        Console.WriteLine(JsonPath.Show(_node));
        return Self;
    }

    private TSelf Scope(JsonNode? node, string key, Action<TSelf> scope)
    {
        // Laravel: PHPUnit::assertIsArray($props, sprintf('Property [%s] is not scopeable.', $path)).
        Check.That(node is JsonObject or JsonArray, $"Property [{Join(key)}] is not scopeable.");
        var child = CreateScope(node, Join(key));
        scope(child);
        child.Interacted();
        return Self;
    }

    /// <summary>A nested scope of the same kind, as Laravel's <c>new static</c>.</summary>
    private protected abstract TSelf CreateScope(JsonNode? node, string path);

    private protected void Interact(string key) => _interacted.Add(key.Split('.')[0]);

    private string Dotted(string key) => Join(key);

    private protected string Join(string key) => _path is null ? key : $"{_path}.{key}";

    private static int? Size(JsonNode? node) => node switch
    {
        JsonArray array => array.Count,
        JsonObject obj => obj.Count,
        _ => null,
    };

    private static List<KeyValuePair<string, JsonNode?>> Items(JsonNode? node) => node switch
    {
        JsonArray array => array.Select((item, i) => new KeyValuePair<string, JsonNode?>(i.ToString(System.Globalization.CultureInfo.InvariantCulture), item)).ToList(),
        JsonObject obj => obj.ToList(),
        _ => [],
    };
}

/// <summary>
/// Laravel's fluent JSON assertions (<c>Illuminate\Testing\Fluent\AssertableJson</c>). See
/// <see cref="AssertableJsonBase{TSelf}"/> for the assertions.
/// </summary>
public sealed class AssertableJson : AssertableJsonBase<AssertableJson>
{
    internal AssertableJson(JsonNode? node, string? path = null) : base(node, path)
    {
    }

    /// <summary>Starts fluent assertions on a JSON document (Laravel's <c>AssertableJson::fromArray</c>).</summary>
    public static AssertableJson From(JsonNode? node) => new(node);

    /// <summary>Starts fluent assertions on a JSON string.</summary>
    public static AssertableJson From(string json) => new(JsonNode.Parse(json));

    private protected override AssertableJson CreateScope(JsonNode? node, string path) => new(node, path);
}

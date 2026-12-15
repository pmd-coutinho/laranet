using System.Collections;

namespace LaraNet.Core.Inertia;

/// <summary>
/// An ordered set of props: Laravel's props array. A value may be a plain value, an <see cref="InertiaProp"/>
/// (a closure, deferred, optional, merge, once, always or scroll prop), a nested <see cref="InertiaProps"/>, or an
/// <see cref="IInertiaProps"/> page model. Nested sets behave like PHP arrays: partial reloads select inside them with
/// dot paths (<c>auth.user</c>). A key with dots (<c>auth.user</c>) is set inside the nested set, as
/// <c>Arr::set</c> does. Adding a key that is already present replaces its value in place (<c>array_merge</c>).
/// </summary>
/// <example><code>
/// new InertiaProps
/// {
///     { "posts", posts },
///     { "stats", Inertia.Defer(() => stats.Load()) },
///     { "auth", new InertiaProps { { "user", user } } },
/// };
/// </code></example>
public sealed class InertiaProps : IEnumerable<KeyValuePair<string, object?>>
{
    private readonly List<KeyValuePair<string, object?>> _items = [];

    public int Count => _items.Count;

    /// <summary>Adds a plain value. Its JSON metadata is looked up for <typeparamref name="T"/>.</summary>
    public InertiaProps Add<T>(string key, T value)
    {
        Set(key, Wrap(value));
        return this;
    }

    /// <summary>Adds a closure, resolved only when the prop is included (Laravel's <c>fn () =&gt; ...</c>).</summary>
    public InertiaProps Add<T>(string key, Func<T> value)
    {
        Set(key, Inertia.Lazy(value));
        return this;
    }

    /// <summary>Adds an asynchronous closure, resolved only when the prop is included.</summary>
    public InertiaProps Add<T>(string key, Func<Task<T>> value)
    {
        Set(key, Inertia.Lazy(value));
        return this;
    }

    /// <summary>Adds an asynchronous closure that receives the request's cancellation token.</summary>
    public InertiaProps Add<T>(string key, Func<CancellationToken, Task<T>> value)
    {
        Set(key, Inertia.Lazy(value));
        return this;
    }

    /// <summary>Adds every prop of <paramref name="props"/>, replacing values with the same key.</summary>
    public InertiaProps Merge(InertiaProps props)
    {
        ArgumentNullException.ThrowIfNull(props);
        foreach (var item in props._items)
            Set(item.Key, item.Value);
        return this;
    }

    /// <summary>Adds every prop of a page model or prop group.</summary>
    public InertiaProps Merge(IInertiaProps props)
    {
        ArgumentNullException.ThrowIfNull(props);
        props.AddInertiaProps(this);
        return this;
    }

    /// <summary>True when the set has <paramref name="key"/> at its top level.</summary>
    public bool ContainsKey(string key) => IndexOf(key) >= 0;

    /// <summary>Removes a top-level key.</summary>
    public bool Remove(string key)
    {
        var index = IndexOf(key);
        if (index < 0)
            return false;
        _items.RemoveAt(index);
        return true;
    }

    /// <summary>The raw value of a top-level key: a <see cref="PlainValue"/>, a prop, a nested set or a page model.</summary>
    internal object? Get(string key) => IndexOf(key) is var index and >= 0 ? _items[index].Value : null;

    internal void Set(string key, object? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        var index = IndexOf(key);
        if (index >= 0)
            _items[index] = new(key, value);
        else
            _items.Add(new(key, value));
    }

    internal void ReplaceAt(int index, object? value) => _items[index] = new(_items[index].Key, value);

    internal int IndexOf(string key)
    {
        for (var i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].Key, key, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    internal List<KeyValuePair<string, object?>> Items => _items;

    internal static object? Wrap<T>(T value) => value switch
    {
        InertiaProp or InertiaProps or IInertiaProps or PlainValue => value,
        null => new PlainValue(null, typeof(T)),
        _ => new PlainValue(value, typeof(T) == typeof(object) ? value.GetType() : typeof(T)),
    };

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => _items.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>A plain value with the type its JSON metadata is found under.</summary>
internal sealed record PlainValue(object? Value, Type Type);

/// <summary>
/// A class whose public properties are props: a page model (<see cref="IInertiaPage"/>), the shared props, or a
/// nested group. The source generator implements it for classes marked <see cref="InertiaPageAttribute"/>,
/// <see cref="InertiaPropsAttribute"/> or <see cref="InertiaSharedPropsAttribute"/>, which must be <c>partial</c>.
/// A nested group behaves like a PHP array: partial reloads can select inside it with dot paths.
/// </summary>
public interface IInertiaProps
{
    /// <summary>Adds each property to <paramref name="props"/> under its JSON name.</summary>
    void AddInertiaProps(InertiaProps props);
}

/// <summary>A page model: its props and the name of the client page component it renders.</summary>
public interface IInertiaPage : IInertiaProps
{
    /// <summary>The page component, for example <c>Posts/Index</c>.</summary>
    string InertiaComponent { get; }
}

/// <summary>
/// Marks a page model: <c>[InertiaPage("Posts/Index")] public sealed partial record PostsIndexPage(...)</c>. The
/// generator implements <see cref="IInertiaPage"/> and writes the TypeScript type of the page's props.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class InertiaPageAttribute(string component) : Attribute
{
    public string Component { get; } = component;
}

/// <summary>Marks a nested prop group, whose properties partial reloads can select by dot path.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class InertiaPropsAttribute : Attribute;

/// <summary>Marks the shared props class: its TypeScript type becomes Inertia's <c>sharedPageProps</c>.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class InertiaSharedPropsAttribute : Attribute;

/// <summary>Marks the flash data class: its TypeScript type becomes Inertia's <c>flashDataType</c>. Types only.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class InertiaFlashDataAttribute : Attribute;

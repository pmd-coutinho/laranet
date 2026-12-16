namespace LaraNet.Core.Inertia;

/// <summary>
/// A prop with a resolution rule: a lazily resolved value (<see cref="Inertia.Lazy{T}(Func{T})"/>), an always prop,
/// an optional, deferred, merge, once or scroll prop. Create them with the <see cref="Inertia"/> factories, as
/// Laravel's <c>Inertia::defer()</c>, <c>Inertia::merge()</c> and so on, and combine behaviors with the fluent
/// methods in <see cref="InertiaPropExtensions"/> (<c>Inertia.Defer(...).Merge().Once()</c>).
/// </summary>
/// <remarks>
/// A prop instance describes how to resolve a value; it keeps no per-request state, so one may be shared by several
/// requests (a static shared prop). Its callback runs on each request that resolves it.
/// </remarks>
public abstract class InertiaProp
{
    private protected InertiaProp(InertiaPropKind kind) => Kind = kind;

    /// <summary>The prop's Laravel class: <c>AlwaysProp</c>, <c>OptionalProp</c>, <c>DeferProp</c>, ...</summary>
    public InertiaPropKind Kind { get; }

    /// <summary>The declared type of the value, used to find its JSON metadata.</summary>
    public abstract Type ValueType { get; }

    // Deferrable (DeferProp, ScrollProp)
    internal bool Deferred { get; set; }
    internal string? DeferGroup { get; set; }
    internal bool Rescue { get; set; }

    // Mergeable (DeferProp, MergeProp, ScrollProp)
    internal bool MergeEnabled { get; set; }
    internal bool DeepMergeEnabled { get; set; }
    internal bool AppendAtRoot { get; set; } = true;
    internal List<string>? AppendPaths { get; set; }
    internal List<string>? PrependPaths { get; set; }
    internal List<string>? MatchOnFields { get; set; }

    // Onceable (DeferProp, OptionalProp, MergeProp, OnceProp)
    internal bool OnceEnabled { get; set; }
    internal bool Refresh { get; set; }
    internal string? OnceKey { get; set; }
    internal TimeSpan? OnceTtl { get; set; }
    internal DateTimeOffset? OnceUntil { get; set; }

    // ScrollProp
    internal string ScrollWrapper { get; set; } = "data";

    // SupportsLiveUpdates (AlwaysProp, OptionalProp, DeferProp, OnceProp, LiveProp): see InertiaLive.
    internal List<LiveDeclaration>? LiveDeclarations { get; set; }
    internal int? LiveThrottle { get; set; }

    internal bool IsLive => LiveDeclarations is not null;

    internal bool SupportsLive => Kind is InertiaPropKind.Always or InertiaPropKind.Optional or InertiaPropKind.Defer or InertiaPropKind.Once or InertiaPropKind.Live;

    /// <summary>Never sent on a full visit: optional and deferred props (Laravel's <c>IgnoreFirstLoad</c>).</summary>
    internal bool IgnoresFirstLoad => Kind is InertiaPropKind.Optional or InertiaPropKind.Defer;

    internal bool IsDeferrable => Kind is InertiaPropKind.Defer or InertiaPropKind.Scroll;

    internal bool IsMergeable => Kind is InertiaPropKind.Defer or InertiaPropKind.Merge or InertiaPropKind.Scroll;

    internal bool IsOnceable => Kind is InertiaPropKind.Defer or InertiaPropKind.Optional or InertiaPropKind.Merge or InertiaPropKind.Once;

    internal bool IsRescuable => Kind == InertiaPropKind.Defer;

    /// <summary>A prop type in Laravel's sense: anything but a plain closure (<c>isPropType</c>).</summary>
    internal bool IsPropType => Kind != InertiaPropKind.Lazy;

    internal bool AppendsAtRoot => AppendAtRoot && MergesAtRoot;

    internal bool PrependsAtRoot => !AppendAtRoot && MergesAtRoot;

    private bool MergesAtRoot => AppendPaths is not { Count: > 0 } && PrependPaths is not { Count: > 0 };

    /// <summary>Runs the callback (or returns the value). Called once per request that resolves the prop.</summary>
    internal abstract ValueTask<object?> ResolveAsync(CancellationToken cancellationToken);

    /// <summary>The scroll metadata for <paramref name="value"/>, the resolved value of this scroll prop.</summary>
    internal virtual ScrollMetadata ScrollMetadataFor(object? value)
        => value is IInertiaScrollable scrollable
            ? scrollable.InertiaScrollMetadata
            : throw new InvalidOperationException(
                $"The value of a scroll prop must implement IInertiaScrollable (as ScrollPage<T> does), or pass a metadata callback to Inertia.Scroll. Got {value?.GetType().Name ?? "null"}.");

    /// <summary>The <c>expiresAt</c> of a once prop, in Unix milliseconds, or null without an expiry.</summary>
    internal long? ExpiresAt(TimeProvider time)
    {
        if (OnceUntil is { } until)
            return until.ToUnixTimeSeconds() * 1000;
        if (OnceTtl is { } ttl)
            return (time.GetUtcNow() + ttl).ToUnixTimeSeconds() * 1000;
        return null;
    }

    internal void Require(bool supported, string method)
    {
        if (!supported)
            throw new InvalidOperationException($"{method} is not supported on {Kind} props, as in the Laravel adapter.");
    }
}

/// <summary>The Laravel adapter class a prop corresponds to.</summary>
public enum InertiaPropKind
{
    /// <summary>A plain closure: resolved when the prop is included.</summary>
    Lazy,
    /// <summary><c>Inertia::always()</c>: included on every response, ignoring partial reload filters.</summary>
    Always,
    /// <summary><c>Inertia::optional()</c>: only when a partial reload asks for it.</summary>
    Optional,
    /// <summary><c>Inertia::defer()</c>: loaded by the client in a follow-up request.</summary>
    Defer,
    /// <summary><c>Inertia::merge()</c> / <c>deepMerge()</c>.</summary>
    Merge,
    /// <summary><c>Inertia::once()</c>: remembered by the client across pages.</summary>
    Once,
    /// <summary><c>Inertia::scroll()</c>: infinite scroll.</summary>
    Scroll,
    /// <summary><c>Inertia::live()</c>: a closure the client reloads when a broadcast event arrives.</summary>
    Live,
}

/// <summary>A prop whose value has type <typeparamref name="T"/>. The TypeScript type of the prop is <typeparamref name="T"/>.</summary>
public class InertiaProp<T> : InertiaProp
{
    private readonly Func<CancellationToken, ValueTask<T>>? _callback;
    private readonly T _value = default!;

    internal InertiaProp(InertiaPropKind kind, Func<CancellationToken, ValueTask<T>> callback)
        : base(kind) => _callback = callback;

    internal InertiaProp(InertiaPropKind kind, T value)
        : base(kind) => _value = value;

    internal Func<T, ScrollMetadata>? ScrollMetadataCallback { get; set; }

    public override Type ValueType => typeof(T);

    internal override async ValueTask<object?> ResolveAsync(CancellationToken cancellationToken)
        => _callback is null ? _value : await _callback(cancellationToken).ConfigureAwait(false);

    internal override ScrollMetadata ScrollMetadataFor(object? value)
        => ScrollMetadataCallback is { } callback && value is T typed ? callback(typed) : base.ScrollMetadataFor(value);
}

/// <summary>
/// A deferred prop (<c>Inertia::defer()</c>). It is absent from the first response, so its TypeScript property is
/// optional (<c>name?: T</c>).
/// </summary>
public sealed class DeferProp<T> : InertiaProp<T>
{
    internal DeferProp(Func<CancellationToken, ValueTask<T>> callback, string group, bool rescue)
        : base(InertiaPropKind.Defer, callback)
    {
        Deferred = true;
        DeferGroup = group;
        Rescue = rescue;
    }
}

/// <summary>
/// An optional prop (<c>Inertia::optional()</c>), sent only when a partial reload asks for it. Its TypeScript
/// property is optional (<c>name?: T</c>).
/// </summary>
public sealed class OptionalProp<T> : InertiaProp<T>
{
    internal OptionalProp(Func<CancellationToken, ValueTask<T>> callback)
        : base(InertiaPropKind.Optional, callback)
    {
    }
}

/// <summary>The pagination state of a scroll prop: <c>scrollProps[path]</c> in the page object.</summary>
/// <param name="PageName">The query parameter that selects the page, for example <c>page</c>.</param>
/// <param name="PreviousPage">The previous page (a number or a cursor string), or null on the first page.</param>
/// <param name="NextPage">The next page, or null on the last page.</param>
/// <param name="CurrentPage">The current page.</param>
public sealed record ScrollMetadata(string PageName, object? PreviousPage, object? NextPage, object? CurrentPage)
{
    /// <summary>Metadata for a numbered page, as Laravel's paginators give it.</summary>
    public static ScrollMetadata ForPage(int currentPage, bool hasMorePages, string pageName = "page")
        => new(pageName, currentPage > 1 ? currentPage - 1 : null, hasMorePages ? currentPage + 1 : null, currentPage);
}

/// <summary>A value that carries its own scroll metadata, like a Laravel paginator.</summary>
public interface IInertiaScrollable
{
    ScrollMetadata InertiaScrollMetadata { get; }
}

/// <summary>
/// One page of an infinite-scroll list: serialized as <c>{"data": [...]}</c>, the wrapper the client merges into.
/// Register <c>ScrollPage&lt;YourRow&gt;</c> in your JSON serializer context.
/// </summary>
public sealed record ScrollPage<T>(IReadOnlyList<T> Data, int CurrentPage, bool HasMorePages, string PageName = "page") : IInertiaScrollable
{
    [System.Text.Json.Serialization.JsonIgnore]
    public int CurrentPage { get; init; } = CurrentPage;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasMorePages { get; init; } = HasMorePages;

    [System.Text.Json.Serialization.JsonIgnore]
    public string PageName { get; init; } = PageName;

    [System.Text.Json.Serialization.JsonIgnore]
    public ScrollMetadata InertiaScrollMetadata => ScrollMetadata.ForPage(CurrentPage, HasMorePages, PageName);
}

/// <summary>The fluent modifiers of Laravel's prop classes. Each returns the prop it was called on.</summary>
public static class InertiaPropExtensions
{
    /// <summary>Appends the new value to the client's value on partial reloads (<c>-&gt;merge()</c>).</summary>
    public static TProp Merge<TProp>(this TProp prop) where TProp : InertiaProp
    {
        prop.Require(prop.IsMergeable, "Merge()");
        InertiaLive.RejectMergeOnLive(prop);
        prop.MergeEnabled = true;
        return prop;
    }

    /// <summary>Deep-merges the new value into the client's value (<c>-&gt;deepMerge()</c>).</summary>
    public static TProp DeepMerge<TProp>(this TProp prop) where TProp : InertiaProp
    {
        prop.Require(prop.IsMergeable, "DeepMerge()");
        InertiaLive.RejectMergeOnLive(prop);
        prop.DeepMergeEnabled = true;
        prop.MergeEnabled = true;
        return prop;
    }

    /// <summary>The fields that identify merged items (<c>-&gt;matchOn('id')</c>). Replaces earlier fields.</summary>
    public static TProp MatchOn<TProp>(this TProp prop, params string[] fields) where TProp : InertiaProp
    {
        prop.Require(prop.IsMergeable, "MatchOn()");
        prop.MatchOnFields = [.. fields];
        return prop;
    }

    /// <summary>Appends at the root (the default) or, with a path, at that nested array (<c>-&gt;append('data', 'id')</c>).</summary>
    public static TProp Append<TProp>(this TProp prop, string? path = null, string? matchOn = null) where TProp : InertiaProp
    {
        prop.Require(prop.IsMergeable, "Append()");
        if (path is null)
        {
            prop.AppendAtRoot = true;
            return prop;
        }
        (prop.AppendPaths ??= []).Add(path);
        if (matchOn is not null)
            (prop.MatchOnFields ??= []).Add($"{path}.{matchOn}");
        return prop;
    }

    /// <summary>Prepends at the root or, with a path, at that nested array (<c>-&gt;prepend()</c>).</summary>
    public static TProp Prepend<TProp>(this TProp prop, string? path = null, string? matchOn = null) where TProp : InertiaProp
    {
        prop.Require(prop.IsMergeable, "Prepend()");
        if (path is null)
        {
            prop.AppendAtRoot = false;
            return prop;
        }
        (prop.PrependPaths ??= []).Add(path);
        if (matchOn is not null)
            (prop.MatchOnFields ??= []).Add($"{path}.{matchOn}");
        return prop;
    }

    /// <summary>Resolves the prop once and lets the client remember it (<c>-&gt;once()</c>).</summary>
    public static TProp Once<TProp>(this TProp prop, string? key = null, TimeSpan? until = null) where TProp : InertiaProp
    {
        prop.Require(prop.IsOnceable, "Once()");
        prop.OnceEnabled = true;
        if (key is not null)
            prop.OnceKey = key;
        if (until is not null)
            prop.OnceTtl = until;
        return prop;
    }

    /// <summary>The key the client remembers a once prop under, when it differs from the prop's path (<c>-&gt;as()</c>).</summary>
    public static TProp As<TProp>(this TProp prop, string key) where TProp : InertiaProp
    {
        prop.Require(prop.IsOnceable, "As()");
        ArgumentException.ThrowIfNullOrEmpty(key);
        prop.OnceKey = key;
        return prop;
    }

    /// <summary>Makes a once prop expire after <paramref name="ttl"/> (<c>-&gt;until()</c>).</summary>
    public static TProp Until<TProp>(this TProp prop, TimeSpan ttl) where TProp : InertiaProp
    {
        prop.Require(prop.IsOnceable, "Until()");
        prop.OnceTtl = ttl;
        prop.OnceUntil = null;
        return prop;
    }

    /// <summary>Makes a once prop expire at <paramref name="at"/> (<c>-&gt;until($date)</c>).</summary>
    public static TProp Until<TProp>(this TProp prop, DateTimeOffset at) where TProp : InertiaProp
    {
        prop.Require(prop.IsOnceable, "Until()");
        prop.OnceUntil = at;
        prop.OnceTtl = null;
        return prop;
    }

    /// <summary>Sends a once prop even when the client already has it (<c>-&gt;fresh()</c>).</summary>
    public static TProp Fresh<TProp>(this TProp prop, bool fresh = true) where TProp : InertiaProp
    {
        prop.Require(prop.IsOnceable, "Fresh()");
        prop.Refresh = fresh;
        return prop;
    }

    /// <summary>Loads a scroll prop in a follow-up request (<c>-&gt;defer()</c>).</summary>
    public static TProp Defer<TProp>(this TProp prop, string? group = null) where TProp : InertiaProp
    {
        prop.Require(prop.IsDeferrable, "Defer()");
        prop.Deferred = true;
        prop.DeferGroup = group;
        return prop;
    }
}

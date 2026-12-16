// Ported from inertia-laravel (inertiajs/inertia-laravel), MIT License, Copyright (c) Jonathan Reinink: PropsResolver.
// See THIRD-PARTY-NOTICES.md.
using LaraNet.Core.Http;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Inertia;

/// <summary>
/// Resolves a page's props for one request: a port of the Laravel adapter's <c>PropsResolver</c>. Partial reload
/// filters and first-visit exclusions are applied before a prop's callback runs, so an excluded prop never runs its
/// query. Nested <see cref="InertiaProps"/> and <see cref="IInertiaProps"/> groups are walked like PHP arrays (dot
/// paths select inside them); a value a callback returns is sent whole (Laravel: "a prop that a closure resolves in
/// full").
/// </summary>
internal sealed class PropsResolver
{
    private readonly Request _request;
    private readonly InertiaOptions _options;
    private readonly ILogger? _logger;
    private readonly bool _isPartial;
    private readonly bool _isInertia;
    private readonly string[]? _only;
    private readonly string[]? _except;
    private readonly string[] _resetProps;
    private readonly string[] _loadedOnceProps;
    private readonly bool _prependIntent;

    public PropsResolver(Request request, string component, InertiaOptions options, ILogger? logger)
    {
        _request = request;
        _options = options;
        _logger = logger;
        _isPartial = request.Header(InertiaHeaders.PartialComponent) == component;
        _isInertia = !string.IsNullOrEmpty(request.Header(InertiaHeaders.Inertia));
        _only = ParseHeader(InertiaHeaders.PartialOnly);
        _except = ParseHeader(InertiaHeaders.PartialExcept);
        _resetProps = ParseHeader(InertiaHeaders.Reset) ?? [];
        _loadedOnceProps = ParseHeader(InertiaHeaders.ExceptOnceProps) ?? [];
        _prependIntent = request.Header(InertiaHeaders.InfiniteScrollMergeIntent) == "prepend";
    }

    public PageMetadata Metadata { get; } = new();

    private CancellationToken Aborted => _request.Aborted;

    public async ValueTask<ResolvedProps> ResolveAsync(InertiaProps shared, InertiaProps props)
    {
        var merged = new InertiaProps();
        merged.Merge(ResolveSharedProps(shared));
        merged.Merge(props);
        await UnpackDotPropsAsync(merged).ConfigureAwait(false);
        return await ResolvePropsAsync(merged, string.Empty, parentWasResolved: false).ConfigureAwait(false);
    }

    private InertiaProps ResolveSharedProps(InertiaProps shared)
    {
        if (!_options.ExposeSharedPropKeys)
            return shared;
        foreach (var (key, _) in shared)
        {
            var dot = key.IndexOf('.');
            var top = dot >= 0 ? key[..dot] : key;
            if (!Metadata.SharedProps.Contains(top))
                Metadata.SharedProps.Add(top);
        }
        return shared;
    }

    private async ValueTask<ResolvedProps> ResolvePropsAsync(InertiaProps props, string prefix, bool parentWasResolved)
    {
        var result = new ResolvedProps();
        foreach (var (key, original) in props.Items.ToArray())
        {
            var path = prefix.Length == 0 ? key : prefix + "." + key;
            var prop = original;

            // Partial requests include only the props that match the requested paths. Always props and the
            // children of already-resolved values bypass this filter.
            if (!ShouldIncludeInPartialResponse(prop, path, parentWasResolved))
                continue;

            // First visits skip deferred and optional props (and once props the client has) before they resolve.
            if (!_isPartial && ExcludeFromInitialResponse(prop, path))
                continue;

            var (value, rescued) = await ResolveValueAsync(prop, path).ConfigureAwait(false);
            if (rescued)
            {
                if (!Metadata.RescuedProps.Contains(path))
                    Metadata.RescuedProps.Add(path);
                continue;
            }

            // A callback may return a prop type: unwrap it one more level, so it takes part in filtering and metadata.
            if (!ReferenceEquals(value, prop) && value is InertiaProp { IsPropType: true } returned)
            {
                prop = returned;
                if (!_isPartial && ExcludeFromInitialResponse(prop, path))
                    continue;
                (value, rescued) = await ResolveValueAsync(prop, path).ConfigureAwait(false);
                if (rescued)
                {
                    if (!Metadata.RescuedProps.Contains(path))
                        Metadata.RescuedProps.Add(path);
                    continue;
                }
            }

            CollectMetadata(prop, path, value, parentWasResolved);

            if (value is InertiaProps nested)
            {
                // A value that was not itself an array (a callback that returned one) is sent whole.
                var wasArray = prop is InertiaProps or IInertiaProps;
                result.Set(key, await ResolvePropsAsync(nested, path, parentWasResolved || !wasArray).ConfigureAwait(false));
            }
            else
            {
                result.Set(key, value as ResolvedLeaf ?? new ResolvedLeaf(value, typeof(object)));
            }
        }
        return result;
    }

    private bool ShouldIncludeInPartialResponse(object? prop, string path, bool parentWasResolved)
    {
        if (!_isPartial || BypassesPartialFiltering(prop, parentWasResolved))
            return true;
        return PathMatchesPartialRequest(path);
    }

    private static bool BypassesPartialFiltering(object? prop, bool parentWasResolved)
        => prop is InertiaProp { Kind: InertiaPropKind.Always } || parentWasResolved;

    private bool PathMatchesPartialRequest(string path)
    {
        if (_only is not null && !MatchesOnly(path) && !LeadsToOnly(path))
            return false;
        if (_except is not null && MatchesExcept(path))
            return false;
        return true;
    }

    private bool ExcludeFromInitialResponse(object? value, string path)
    {
        if (value is not InertiaProp prop)
            return false;

        // Excluding a prop from the initial response never removes its live listeners.
        if (prop.IsLive)
            CollectLiveMetadata(path, prop, parentWasResolved: false);

        if (prop.IgnoresFirstLoad)
            return ExcludeIgnoredProp(prop, path);

        if (prop.IsDeferrable && prop.Deferred)
        {
            Metadata.AddDeferred(prop.DeferGroup ?? "default", path);
            if (prop.IsMergeable && prop.MergeEnabled)
                CollectMergeableMetadata(path, prop);
            return true;
        }

        if (_isInertia && WasAlreadyLoadedByClient(prop, path))
        {
            CollectOnceMetadata(path, prop);
            return true;
        }

        return false;
    }

    private bool ExcludeIgnoredProp(InertiaProp prop, string path)
    {
        if (prop.IsDeferrable && prop.Deferred && !WasAlreadyLoadedByClient(prop, path))
            Metadata.AddDeferred(prop.DeferGroup ?? "default", path);
        if (prop.IsMergeable && prop.MergeEnabled)
            CollectMergeableMetadata(path, prop);
        if (prop.IsOnceable && prop.OnceEnabled)
            CollectOnceMetadata(path, prop);
        return true;
    }

    private bool WasAlreadyLoadedByClient(InertiaProp prop, string path)
        => prop.IsOnceable
            && prop.OnceEnabled
            && !prop.Refresh
            && Array.IndexOf(_loadedOnceProps, prop.OnceKey ?? path) >= 0;

    /// <summary>The value of <paramref name="value"/>: the callback's result, or the plain value. Rescued failures return (null, true).</summary>
    private async ValueTask<(object? Value, bool Rescued)> ResolveValueAsync(object? value, string path)
    {
        var rescue = value is InertiaProp { IsRescuable: true, Rescue: true };
        try
        {
            switch (value)
            {
                case InertiaProp prop:
                {
                    var resolved = await prop.ResolveAsync(Aborted).ConfigureAwait(false);
                    return (Normalize(resolved, prop.ValueType), false);
                }
                case IInertiaProps group:
                {
                    var expanded = new InertiaProps();
                    group.AddInertiaProps(expanded);
                    return (expanded, false);
                }
                case PlainValue plain:
                    return (Normalize(plain.Value, plain.Type), false);
                default:
                    return (value, false);
            }
        }
        catch (Exception error) when (rescue && error is not OperationCanceledException)
        {
            if (_logger is not null)
                _logger.LogError(error, "Inertia rescued deferred prop {Path}", path);
            else
                Console.Error.WriteLine($"Inertia rescued deferred prop {path}: {error}");
            return (null, true);
        }
    }

    /// <summary>A resolved value: nested sets stay sets (walked further), page models become sets, anything else a leaf.</summary>
    private static object? Normalize(object? value, Type declared) => value switch
    {
        InertiaProps or InertiaProp => value,
        IInertiaProps group => Expand(group),
        PlainValue plain => new ResolvedLeaf(plain.Value, plain.Type),
        _ => new ResolvedLeaf(value, declared),
    };

    private static InertiaProps Expand(IInertiaProps group)
    {
        var props = new InertiaProps();
        group.AddInertiaProps(props);
        return props;
    }

    private void CollectMetadata(object? value, string path, object? resolved, bool parentWasResolved)
    {
        if (value is not InertiaProp prop)
            return;
        if (prop.IsLive)
            CollectLiveMetadata(path, prop, parentWasResolved);
        if (prop.IsMergeable && prop.MergeEnabled)
            CollectMergeableMetadata(path, prop);
        if (prop.Kind == InertiaPropKind.Scroll)
        {
            var leaf = resolved is ResolvedLeaf l ? l.Value : resolved;
            Metadata.SetScroll(path, prop.ScrollMetadataFor(leaf), Array.IndexOf(_resetProps, path) >= 0);
        }
        if (prop.IsOnceable && prop.OnceEnabled)
            CollectOnceMetadata(path, prop);
    }

    private void CollectMergeableMetadata(string path, InertiaProp prop)
    {
        if (Array.IndexOf(_resetProps, path) >= 0)
            return;
        if (_isPartial && !IsIncludedInPartialMetadata(path))
            return;

        // A scroll prop merges at its wrapper, appending or prepending by the client's merge intent
        // (ScrollProp::configureMergeIntent). It is computed here, not stored on the prop, which may be shared.
        List<string>? appends = prop.AppendPaths;
        List<string>? prepends = prop.PrependPaths;
        if (prop.Kind == InertiaPropKind.Scroll)
        {
            if (_prependIntent)
                prepends = [.. prepends ?? [], prop.ScrollWrapper];
            else
                appends = [.. appends ?? [], prop.ScrollWrapper];
        }
        var atRoot = appends is not { Count: > 0 } && prepends is not { Count: > 0 };

        if (prop.DeepMergeEnabled)
            Metadata.DeepMergeProps.Add(path);
        else if (atRoot && prop.AppendAtRoot)
            Metadata.MergeProps.Add(path);
        else if (atRoot)
            Metadata.PrependProps.Add(path);
        else
        {
            foreach (var append in appends ?? [])
                Metadata.MergeProps.Add($"{path}.{append}");
            foreach (var prepend in prepends ?? [])
                Metadata.PrependProps.Add($"{path}.{prepend}");
        }

        foreach (var field in prop.MatchOnFields ?? [])
            Metadata.MatchPropsOn.Add($"{path}.{field}");
    }

    private void CollectOnceMetadata(string path, InertiaProp prop)
    {
        if (!prop.IsOnceable || !prop.OnceEnabled)
            return;
        if (_isPartial && !IsIncludedInPartialMetadata(path))
            return;
        Metadata.SetOnce(prop.OnceKey ?? path, path, prop.ExpiresAt(_options.Time));
    }

    /// <summary>
    /// <c>collectLiveMetadata</c>: on every response, so a partial reload refreshes the listeners of the props it
    /// reloads; props that bypass the partial filter (always props, children of resolved values) always do.
    /// </summary>
    private void CollectLiveMetadata(string path, InertiaProp prop, bool parentWasResolved)
    {
        if (_isPartial && !BypassesPartialFiltering(prop, parentWasResolved) && !IsIncludedInPartialMetadata(path))
            return;
        Metadata.SetLive(path, InertiaLive.Listeners(prop), prop.LiveThrottle);
    }

    /// <summary>
    /// <c>resolveBroadcastProps</c>: every prop resolves regardless of its kind; nested sets are walked; a rescued
    /// prop is left out rather than broadcasting null over what the client has. Dot keys stay flat.
    /// </summary>
    public async ValueTask<ResolvedProps> ResolveBroadcastPropsAsync(InertiaProps props, CancellationToken cancellationToken, string prefix = "")
    {
        var result = new ResolvedProps();
        foreach (var (key, original) in props.Items.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = prefix.Length == 0 ? key : prefix + "." + key;
            var (value, rescued) = await ResolveValueAsync(original, path).ConfigureAwait(false);
            if (!rescued && !ReferenceEquals(value, original) && value is InertiaProp { IsPropType: true } returned)
                (value, rescued) = await ResolveValueAsync(returned, path).ConfigureAwait(false);
            if (rescued)
                continue;
            if (value is InertiaProps nested)
                result.Set(key, await ResolveBroadcastPropsAsync(nested, cancellationToken, path).ConfigureAwait(false));
            else
                result.Set(key, value as ResolvedLeaf ?? new ResolvedLeaf(value, typeof(object)));
        }
        return result;
    }

    private bool IsIncludedInPartialMetadata(string path)
    {
        if (_only is not null && !MatchesOnly(path))
            return false;
        if (_except is not null && MatchesExcept(path))
            return false;
        return true;
    }

    private bool MatchesOnly(string path)
    {
        foreach (var only in _only!)
        {
            if (IsSameOrDescendant(path, only))
                return true;
        }
        return false;
    }

    private bool LeadsToOnly(string path)
    {
        foreach (var only in _only!)
        {
            if (only.StartsWith(path + ".", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private bool MatchesExcept(string path)
    {
        foreach (var except in _except!)
        {
            if (IsSameOrDescendant(path, except))
                return true;
        }
        return false;
    }

    private static bool IsSameOrDescendant(string path, string parent)
        => path == parent || path.StartsWith(parent + ".", StringComparison.Ordinal);

    /// <summary>
    /// Laravel's <c>unpackDotProps</c>: a top-level key such as <c>auth.user</c> is set inside the nested <c>auth</c>
    /// set. A closure value runs now; closures on the path run to reach the set they return.
    /// </summary>
    private async ValueTask UnpackDotPropsAsync(InertiaProps props)
    {
        foreach (var (key, raw) in props.Items.ToArray())
        {
            if (!key.Contains('.'))
                continue;

            var value = raw;
            if (value is InertiaProp { Kind: InertiaPropKind.Lazy } closure)
                value = await closure.ResolveAsync(Aborted).ConfigureAwait(false) is var resolved && resolved is InertiaProps or IInertiaProps or InertiaProp
                    ? resolved
                    : new PlainValue(resolved, closure.ValueType);
            if (value is IInertiaProps group)
                value = Expand(group);

            props.Remove(key);
            var segments = key.Split('.');
            var current = props;
            for (var i = 0; i < segments.Length - 1; i++)
            {
                var index = current.IndexOf(segments[i]);
                var existing = index >= 0 ? current.Items[index].Value : null;
                if (existing is InertiaProp { Kind: InertiaPropKind.Lazy } lazy)
                    existing = await lazy.ResolveAsync(Aborted).ConfigureAwait(false);
                if (existing is IInertiaProps nestedGroup)
                    existing = Expand(nestedGroup);
                if (existing is not InertiaProps next)
                {
                    // Arr::set replaces a missing or non-array segment with an empty array.
                    next = new InertiaProps();
                }
                current.Set(segments[i], next);
                current = next;
            }
            current.Set(segments[^1], value);
        }
    }

    private string[]? ParseHeader(string name)
    {
        // PHP's array_filter(explode(',', $header)): empty entries dropped, no trimming.
        if (_request.Header(name) is not { Length: > 0 } header)
            return null;
        var parts = header.Split(',').Where(static p => p.Length > 0 && p != "0").ToArray();
        return parts.Length > 0 ? parts : null;
    }
}

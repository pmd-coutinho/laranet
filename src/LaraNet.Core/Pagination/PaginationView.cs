using System.Collections.Concurrent;
using System.ComponentModel;
using LaraNet.Core.Localization;
using LaraNet.Core.Views;

namespace LaraNet.Core.Pagination;

/// <summary>
/// The model of the pagination views (<c>Views/vendor/pagination/*.blade.html</c>): what Laravel's views read from
/// <c>$paginator</c> and <c>$elements</c>, and the translation lines in the paginator's language. Publish a view by
/// adding one with the same name and <c>@model(LaraNet.Core.Pagination.PaginationView)</c> to the app.
/// </summary>
public sealed class PaginationView
{
    private readonly PaginatorBase _paginator;
    private readonly Lang _lang;

    internal PaginationView(PaginatorBase paginator, Lang lang)
    {
        _paginator = paginator;
        _lang = lang;
    }

    /// <summary>The paginator.</summary>
    public IPaginator Paginator => _paginator;

    /// <summary>Whether there is more than one page.</summary>
    public bool HasPages => _paginator.HasPages();

    /// <summary>Whether this is the first page.</summary>
    public bool OnFirstPage => _paginator.OnFirstPage();

    /// <summary>Whether this is the last page.</summary>
    public bool OnLastPage => _paginator.OnLastPage();

    /// <summary>Whether there is a page after this one.</summary>
    public bool HasMorePages => _paginator.HasMorePages();

    /// <summary>The URL of the previous page, or null.</summary>
    public string? PreviousPageUrl => ((IPaginator)_paginator).PreviousPageUrl;

    /// <summary>The URL of the next page, or null.</summary>
    public string? NextPageUrl => ((IPaginator)_paginator).NextPageUrl;

    /// <summary>The number of items on this page.</summary>
    public int Count => _paginator.Count;

    /// <summary>The current page; 0 for a cursor paginator.</summary>
    public int CurrentPage { get; init; }

    /// <summary>The last page of a length-aware paginator; 0 for the others.</summary>
    public int LastPage { get; init; }

    /// <summary>The total of a length-aware paginator; 0 for the others.</summary>
    public long Total { get; init; }

    /// <summary>The number of the first item on the page, or null.</summary>
    public long? FirstItem { get; init; }

    /// <summary>The number of the last item on the page, or null.</summary>
    public long? LastItem { get; init; }

    /// <summary>Whether the paginator knows the total.</summary>
    public bool IsLengthAware { get; init; }

    /// <summary>The page bar of a length-aware paginator (Laravel's <c>$elements</c>); empty for the others.</summary>
    public IReadOnlyList<PaginationElement> Elements { get; init; } = [];

    /// <summary>
    /// A translation line in the paginator's language (Laravel's <c>__()</c> in the views): a key with no line is
    /// returned as it is, so <c>Trans("Showing")</c> is <c>Showing</c> unless the app's <c>lang/*.json</c> translates it.
    /// </summary>
    public string Trans(string key, params ReadOnlySpan<(string Name, object? Value)> replace) => _lang.Get(key, replace);
}

/// <summary>
/// One element of the page bar: a range of pages with their URLs, or a separator (<c>...</c>). Laravel's
/// <c>$elements</c> holds arrays of pages and strings.
/// </summary>
public sealed class PaginationElement
{
    private PaginationElement(string? separator, IReadOnlyList<KeyValuePair<int, string>> pages)
    {
        Separator = separator;
        Pages = pages;
    }

    internal static PaginationElement ForSeparator(string text) => new(text, []);

    internal static PaginationElement ForPages(IReadOnlyList<KeyValuePair<int, string>> pages) => new(null, pages);

    /// <summary>Whether this is a separator (Laravel's <c>is_string($element)</c>).</summary>
    public bool IsSeparator => Separator is not null;

    /// <summary>Whether this is a range of pages (Laravel's <c>is_array($element)</c>).</summary>
    public bool IsPages => Separator is null;

    /// <summary>The separator's text, or null.</summary>
    public string? Separator { get; }

    /// <summary>The pages and their URLs, in order; empty for a separator.</summary>
    public IReadOnlyList<KeyValuePair<int, string>> Pages { get; }
}

/// <summary>
/// The pagination views compiled into the app, by name. Generated code registers each
/// <c>Views/vendor/pagination/*.blade.html</c> view whose model is <see cref="PaginationView"/>: the ones LaraNet.Core
/// ships (Laravel's Tailwind and Bootstrap views) and the app's own, which replace them.
/// </summary>
public static class PaginationViews
{
    private static readonly ConcurrentDictionary<string, Func<PaginationView, Template>> s_views = new(StringComparer.Ordinal);

    /// <summary>Called by generated code.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void Register(string viewName, Func<PaginationView, Template> factory)
    {
        ArgumentNullException.ThrowIfNull(viewName);
        ArgumentNullException.ThrowIfNull(factory);
        s_views[viewName] = factory;
    }

    /// <summary>Whether a view with this name (<c>vendor.pagination.tailwind</c> or <c>pagination::tailwind</c>) is compiled.</summary>
    public static bool Has(string viewName) => s_views.ContainsKey(Pagination.Paginator.ViewName(viewName));

    internal static Template Create(string viewName, PaginationView model)
    {
        if (s_views.TryGetValue(viewName, out var factory))
            return factory(model);
        throw new InvalidOperationException(
            $"No pagination view '{viewName}' was compiled. The views ship with LaraNet.Core as a package (its build files add them); " +
            $"a view of your own goes in Views/{viewName.Replace('.', '/')}.blade.html with @model(LaraNet.Core.Pagination.PaginationView).");
    }
}

// Links(): renders the view where it is written, into the running template's output, or to a string.
internal sealed class PaginationLinks(string viewName, PaginationView model) : HtmlContent
{
    // Laravel's PhpEngine returns ltrim() of every rendered view, so links() never starts with the indentation
    // of the view's first element. The same characters as PHP's ltrim.
    private static readonly char[] PhpWhitespace = [' ', '\t', '\n', '\r', '\0', '\v'];

    internal override void WriteTo(HtmlWriter writer) => writer.WriteRaw(Render(viewName, model));

    public override string ToString() => Render(viewName, model);

    internal static string Render(string viewName, PaginationView model) =>
        ViewRenderer.RenderToString(PaginationViews.Create(viewName, model)).TrimStart(PhpWhitespace);
}

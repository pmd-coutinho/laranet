// Ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: Illuminate\Pagination (AbstractPaginator, LengthAwarePaginator, Paginator,
// AbstractCursorPaginator, CursorPaginator, UrlWindow).
// See THIRD-PARTY-NOTICES.md.
using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Views;

namespace LaraNet.Core.Pagination;

/// <summary>
/// Laravel's pagination defaults and request resolvers (<c>Illuminate\Pagination\Paginator</c>'s static members): the
/// views <c>Links()</c> renders, and how the current page, cursor, path and query string are read from a request.
/// </summary>
public static class Paginator
{
    /// <summary>Laravel's <c>Model::$perPage</c>: the page size when none is given.</summary>
    public const int DefaultPerPage = 15;

    private static string s_defaultView = "pagination::tailwind";
    private static string s_defaultSimpleView = "pagination::simple-tailwind";

    /// <summary>The view of a length-aware paginator's <c>Links()</c> (Laravel's <c>$defaultView</c>).</summary>
    public static string DefaultView
    {
        get => Volatile.Read(ref s_defaultView);
        set => Volatile.Write(ref s_defaultView, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>The view of a simple or cursor paginator's <c>Links()</c> (Laravel's <c>$defaultSimpleView</c>).</summary>
    public static string DefaultSimpleView
    {
        get => Volatile.Read(ref s_defaultSimpleView);
        set => Volatile.Write(ref s_defaultSimpleView, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>Tailwind views, the default.</summary>
    public static void UseTailwind() => SetViews("pagination::tailwind", "pagination::simple-tailwind");

    /// <summary>Bootstrap 4 views.</summary>
    public static void UseBootstrap() => UseBootstrapFour();

    /// <summary>Bootstrap 3 views (<c>pagination::default</c>).</summary>
    public static void UseBootstrapThree() => SetViews("pagination::default", "pagination::simple-default");

    /// <summary>Bootstrap 4 views.</summary>
    public static void UseBootstrapFour() => SetViews("pagination::bootstrap-4", "pagination::simple-bootstrap-4");

    /// <summary>Bootstrap 5 views.</summary>
    public static void UseBootstrapFive() => SetViews("pagination::bootstrap-5", "pagination::simple-bootstrap-5");

    private static void SetViews(string view, string simpleView)
    {
        DefaultView = view;
        DefaultSimpleView = simpleView;
    }

    /// <summary>
    /// The page the request asks for, Laravel's page resolver: the query value of <paramref name="pageName"/> (the last
    /// one when it repeats, as PHP reads a query string) when it is an integer of 1 or more as PHP's
    /// <c>FILTER_VALIDATE_INT</c> reads it (surrounding whitespace and a sign allowed, no leading zero), else 1.
    /// </summary>
    public static int ResolveCurrentPage(Request? request, string pageName = "page")
    {
        ArgumentNullException.ThrowIfNull(pageName);
        if (request is null)
            return 1;
        var values = request.QueryValues(pageName);
        return values.Count == 0 ? 1 : ParsePage(values[values.Count - 1]);
    }

    /// <summary>A page value read as Laravel reads it: a valid integer of 1 or more, else 1.</summary>
    public static int ParsePage(string? value)
        => TryParsePhpInt(value, out var page) && page >= 1 ? (int)Math.Min(page, int.MaxValue) : 1;

    /// <summary>
    /// The cursor the request carries in <paramref name="cursorName"/>, or null when there is none. A value that is not
    /// a cursor throws <see cref="InvalidCursorException"/>, which the kernel answers with a 400: a cursor is user input.
    /// (Laravel ignores a cursor it cannot decode and returns the first page; see the decision record.)
    /// </summary>
    public static Cursor? ResolveCurrentCursor(Request? request, string cursorName = "cursor")
    {
        ArgumentNullException.ThrowIfNull(cursorName);
        if (request is null)
            return null;
        var values = request.QueryValues(cursorName);
        if (values.Count == 0)
            return null;
        var value = values[values.Count - 1];
        return string.IsNullOrEmpty(value) ? null : Cursor.Decode(value);
    }

    /// <summary>
    /// Laravel's <c>$request-&gt;url()</c>: the scheme, host and path of the request, without the query string or a
    /// trailing slash. The scheme and host are the ones the web group resolved (trusted proxies), else the request's.
    /// Without a request it is <c>/</c>.
    /// </summary>
    public static string ResolveCurrentPath(Request? request)
    {
        if (request is null)
            return "/";
        string scheme;
        string host;
        if (request.WebState is { Host: { Length: > 0 } stateHost } state)
        {
            scheme = state.Scheme;
            host = stateHost;
        }
        else
        {
            // M25: a trusted proxy's scheme and host (TrustProxies), else the connection's.
            scheme = RequestUrlExtensions.OriginScheme(request);
            host = RequestUrlExtensions.OriginHost(request) ?? (request.Raw?.Host.HasValue == true ? request.Raw.Host.Value! : "localhost");
        }
        var path = request.Raw is { } raw ? request.BaseUrl() + raw.Path.ToUriComponent() : request.Path;
        if (path.EndsWith('/'))
            path = path.TrimEnd('/');
        if (path.Length == 0 && host.EndsWith('/'))
            host = host.TrimEnd('/');
        return string.Concat(scheme, "://", host, path);
    }

    /// <summary>Laravel's query string resolver: the request's query, parsed as PHP's <c>parse_str</c> parses it.</summary>
    public static PhpArray ResolveQueryString(Request? request)
        => request is null ? new PhpArray() : PhpArray.ParseQueryString(request.RawQueryString);

    // PHP's filter_var($v, FILTER_VALIDATE_INT): optional surrounding whitespace, an optional sign, no leading zeros.
    internal static bool TryParsePhpInt(string? value, out long result)
    {
        result = 0;
        if (value is null)
            return false;
        var span = value.AsSpan().Trim(" \t\n\r\v\0");
        if (span.IsEmpty)
            return false;
        var negative = false;
        if (span[0] is '+' or '-')
        {
            negative = span[0] == '-';
            span = span[1..];
        }
        if (span.IsEmpty || (span.Length > 1 && span[0] == '0'))
            return false;
        foreach (var c in span)
        {
            if (c is < '0' or > '9')
                return false;
        }
        if (!long.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            return false;
        result = negative ? -parsed : parsed;
        return true;
    }

    internal static string ViewName(string view)
    {
        ArgumentNullException.ThrowIfNull(view);
        const string Namespace = "pagination::";
        return view.StartsWith(Namespace, StringComparison.Ordinal) ? "vendor.pagination." + view[Namespace.Length..] : view;
    }
}

/// <summary>Options of a paginator, Laravel's <c>$options</c> array.</summary>
public sealed class PaginatorOptions
{
    /// <summary>The base URL of page links (Laravel's <c>path</c>). A trailing slash is removed.</summary>
    public string Path { get; init; } = "/";

    /// <summary>The query parameter of the page (<c>pageName</c>) or cursor (<c>cursorName</c>).</summary>
    public string? PageName { get; init; }

    /// <summary>The fragment added to every link.</summary>
    public string? Fragment { get; init; }

    /// <summary>Query parameters added to every link.</summary>
    public IEnumerable<KeyValuePair<string, object?>>? Query { get; init; }

    /// <summary>The language of the link labels and views; the request's locale when built from a request.</summary>
    public Lang Lang { get; init; }

    /// <summary>The query string (without <c>?</c>) that <c>WithQueryString()</c> adds to the links: the request's.</summary>
    public string? QueryString { get; init; }

    /// <summary>The path, query string and locale of <paramref name="request"/>, as Laravel's builder passes them.</summary>
    public static PaginatorOptions For(Request? request, string? pageName = null)
        => request is null
            ? new() { PageName = pageName }
            : new() { Path = Paginator.ResolveCurrentPath(request), PageName = pageName, Lang = request.Lang(), QueryString = request.RawQueryString };
}

/// <summary>
/// What every paginator has, so code and views can work with any of them: Laravel's <c>Paginator</c> contract.
/// </summary>
public interface IPaginator
{
    /// <summary>The number of items per page.</summary>
    int PerPage { get; }

    /// <summary>The base URL of the links.</summary>
    string Path { get; }

    /// <summary>The URL of the next page, or null.</summary>
    string? NextPageUrl { get; }

    /// <summary>The URL of the previous page, or null.</summary>
    string? PreviousPageUrl { get; }

    /// <summary>The number of items on this page.</summary>
    int Count { get; }

    /// <summary>Whether this page has no items.</summary>
    bool IsEmpty { get; }

    /// <summary>Whether there is more than one page.</summary>
    bool HasPages();

    /// <summary>Whether there is a page after this one.</summary>
    bool HasMorePages();

    /// <summary>Whether this is the first page.</summary>
    bool OnFirstPage();

    /// <summary>Whether this is the last page.</summary>
    bool OnLastPage();

    /// <summary>The pagination links, rendered with <paramref name="view"/> or the default view.</summary>
    HtmlContent Links(string? view = null);
}

/// <summary>A paginator that knows the total: Laravel's <c>LengthAwarePaginator</c> contract.</summary>
public interface ILengthAwarePaginator : IPaginator
{
    /// <summary>The current page.</summary>
    int CurrentPage { get; }

    /// <summary>The last page.</summary>
    int LastPage { get; }

    /// <summary>The total number of items.</summary>
    long Total { get; }

    /// <summary>The URL of <paramref name="page"/>.</summary>
    string Url(int page);
}

/// <summary>
/// The state every paginator shares: links (path, query, fragment), the language of labels, and rendering. Use one
/// of <see cref="LengthAwarePaginator{T}"/>, <see cref="Paginator{T}"/> and <see cref="CursorPaginator{T}"/>.
/// </summary>
public abstract class PaginatorBase : IPaginator, Inertia.IInertiaScrollable
{
    /// <summary>
    /// The scroll metadata of an Inertia scroll prop, as Inertia's <c>ScrollMetadata::fromPaginator</c> reads it: the
    /// page name and the previous, next and current pages (numbers, or encoded cursors).
    /// </summary>
    Inertia.ScrollMetadata Inertia.IInertiaScrollable.InertiaScrollMetadata => ScrollMetadataCore();

    private protected abstract Inertia.ScrollMetadata ScrollMetadataCore();

    private protected PhpArray? QueryParameters;
    private protected string? FragmentValue;
    private protected string PathValue = "/";
    private protected string Name;

    private protected PaginatorBase(int perPage, PaginatorOptions? options, string defaultName)
    {
        if (perPage < 1)
            throw new ArgumentOutOfRangeException(nameof(perPage), perPage, "A paginator needs at least one item per page.");
        PerPageValue = perPage;
        Name = options?.PageName ?? defaultName;
        if (options is not null)
        {
            PathValue = options.Path ?? "/";
            FragmentValue = options.Fragment;
            LangValue = options.Lang;
            if (options.Query is { } query)
            {
                foreach (var (key, value) in query)
                    AddQuery(key, PhpArray.FromValue(value));
            }
        }
        // Laravel's constructors trim the path; withPath() later does not.
        if (PathValue != "/" && PathValue.EndsWith('/'))
            PathValue = PathValue.TrimEnd('/');
    }

    private protected PaginatorBase(PaginatorBase other)
    {
        PerPageValue = other.PerPageValue;
        Name = other.Name;
        PathValue = other.PathValue;
        FragmentValue = other.FragmentValue;
        LangValue = other.LangValue;
        QueryParameters = other.QueryParameters is { Count: > 0 } qp ? qp.Clone() : null;
        SourceQuery = other.SourceQuery;
    }

    private protected int PerPageValue;
    private protected Lang LangValue;
    // The query string of the request the paginator was built for (PaginatorOptions.QueryString).
    private protected string? SourceQuery;

    private protected void CopyState(PaginatorBase other)
    {
        Name = other.Name;
        PathValue = other.PathValue;
        FragmentValue = other.FragmentValue;
        LangValue = other.LangValue;
        QueryParameters = other.QueryParameters is { Count: > 0 } qp ? qp.Clone() : null;
        SourceQuery = other.SourceQuery;
    }

    /// <inheritdoc/>
    [JsonIgnore]
    int IPaginator.PerPage => PerPageValue;

    /// <inheritdoc/>
    [JsonIgnore]
    string IPaginator.Path => PathValue;

    /// <inheritdoc/>
    [JsonIgnore]
    string? IPaginator.NextPageUrl => NextUrl();

    /// <inheritdoc/>
    [JsonIgnore]
    string? IPaginator.PreviousPageUrl => PreviousUrl();

    /// <summary>The number of items on this page.</summary>
    [JsonIgnore]
    public abstract int Count { get; }

    /// <summary>Whether this page has no items.</summary>
    [JsonIgnore]
    public bool IsEmpty => Count == 0;

    /// <summary>Whether this page has items.</summary>
    [JsonIgnore]
    public bool IsNotEmpty => Count > 0;

    /// <summary>The language of the link labels and views.</summary>
    [JsonIgnore]
    public Lang Lang => LangValue;

    /// <summary>The fragment added to every link, or null (Laravel's <c>fragment()</c> getter).</summary>
    public string? GetFragment() => FragmentValue;

    /// <summary>The query parameters added to every link.</summary>
    public PhpArray GetQuery() => QueryParameters is { Count: > 0 } qp ? qp.Clone() : new PhpArray();

    /// <inheritdoc/>
    public abstract bool HasPages();

    /// <inheritdoc/>
    public abstract bool HasMorePages();

    /// <inheritdoc/>
    public abstract bool OnFirstPage();

    /// <inheritdoc/>
    public bool OnLastPage() => !HasMorePages();

    private protected abstract string? NextUrl();

    private protected abstract string? PreviousUrl();

    private protected abstract string DefaultLinksView { get; }

    /// <summary>
    /// The pagination links (Laravel's <c>links()</c> and <c>render()</c>): <paramref name="view"/>, or the default view,
    /// rendered with this paginator. Write it with <c>{{ Model.Posts.Links() }}</c>. Views are the ones under
    /// <c>Views/vendor/pagination/</c> whose model is <see cref="PaginationView"/>; <c>pagination::bootstrap-5</c> names
    /// <c>vendor.pagination.bootstrap-5</c>.
    /// </summary>
    public HtmlContent Links(string? view = null) => new PaginationLinks(Paginator.ViewName(view ?? DefaultLinksView), CreateView());

    /// <summary>The links rendered to a string (Laravel's <c>toHtml()</c>).</summary>
    public string ToHtml(string? view = null) => PaginationLinks.Render(Paginator.ViewName(view ?? DefaultLinksView), CreateView());

    /// <summary>The model the links views receive.</summary>
    public abstract PaginationView CreateView();

    private static bool IsUnreservedUrlToken(string value)
    {
        foreach (var c in value)
        {
            if (c is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_' or '.' or '~'))
                return false;
        }
        return true;
    }

    private protected string BuildPageUrl(int page)
    {
        if ((QueryParameters is null || QueryParameters.Count == 0) && IsUnreservedUrlToken(Name))
        {
            var sep = PathValue.Contains('?') ? '&' : '?';
            return string.IsNullOrEmpty(FragmentValue)
                ? string.Create(CultureInfo.InvariantCulture, $"{PathValue}{sep}{Name}={page}")
                : string.Create(CultureInfo.InvariantCulture, $"{PathValue}{sep}{Name}={page}#{FragmentValue}");
        }
        return BuildUrl((long)page);
    }

    private protected string BuildStringUrl(string? value)
    {
        if ((QueryParameters is null || QueryParameters.Count == 0) && IsUnreservedUrlToken(Name) && (value is null || IsUnreservedUrlToken(value)))
        {
            var sep = PathValue.Contains('?') ? "&" : "?";
            if (value is null)
            {
                return string.IsNullOrEmpty(FragmentValue)
                    ? string.Concat(PathValue, sep)
                    : string.Concat(PathValue, sep, "#", FragmentValue);
            }
            return string.IsNullOrEmpty(FragmentValue)
                ? string.Concat(PathValue, sep, Name, "=", value)
                : string.Concat(PathValue, sep, Name, "=", value, "#", FragmentValue);
        }
        return BuildUrl(value);
    }

    // Laravel's array_merge($this->query, [$name => $value]) and Arr::query (RFC 3986), then the fragment.
    private protected string BuildUrl(object? value)
    {
        PhpArray parameters;
        var hasQuery = QueryParameters is { Count: > 0 };
        if (value is null)
        {
            parameters = hasQuery ? QueryParameters!.Clone() : new PhpArray();
        }
        else
        {
            parameters = new PhpArray();
            parameters.Set(Name, value);
            if (hasQuery)
                parameters = QueryParameters!.Merge(parameters);
        }
        var builder = new StringBuilder(PathValue.Length + 32);
        builder.Append(PathValue).Append(PathValue.Contains('?') ? '&' : '?').Append(parameters.BuildQuery());
        if (!string.IsNullOrEmpty(FragmentValue))
            builder.Append('#').Append(FragmentValue);
        return builder.ToString();
    }

    private protected void AddQuery(object key, object? value)
    {
        if (key is string name && name == Name)
            return;
        (QueryParameters ??= new PhpArray()).Set(key, value);
    }

    private protected void AppendQuery(string key, object? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        AddQuery(key, PhpArray.FromValue(value));
    }

    private protected void AppendQuery(IEnumerable<KeyValuePair<string, object?>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (var (key, value) in values)
            AddQuery(key, PhpArray.FromValue(value));
    }

    private protected void AppendQuery(PhpArray values)
    {
        foreach (var (key, value) in values)
            AddQuery(key, value);
    }

    /// <summary>The pagination JSON with <paramref name="values"/> added to the URLs' query, leaving the paginator as it was.</summary>
    internal JsonObject ToPaginationArrayWithQuery(PhpArray values)
    {
        var saved = QueryParameters;
        QueryParameters = saved is { Count: > 0 } ? saved.Clone() : null;
        try
        {
            AppendQuery(values);
            return ToPaginationArray();
        }
        finally
        {
            QueryParameters = saved;
        }
    }

    /// <inheritdoc cref="ToPaginationArrayWithQuery(PhpArray)"/>
    internal JsonObject ToPaginationArrayWithQuery(IEnumerable<KeyValuePair<string, object?>> values)
    {
        var saved = QueryParameters;
        QueryParameters = saved is { Count: > 0 } ? saved.Clone() : null;
        try
        {
            AppendQuery(values);
            return ToPaginationArray();
        }
        finally
        {
            QueryParameters = saved;
        }
    }

    /// <summary>The <c>links</c> and <c>meta</c> of a paginated API resource: the JSON of the paginator without its items.</summary>
    internal abstract JsonObject ToPaginationArray();

    /// <summary>The items, untyped, for resource collections.</summary>
    internal abstract IEnumerable UntypedItems { get; }

    private protected static JsonNode? Str(string? value) => value is null ? null : JsonValue.Create(value);
}

/// <summary>Fluent members shared by the three paginators; each returns the paginator itself, as Laravel's do.</summary>
public abstract class AbstractPaginator<T, TSelf> : PaginatorBase where TSelf : AbstractPaginator<T, TSelf>
{
    private protected IReadOnlyList<T> ItemsValue;

    private protected AbstractPaginator(IReadOnlyList<T> items, int perPage, PaginatorOptions? options, string defaultName)
        : base(perPage, options, defaultName)
    {
        ItemsValue = items ?? throw new ArgumentNullException(nameof(items));
        SourceQuery = options?.QueryString;
    }

    private protected AbstractPaginator(IReadOnlyList<T> items, PaginatorBase other) : base(other)
    {
        ItemsValue = items;
    }

    /// <inheritdoc/>
    [JsonIgnore]
    public override int Count => ItemsValue.Count;

    /// <summary>The items of this page, for <c>foreach</c>.</summary>
    public IEnumerator<T> GetEnumerator() => ItemsValue.GetEnumerator();

    /// <summary>The item at <paramref name="index"/> on this page.</summary>
    public T this[int index] => ItemsValue[index];

    internal override IEnumerable UntypedItems => ItemsValue;

    /// <summary>
    /// Adds a query parameter to every link (<c>appends('sort', 'votes')</c>). The page parameter itself is ignored, and
    /// a null value is left out of the links, as PHP's <c>http_build_query</c> leaves it out.
    /// </summary>
    public TSelf Appends(string key, object? value)
    {
        AppendQuery(key, value);
        return (TSelf)this;
    }

    /// <summary>Adds several query parameters to every link (<c>appends([...])</c>). Values may be arrays or dictionaries.</summary>
    public TSelf Appends(IEnumerable<KeyValuePair<string, object?>> values)
    {
        AppendQuery(values);
        return (TSelf)this;
    }

    /// <summary>Adds the current request's whole query string to every link (<c>withQueryString()</c>).</summary>
    public TSelf WithQueryString(Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        AppendQuery(Paginator.ResolveQueryString(request));
        return (TSelf)this;
    }

    /// <summary>
    /// Adds the query string of the request the paginator was built for (<see cref="PaginatorOptions.QueryString"/>,
    /// set by <c>PaginateAsync</c> and <see cref="PaginatorOptions.For"/>) to every link (<c>withQueryString()</c>).
    /// </summary>
    public TSelf WithQueryString()
    {
        if (SourceQuery is { } query)
            AppendQuery(PhpArray.ParseQueryString(query));
        return (TSelf)this;
    }


    /// <summary>Adds <c>#fragment</c> to every link (<c>fragment('results')</c>).</summary>
    public TSelf Fragment(string? fragment)
    {
        FragmentValue = fragment;
        return (TSelf)this;
    }

    /// <summary>Sets the base URL of the links (<c>withPath()</c>). Unlike the constructor, a trailing slash is kept.</summary>
    public TSelf WithPath(string path)
    {
        PathValue = path ?? throw new ArgumentNullException(nameof(path));
        return (TSelf)this;
    }

    /// <summary>The same as <see cref="WithPath"/> (<c>setPath()</c>).</summary>
    public TSelf SetPath(string path) => WithPath(path);
}

/// <summary>
/// Laravel's <c>LengthAwarePaginator</c>: one page of items with the total, from <c>PaginateAsync</c>. Serialized as JSON
/// it is Laravel's paginator JSON (<c>current_page</c>, <c>data</c>, ..., <c>total</c>). Register
/// <c>LengthAwarePaginator&lt;YourItem&gt;</c> in your <c>JsonSerializerContext</c> for source-generated JSON.
/// </summary>
public sealed class LengthAwarePaginator<T> : AbstractPaginator<T, LengthAwarePaginator<T>>, ILengthAwarePaginator
{
    private int _onEachSide = 3;

    /// <summary>
    /// Creates a page. <paramref name="currentPage"/> below 1 is page 1, as Laravel's <c>isValidPageNumber</c> makes it;
    /// a page past the last one is kept (it has no items).
    /// </summary>
    public LengthAwarePaginator(IReadOnlyList<T> items, long total, int perPage, int currentPage = 1, PaginatorOptions? options = null)
        : base(items, perPage, options, "page")
    {
        ArgumentOutOfRangeException.ThrowIfNegative(total);
        Total = total;
        LastPage = (int)Math.Min(Math.Max((total + perPage - 1) / perPage, 1), int.MaxValue);
        CurrentPage = currentPage >= 1 ? currentPage : 1;
    }

    /// <inheritdoc/>
    [JsonPropertyName("current_page"), JsonPropertyOrder(1)]
    public int CurrentPage { get; }

    /// <summary>The items of this page.</summary>
    [JsonPropertyName("data"), JsonPropertyOrder(2)]
    public IReadOnlyList<T> Items => ItemsValue;

    /// <summary>The URL of the first page.</summary>
    [JsonPropertyName("first_page_url"), JsonPropertyOrder(3)]
    public string FirstPageUrl => Url(1);

    /// <summary>The number of the first item on this page, or null when it has none (<c>firstItem()</c>).</summary>
    [JsonPropertyName("from"), JsonPropertyOrder(4), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public long? From => Count > 0 ? (long)(CurrentPage - 1) * PerPage + 1 : null;

    /// <inheritdoc/>
    [JsonPropertyName("last_page"), JsonPropertyOrder(5)]
    public int LastPage { get; }

    /// <summary>The URL of the last page.</summary>
    [JsonPropertyName("last_page_url"), JsonPropertyOrder(6)]
    public string LastPageUrl => Url(LastPage);

    /// <summary>The links of the page bar: previous, the pages with <c>...</c> separators, next (<c>linkCollection()</c>).</summary>
    [JsonPropertyName("links"), JsonPropertyOrder(7)]
    public IReadOnlyList<PaginatorLink> LinkCollection
    {
        get
        {
            var window = UrlWindow.Make(CurrentPage, LastPage, _onEachSide);
            var capacity = 2
                + (window.First?.Count ?? 0)
                + (window.Slider is not null ? 1 + window.Slider.Count : 0)
                + (window.Last is not null ? 1 + window.Last.Count : 0);
            var links = new List<PaginatorLink>(capacity)
            {
                new(PreviousPageUrl, LangValue.Get("pagination.previous"), CurrentPage > 1 ? CurrentPage - 1 : null, false),
            };
            if (window.First is { Count: > 0 } first)
                AddPageLinks(links, first);
            if (window.Slider is not null)
                links.Add(PaginatorLink.Separator("..."));
            if (window.Slider is { Count: > 0 } slider)
                AddPageLinks(links, slider);
            if (window.Last is not null)
                links.Add(PaginatorLink.Separator("..."));
            if (window.Last is { Count: > 0 } last)
                AddPageLinks(links, last);
            links.Add(new PaginatorLink(NextPageUrl, LangValue.Get("pagination.next"), HasMorePages() ? CurrentPage + 1 : null, false));
            return links;
        }
    }

    private void AddPageLinks(List<PaginatorLink> links, IReadOnlyList<int> pages)
    {
        for (var i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            links.Add(new PaginatorLink(Url(page), PageLabel(page), page, CurrentPage == page));
        }
    }

    private static string PageLabel(int page)
        => (uint)page < (uint)s_smallPageLabels.Length ? s_smallPageLabels[page] : page.ToString(CultureInfo.InvariantCulture);

    private static readonly string[] s_smallPageLabels = CreateSmallPageLabels();

    private static string[] CreateSmallPageLabels()
    {
        var labels = new string[65];
        for (var i = 0; i < labels.Length; i++)
            labels[i] = i.ToString(CultureInfo.InvariantCulture);
        return labels;
    }

    /// <inheritdoc/>
    [JsonPropertyName("next_page_url"), JsonPropertyOrder(8), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? NextPageUrl => HasMorePages() ? Url(CurrentPage + 1) : null;

    /// <inheritdoc/>
    [JsonPropertyName("path"), JsonPropertyOrder(9)]
    public string Path => PathValue;

    /// <inheritdoc/>
    [JsonPropertyName("per_page"), JsonPropertyOrder(10)]
    public int PerPage => PerPageValue;

    /// <inheritdoc/>
    [JsonPropertyName("prev_page_url"), JsonPropertyOrder(11), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? PreviousPageUrl => CurrentPage > 1 ? Url(CurrentPage - 1) : null;

    /// <summary>The number of the last item on this page, or null when it has none (<c>lastItem()</c>).</summary>
    [JsonPropertyName("to"), JsonPropertyOrder(12), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public long? To => Count > 0 ? From + Count - 1 : null;

    /// <inheritdoc/>
    [JsonPropertyName("total"), JsonPropertyOrder(13)]
    public long Total { get; }

    /// <summary>The number of page links on each side of the current page (Laravel's <c>$onEachSide</c>, default 3).</summary>
    [JsonIgnore]
    public int EachSide => _onEachSide;

    /// <summary>The query parameter of the page.</summary>
    [JsonIgnore]
    public string PageName => Name;

    /// <summary><c>firstItem()</c>.</summary>
    public long? FirstItem() => From;

    /// <summary><c>lastItem()</c>.</summary>
    public long? LastItem() => To;

    /// <inheritdoc/>
    public string Url(int page) => BuildPageUrl(page <= 0 ? 1 : page);

    /// <summary>The URLs of the pages from <paramref name="start"/> to <paramref name="end"/> (<c>getUrlRange()</c>).</summary>
    public IReadOnlyList<KeyValuePair<int, string>> GetUrlRange(int start, int end)
    {
        var range = new List<KeyValuePair<int, string>>(Math.Max(end - start + 1, 0));
        for (var page = start; page <= end; page++)
            range.Add(new(page, Url(page)));
        return range;
    }

    /// <summary>Sets the number of page links on each side of the current page (<c>onEachSide()</c>).</summary>
    public LengthAwarePaginator<T> OnEachSide(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        _onEachSide = count;
        return this;
    }

    /// <summary>Changes the query parameter of the page (<c>setPageName()</c>).</summary>
    public LengthAwarePaginator<T> SetPageName(string name)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        return this;
    }

    /// <summary>The page bar: page ranges with <c>...</c> between them, from <see cref="UrlWindow"/> (<c>elements()</c>).</summary>
    public IReadOnlyList<PaginationElement> Elements()
    {
        var window = UrlWindow.Make(CurrentPage, LastPage, _onEachSide);
        var elements = new List<PaginationElement>(5);
        if (window.First is { Count: > 0 } first)
            elements.Add(PaginationElement.ForPages(Range(first)));
        if (window.Slider is not null)
            elements.Add(PaginationElement.ForSeparator("..."));
        if (window.Slider is { Count: > 0 } slider)
            elements.Add(PaginationElement.ForPages(Range(slider)));
        if (window.Last is not null)
            elements.Add(PaginationElement.ForSeparator("..."));
        if (window.Last is { Count: > 0 } last)
            elements.Add(PaginationElement.ForPages(Range(last)));
        return elements;
    }

    private KeyValuePair<int, string>[] Range(IReadOnlyList<int> pages)
    {
        var range = new KeyValuePair<int, string>[pages.Count];
        for (var i = 0; i < range.Length; i++)
            range[i] = new(pages[i], Url(pages[i]));
        return range;
    }

    /// <inheritdoc/>
    public override bool HasPages() => CurrentPage != 1 || HasMorePages();

    /// <inheritdoc/>
    public override bool HasMorePages() => CurrentPage < LastPage;

    /// <inheritdoc/>
    public override bool OnFirstPage() => CurrentPage <= 1;

    private protected override string? NextUrl() => NextPageUrl;

    private protected override string? PreviousUrl() => PreviousPageUrl;

    private protected override string DefaultLinksView => Paginator.DefaultView;

    private protected override Inertia.ScrollMetadata ScrollMetadataCore() => Inertia.ScrollMetadata.ForPage(CurrentPage, HasMorePages(), Name);

    /// <summary>A paginator with each item mapped by <paramref name="map"/> and the same page and links (<c>through()</c>).</summary>
    public LengthAwarePaginator<TResult> Through<TResult>(Func<T, TResult> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        var mapped = new TResult[ItemsValue.Count];
        for (var i = 0; i < mapped.Length; i++)
            mapped[i] = map(ItemsValue[i]);
        return LengthAwarePaginator<TResult>.CopyFrom(mapped, this);
    }

    internal static LengthAwarePaginator<T> CopyFrom<TSource>(IReadOnlyList<T> items, LengthAwarePaginator<TSource> source)
    {
        var copy = new LengthAwarePaginator<T>(items, source.Total, source.PerPage, source.CurrentPage, null);
        copy.CopyState(source);
        copy._onEachSide = source.EachSide;
        return copy;
    }

    /// <inheritdoc/>
    public override PaginationView CreateView() => new(this, LangValue)
    {
        CurrentPage = CurrentPage,
        LastPage = LastPage,
        Total = Total,
        FirstItem = From,
        LastItem = To,
        Elements = Elements(),
        IsLengthAware = true,
    };

    internal override JsonObject ToPaginationArray()
    {
        var links = new JsonArray();
        foreach (var link in LinkCollection)
            links.Add((JsonNode)link.ToJsonObject());
        return new JsonObject
        {
            ["current_page"] = CurrentPage,
            ["first_page_url"] = FirstPageUrl,
            ["from"] = From,
            ["last_page"] = LastPage,
            ["last_page_url"] = LastPageUrl,
            ["links"] = links,
            ["next_page_url"] = Str(NextPageUrl),
            ["path"] = Path,
            ["per_page"] = PerPage,
            ["prev_page_url"] = Str(PreviousPageUrl),
            ["to"] = To,
            ["total"] = Total,
        };
    }
}

/// <summary>
/// Laravel's simple <c>Paginator</c>: one page without the total, from <c>SimplePaginateAsync</c>. Give it up to
/// <c>perPage + 1</c> items: the extra one only tells that there is a next page, as Laravel's query fetches it.
/// </summary>
public sealed class Paginator<T> : AbstractPaginator<T, Paginator<T>>
{
    private bool _hasMore;

    /// <summary>Creates a page from up to <c>perPage + 1</c> items; <paramref name="currentPage"/> below 1 is page 1.</summary>
    public Paginator(IReadOnlyList<T> items, int perPage, int currentPage = 1, PaginatorOptions? options = null)
        : base(Trim(items, perPage, out var hasMore), perPage, options, "page")
    {
        _hasMore = hasMore;
        CurrentPage = currentPage >= 1 ? currentPage : 1;
    }

    private static IReadOnlyList<T> Trim(IReadOnlyList<T> items, int perPage, out bool hasMore)
    {
        ArgumentNullException.ThrowIfNull(items);
        hasMore = perPage >= 1 && items.Count > perPage;
        if (!hasMore)
            return items;
        var trimmed = new T[perPage];
        for (var i = 0; i < perPage; i++)
            trimmed[i] = items[i];
        return trimmed;
    }

    /// <summary>The current page.</summary>
    [JsonPropertyName("current_page"), JsonPropertyOrder(1)]
    public int CurrentPage { get; }

    /// <summary>The URL of this page.</summary>
    [JsonPropertyName("current_page_url"), JsonPropertyOrder(2)]
    public string CurrentPageUrl => Url(CurrentPage);

    /// <summary>The items of this page.</summary>
    [JsonPropertyName("data"), JsonPropertyOrder(3)]
    public IReadOnlyList<T> Items => ItemsValue;

    /// <summary>The URL of the first page.</summary>
    [JsonPropertyName("first_page_url"), JsonPropertyOrder(4)]
    public string FirstPageUrl => Url(1);

    /// <summary>The number of the first item on this page, or null when it has none.</summary>
    [JsonPropertyName("from"), JsonPropertyOrder(5), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public long? From => Count > 0 ? (long)(CurrentPage - 1) * PerPage + 1 : null;

    /// <summary>The URL of the next page, or null.</summary>
    [JsonPropertyName("next_page_url"), JsonPropertyOrder(6), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? NextPageUrl => _hasMore ? Url(CurrentPage + 1) : null;

    /// <summary>The base URL of the links.</summary>
    [JsonPropertyName("path"), JsonPropertyOrder(7)]
    public string Path => PathValue;

    /// <summary>The number of items per page.</summary>
    [JsonPropertyName("per_page"), JsonPropertyOrder(8)]
    public int PerPage => PerPageValue;

    /// <summary>The URL of the previous page, or null.</summary>
    [JsonPropertyName("prev_page_url"), JsonPropertyOrder(9), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? PreviousPageUrl => CurrentPage > 1 ? Url(CurrentPage - 1) : null;

    /// <summary>The number of the last item on this page, or null when it has none.</summary>
    [JsonPropertyName("to"), JsonPropertyOrder(10), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public long? To => Count > 0 ? From + Count - 1 : null;

    /// <summary>The query parameter of the page.</summary>
    [JsonIgnore]
    public string PageName => Name;

    /// <summary><c>firstItem()</c>.</summary>
    public long? FirstItem() => From;

    /// <summary><c>lastItem()</c>.</summary>
    public long? LastItem() => To;

    /// <summary>The URL of <paramref name="page"/>.</summary>
    public string Url(int page) => BuildPageUrl(page <= 0 ? 1 : page);

    /// <summary>Overrides whether there is a next page (<c>hasMorePagesWhen()</c>).</summary>
    public Paginator<T> HasMorePagesWhen(bool hasMore = true)
    {
        _hasMore = hasMore;
        return this;
    }

    /// <summary>Changes the query parameter of the page (<c>setPageName()</c>).</summary>
    public Paginator<T> SetPageName(string name)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        return this;
    }

    /// <inheritdoc/>
    public override bool HasPages() => CurrentPage != 1 || HasMorePages();

    /// <inheritdoc/>
    public override bool HasMorePages() => _hasMore;

    /// <inheritdoc/>
    public override bool OnFirstPage() => CurrentPage <= 1;

    private protected override string? NextUrl() => NextPageUrl;

    private protected override string? PreviousUrl() => PreviousPageUrl;

    private protected override string DefaultLinksView => Paginator.DefaultSimpleView;

    private protected override Inertia.ScrollMetadata ScrollMetadataCore() => Inertia.ScrollMetadata.ForPage(CurrentPage, HasMorePages(), Name);

    /// <summary>A paginator with each item mapped by <paramref name="map"/> and the same page and links (<c>through()</c>).</summary>
    public Paginator<TResult> Through<TResult>(Func<T, TResult> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        var mapped = new TResult[ItemsValue.Count];
        for (var i = 0; i < mapped.Length; i++)
            mapped[i] = map(ItemsValue[i]);
        var copy = new Paginator<TResult>(mapped, PerPage, CurrentPage, null);
        copy.CopyState(this);
        copy.HasMorePagesWhen(_hasMore);
        return copy;
    }

    /// <inheritdoc/>
    public override PaginationView CreateView() => new(this, LangValue)
    {
        CurrentPage = CurrentPage,
        FirstItem = From,
        LastItem = To,
    };

    internal override JsonObject ToPaginationArray() => new()
    {
        ["current_page"] = CurrentPage,
        ["current_page_url"] = CurrentPageUrl,
        ["first_page_url"] = FirstPageUrl,
        ["from"] = From,
        ["next_page_url"] = Str(NextPageUrl),
        ["path"] = Path,
        ["per_page"] = PerPage,
        ["prev_page_url"] = Str(PreviousPageUrl),
        ["to"] = To,
    };
}

/// <summary>
/// Laravel's <c>CursorPaginator</c>: one page found by a keyset condition after (or before) a cursor, from
/// <c>CursorPaginateAsync</c>. Give it up to <c>perPage + 1</c> items in query order: the extra one only tells that
/// there is another page. For a cursor that points to previous items, give them in the reversed order the query
/// returns them; the paginator puts them back in page order, as Laravel's does.
/// </summary>
public sealed class CursorPaginator<T> : AbstractPaginator<T, CursorPaginator<T>>
{
    private readonly bool _hasMore;
    private readonly IReadOnlyList<string> _parameters;
    private readonly Func<T, string, object?>? _parameterValue;
    // Reads a cursor column of the item at an index of the page; only populated after Through() to read the original items.
    private readonly Func<int, string, object?>? _parameterAt;
    private string? _nextCursorEncoded;
    private bool _nextCursorEncodedCached;
    private string? _prevCursorEncoded;
    private bool _prevCursorEncodedCached;

    /// <summary>
    /// Creates a page. <paramref name="parameters"/> are the cursor's columns, the query's order-by columns;
    /// <paramref name="parameterValue"/> reads one of them from an item.
    /// </summary>
    public CursorPaginator(
        IReadOnlyList<T> items,
        int perPage,
        Cursor? cursor,
        IReadOnlyList<string> parameters,
        Func<T, string, object?> parameterValue,
        PaginatorOptions? options = null)
        : base(Arrange(items, perPage, cursor, out var hasMore), perPage, options, "cursor")
    {
        _hasMore = hasMore;
        Cursor = cursor;
        _parameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
        _parameterValue = parameterValue ?? throw new ArgumentNullException(nameof(parameterValue));
    }

    private CursorPaginator(IReadOnlyList<T> items, PaginatorBase source, bool hasMore, Cursor? cursor, IReadOnlyList<string> parameters, Func<int, string, object?> parameterAt)
        : base(items, source)
    {
        _hasMore = hasMore;
        Cursor = cursor;
        _parameters = parameters;
        _parameterAt = parameterAt;
    }

    private static IReadOnlyList<T> Arrange(IReadOnlyList<T> items, int perPage, Cursor? cursor, out bool hasMore)
    {
        ArgumentNullException.ThrowIfNull(items);
        hasMore = perPage >= 1 && items.Count > perPage;
        var reverse = cursor is { PointsToPreviousItems: true };
        if (!hasMore && !reverse)
            return items;
        var count = hasMore ? perPage : items.Count;
        var page = new T[count];
        for (var i = 0; i < count; i++)
            page[reverse ? count - 1 - i : i] = items[i];
        return page;
    }

    /// <summary>The items of this page.</summary>
    [JsonPropertyName("data"), JsonPropertyOrder(1)]
    public IReadOnlyList<T> Items => ItemsValue;

    /// <summary>The base URL of the links.</summary>
    [JsonPropertyName("path"), JsonPropertyOrder(2)]
    public string Path => PathValue;

    /// <summary>The number of items per page.</summary>
    [JsonPropertyName("per_page"), JsonPropertyOrder(3)]
    public int PerPage => PerPageValue;

    /// <summary>The encoded cursor of the next page, or null.</summary>
    [JsonPropertyName("next_cursor"), JsonPropertyOrder(4), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? NextCursorEncoded
    {
        get
        {
            if (!_nextCursorEncodedCached)
            {
                _nextCursorEncoded = NextCursor()?.Encode();
                _nextCursorEncodedCached = true;
            }
            return _nextCursorEncoded;
        }
    }

    /// <summary>The URL of the next page, or null.</summary>
    [JsonPropertyName("next_page_url"), JsonPropertyOrder(5), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? NextPageUrl => NextCursorEncoded is { } encoded ? BuildStringUrl(encoded) : null;

    /// <summary>The encoded cursor of the previous page, or null.</summary>
    [JsonPropertyName("prev_cursor"), JsonPropertyOrder(6), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? PreviousCursorEncoded
    {
        get
        {
            if (!_prevCursorEncodedCached)
            {
                _prevCursorEncoded = PreviousCursor()?.Encode();
                _prevCursorEncodedCached = true;
            }
            return _prevCursorEncoded;
        }
    }

    /// <summary>The URL of the previous page, or null.</summary>
    [JsonPropertyName("prev_page_url"), JsonPropertyOrder(7), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? PreviousPageUrl => PreviousCursorEncoded is { } encoded ? BuildStringUrl(encoded) : null;

    /// <summary>The cursor this page was found with, or null for the first page.</summary>
    [JsonIgnore]
    public Cursor? Cursor { get; }

    /// <summary>The query parameter of the cursor.</summary>
    [JsonIgnore]
    public string CursorName => Name;

    /// <summary>The cursor's columns.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> Parameters => _parameters;

    /// <summary>The URL of <paramref name="cursor"/>, or of the first page when it is null.</summary>
    public string Url(Cursor? cursor) => BuildStringUrl(cursor?.Encode());

    /// <summary>The cursor of the next page, or null (<c>nextCursor()</c>).</summary>
    public Cursor? NextCursor()
    {
        if ((Cursor is null && !_hasMore) || (Cursor is { PointsToNextItems: true } && !_hasMore))
            return null;
        return ItemsValue.Count == 0 ? null : CursorAt(ItemsValue.Count - 1, true);
    }

    /// <summary>The cursor of the previous page, or null (<c>previousCursor()</c>).</summary>
    public Cursor? PreviousCursor()
    {
        if (Cursor is null || (Cursor.PointsToPreviousItems && !_hasMore))
            return null;
        return ItemsValue.Count == 0 ? null : CursorAt(0, false);
    }

    /// <summary>
    /// The cursor that points after (or before) <paramref name="item"/> (<c>getCursorForItem()</c>). A paginator made by
    /// <see cref="Through{TResult}"/> cannot read its mapped items and throws <see cref="InvalidOperationException"/>.
    /// </summary>
    public Cursor GetCursorForItem(T item, bool isNext = true)
    {
        var read = _parameterValue ?? throw new InvalidOperationException("A paginator made by Through() reads cursors from its original items only.");
        var values = new KeyValuePair<string, object?>[_parameters.Count];
        for (var i = 0; i < values.Length; i++)
            values[i] = new(_parameters[i], read(item, _parameters[i]));
        return new Cursor(values, isNext, alreadyPrimitive: false);
    }

    private Cursor CursorAt(int index, bool isNext)
    {
        var values = new KeyValuePair<string, object?>[_parameters.Count];
        if (_parameterAt is { } at)
        {
            for (var i = 0; i < values.Length; i++)
                values[i] = new(_parameters[i], at(index, _parameters[i]));
        }
        else
        {
            var item = ItemsValue[index];
            var read = _parameterValue!;
            for (var i = 0; i < values.Length; i++)
                values[i] = new(_parameters[i], read(item, _parameters[i]));
        }
        return new Cursor(values, isNext, alreadyPrimitive: false);
    }

    /// <summary>Changes the query parameter of the cursor (<c>setCursorName()</c>).</summary>
    public CursorPaginator<T> SetCursorName(string name)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        return this;
    }

    /// <inheritdoc/>
    public override bool HasPages() => !OnFirstPage() || HasMorePages();

    /// <inheritdoc/>
    public override bool HasMorePages()
        => (Cursor is null && _hasMore) || (Cursor is { PointsToNextItems: true } && _hasMore) || Cursor is { PointsToPreviousItems: true };

    /// <inheritdoc/>
    public override bool OnFirstPage() => Cursor is null || (Cursor.PointsToPreviousItems && !_hasMore);

    private protected override string? NextUrl() => NextPageUrl;

    private protected override string? PreviousUrl() => PreviousPageUrl;

    private protected override string DefaultLinksView => Paginator.DefaultSimpleView;

    // Inertia's fromPaginator: the current "page" of a cursor paginator is its encoded cursor, or 1 on the first page.
    private protected override Inertia.ScrollMetadata ScrollMetadataCore()
        => new(Name, PreviousCursorEncoded, NextCursorEncoded, OnFirstPage() ? 1 : (object?)Cursor?.Encode() ?? 1);

    /// <summary>
    /// A paginator with each item mapped by <paramref name="map"/> and the same cursors and links (<c>through()</c>).
    /// The cursors are still read from the original items.
    /// </summary>
    public CursorPaginator<TResult> Through<TResult>(Func<T, TResult> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        var mapped = new TResult[ItemsValue.Count];
        for (var i = 0; i < mapped.Length; i++)
            mapped[i] = map(ItemsValue[i]);
        var parameterAt = _parameterAt ?? CreateParameterAt(ItemsValue, _parameterValue!);
        return new CursorPaginator<TResult>(mapped, this, _hasMore, Cursor, _parameters, parameterAt);
    }

    private static Func<int, string, object?> CreateParameterAt(IReadOnlyList<T> page, Func<T, string, object?> read)
        => (index, name) => read(page[index], name);

    /// <inheritdoc/>
    public override PaginationView CreateView() => new(this, LangValue);

    internal override JsonObject ToPaginationArray() => new()
    {
        ["path"] = Path,
        ["per_page"] = PerPage,
        ["next_cursor"] = Str(NextCursorEncoded),
        ["next_page_url"] = Str(NextPageUrl),
        ["prev_cursor"] = Str(PreviousCursorEncoded),
        ["prev_page_url"] = Str(PreviousPageUrl),
    };
}

/// <summary>
/// One link of a length-aware paginator's <c>links</c> (Laravel's <c>linkCollection()</c>): previous, a page, a
/// <c>...</c> separator (which has no <c>page</c> key in JSON) or next.
/// </summary>
[JsonConverter(typeof(PaginatorLinkConverter))]
public sealed class PaginatorLink
{
    /// <summary>Creates a link.</summary>
    public PaginatorLink(string? url, string label, int? page, bool active)
    {
        Url = url;
        Label = label ?? throw new ArgumentNullException(nameof(label));
        Page = page;
        Active = active;
    }

    private PaginatorLink(string label) : this(null, label, null, false) => IsSeparator = true;

    internal static PaginatorLink Separator(string label) => new(label);

    /// <summary>The URL, or null for a disabled link or a separator.</summary>
    public string? Url { get; }

    /// <summary>The label: the page number, <c>...</c>, or the translated previous and next labels (raw HTML entities).</summary>
    public string Label { get; }

    /// <summary>The page the link goes to, or null.</summary>
    public int? Page { get; }

    /// <summary>Whether this is the current page.</summary>
    public bool Active { get; }

    /// <summary>Whether this is a <c>...</c> separator.</summary>
    public bool IsSeparator { get; }

    internal JsonObject ToJsonObject()
    {
        var link = new JsonObject { ["url"] = Url is null ? null : JsonValue.Create(Url), ["label"] = Label };
        if (!IsSeparator)
            link["page"] = Page;
        link["active"] = Active;
        return link;
    }
}

/// <summary>Writes a <see cref="PaginatorLink"/> as Laravel does: <c>url</c>, <c>label</c>, <c>page</c> (not for a separator), <c>active</c>.</summary>
public sealed class PaginatorLinkConverter : JsonConverter<PaginatorLink>
{
    /// <inheritdoc/>
    public override PaginatorLink Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? url = null;
        string label = string.Empty;
        int? page = null;
        var hasPage = false;
        var active = false;
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("A pagination link is an object.");
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString();
            reader.Read();
            switch (name)
            {
                case "url":
                    url = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
                    break;
                case "label":
                    label = reader.GetString() ?? string.Empty;
                    break;
                case "page":
                    hasPage = true;
                    page = reader.TokenType == JsonTokenType.Null ? null : reader.GetInt32();
                    break;
                case "active":
                    active = reader.GetBoolean();
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }
        return hasPage ? new PaginatorLink(url, label, page, active) : PaginatorLink.Separator(label);
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, PaginatorLink value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        if (value.Url is null)
            writer.WriteNull("url");
        else
            writer.WriteString("url", value.Url);
        writer.WriteString("label", value.Label);
        if (!value.IsSeparator)
        {
            if (value.Page is { } page)
                writer.WriteNumber("page", page);
            else
                writer.WriteNull("page");
        }
        writer.WriteBoolean("active", value.Active);
        writer.WriteEndObject();
    }
}

/// <summary>The pages a length-aware paginator links to (Laravel's <c>UrlWindow</c>).</summary>
/// <param name="First">The pages at the start, or null.</param>
/// <param name="Slider">The pages around the current one, or null.</param>
/// <param name="Last">The pages at the end, or null.</param>
public sealed record UrlWindowPages(IReadOnlyList<int>? First, IReadOnlyList<int>? Slider, IReadOnlyList<int>? Last);

/// <summary>
/// Laravel's <c>UrlWindow</c>: with fewer than <c>onEachSide * 2 + 8</c> pages, all of them; otherwise the first two,
/// a slider around the current page and the last two, with the slider joined to an end when the current page is near it.
/// </summary>
public static class UrlWindow
{
    /// <summary>The window for <paramref name="currentPage"/> of <paramref name="lastPage"/>.</summary>
    public static UrlWindowPages Make(int currentPage, int lastPage, int onEachSide)
    {
        if (lastPage < (long)onEachSide * 2 + 8)
            return new(Pages(1, lastPage), null, null);
        var window = onEachSide + 4;
        if (lastPage <= 1)
            return new(null, null, null);
        if (currentPage <= window)
            return new(Pages(1, window + onEachSide), null, Pages(lastPage - 1, lastPage));
        if (currentPage > lastPage - window)
            return new(Pages(1, 2), null, Pages(lastPage - (window + (onEachSide - 1)), lastPage));
        return new(Pages(1, 2), Pages(currentPage - onEachSide, currentPage + onEachSide), Pages(lastPage - 1, lastPage));
    }

    // Collection::range($start, $end): PHP's range() counts down when start is past end.
    private static int[] Pages(int start, int end)
    {
        var step = start <= end ? 1 : -1;
        var pages = new int[Math.Abs(end - start) + 1];
        for (var i = 0; i < pages.Length; i++)
            pages[i] = start + i * step;
        return pages;
    }
}

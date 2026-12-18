# Pagination

LaraNet's paginators are Laravel's: the same three kinds, the same JSON, the same URLs and the same `links()` HTML. The [parity table](../parity/database.md#paginators) lists every method and the test that proves it, and the [decision record](../decisions/2026-12-18-m23-database.md) explains the differences.

The paginators are in `LaraNet.Core` (namespace `LaraNet.Core.Pagination`), so a page can be built from any list. The EF Core query methods are in `LaraNet.Data` (namespace `LaraNet.Data.Eloquent`).

## Paginating a query

```csharp
using LaraNet.Data.Eloquent;

[HttpGet("/posts")]
public async Task<LengthAwarePaginator<PostRow>> Index(Request request, AppDb db, CancellationToken ct)
    => await db.Posts
        .OrderByDescending(p => p.PublishedAt).ThenBy(p => p.Id)
        .Select(p => new PostRow(p.Id, p.Title, p.PublishedAt))
        .PaginateAsync(request, perPage: 15, ct: ct);
```

| Method | Laravel | Queries |
|---|---|---|
| `PaginateAsync(request, perPage, pageName, page, total)` | `paginate()` | One `COUNT`, then one page query (`OFFSET`/`LIMIT`). The page query is skipped when the count is 0; the count is skipped when you pass `total`. |
| `SimplePaginateAsync(request, perPage, pageName, page)` | `simplePaginate()` | One query of `perPage + 1` rows. No total, so no last page. |
| `CursorPaginateAsync(request, perPage, cursorName, cursor)` | `cursorPaginate()` | One keyset query of `perPage + 1` rows. |

The page is read from the request's `page` query value as Laravel reads it: `?page=abc`, `?page=0` and `?page=-1` are page 1. `perPage` defaults to 15. Pass `request: null` and `page:` to paginate outside a request. As in Laravel, `per_page` is never read from the request: when you let a client choose the page size, clamp it first (`Math.Clamp(size, 1, 100)`).

Order an offset query by a unique column last (`ThenBy(p => p.Id)`), or rows can appear on two pages. Pagination never sends more queries than Laravel's.

## Cursor pagination

```csharp
var page = await db.Posts
    .OrderByDescending(p => p.PublishedAt).ThenByDescending(p => p.Id)
    .CursorPaginateAsync(request, perPage: 20, ct: ct);
```

A cursor page reads the rows after (or before) the last row of the previous page, so it stays fast on deep pages and never repeats or skips a row when rows are inserted. The cursor in the URL is Laravel's: base64url JSON of the order columns' values, named by their database column names. A Laravel application and a LaraNet application on the same table understand each other's cursors.

The rules:

- The query's own `OrderBy`/`ThenBy` are the keyset. Order by properties (`p => p.Score`), not expressions, and make the order the last operator of the query. Without an order the query is ordered by its primary key. The last order column must be unique.
- Order by columns that cannot be null. A comparison with null is never true, so paging past a null would skip the rows after it. When a cursor holds a null for a nullable order column, `CursorPaginateAsync` throws `CursorPaginationException` (Laravel throws `Illegal operator and value combination.`).
- A cursor is user input. A value that is not a cursor, or that lacks one of the order columns, or has a value of the wrong type, throws `InvalidCursorException`, which the kernel and the web group answer with 400 and `{"message": ...}`. Laravel shows the first page or answers 500 instead.
- Only the order columns are read from a cursor, and their values are SQL parameters. A cursor cannot name a column or add SQL.
- An order LaraNet cannot key (an expression, a column ordered twice, an order before a `Where`) throws `CursorPaginationException`, which says how to write the query.

## The JSON

A paginator returned from an action, or put in a JSON response, is written as Laravel writes it:

```json
{
  "current_page": 2,
  "data": [ ... ],
  "first_page_url": "http://localhost/posts?page=1",
  "from": 16,
  "last_page": 4,
  "last_page_url": "http://localhost/posts?page=4",
  "links": [ { "url": "http://localhost/posts?page=1", "label": "&laquo; Previous", "page": 1, "active": false }, ... ],
  "next_page_url": "http://localhost/posts?page=3",
  "path": "http://localhost/posts",
  "per_page": 15,
  "prev_page_url": "http://localhost/posts?page=1",
  "to": 30,
  "total": 47
}
```

`Paginator<T>` writes `current_page`, `current_page_url`, `data`, `first_page_url`, `from`, `next_page_url`, `path`, `per_page`, `prev_page_url` and `to`. `CursorPaginator<T>` writes `data`, `path`, `per_page`, `next_cursor`, `next_page_url`, `prev_cursor` and `prev_page_url`.

With source-generated JSON (trimming or Native AOT), add the paginator of your row type to your context:

```csharp
[JsonSerializable(typeof(LengthAwarePaginator<PostRow>))]
internal partial class AppJson : JsonSerializerContext;
```

## URLs

```csharp
page.WithQueryString();               // keep the request's query (?sort=votes&filter[status]=draft)
page.Appends("sort", "votes");        // add one value
page.Appends([new("a", 1), new("b", true)]);
page.Fragment("comments");            // #comments
page.WithPath("/admin/posts");        // another path
page.OnEachSide(1);                   // pages on each side of the current one in links()
```

These change the paginator and return it, as Laravel's do. The query string is read and written with PHP's rules, so `a[]=1&b[c]=2` round-trips as Laravel's does. The page name is never appended twice.

The URLs start with the request's scheme and host. Inside the web group they are the trusted ones; elsewhere, such as API routes, the host is the request's `Host` header, as in Laravel without `TrustHosts`. Behind a proxy or a shared cache, set the trusted hosts, or give the paginator its path with `WithPath`.

`Through(row => new PostResource(row))` maps the items. Unlike Laravel's, which changes the items in place, it returns a new paginator of the new type with the same page, URLs and cursors.

The other Laravel methods are there in PascalCase: `Url(page)`, `GetUrlRange(start, end)`, `PreviousPageUrl`, `NextPageUrl`, `FirstItem()`, `LastItem()`, `HasPages()`, `HasMorePages()`, `OnFirstPage()`, `OnLastPage()`, `Items`, `Count`, `IsEmpty`, `CurrentPage`, `LastPage`, `Total`, `Elements()` and `LinkCollection`. A paginator has an indexer and `GetEnumerator()`, so `foreach` works, but it does not implement `IEnumerable<T>`, so JSON writes it as the object above and not as an array.

## Links in views

`Links()` renders the pagination view and is written by `{{ }}` without encoding:

```blade
@model(PostsPage)

@foreach (var post in Model.Posts)
    <article>{{ post.Title }}</article>
@endforeach

{{ Model.Posts.Links() }}
```

The HTML is Laravel's, byte for byte, for every view Laravel ships but Semantic UI: `tailwind` (the default), `simple-tailwind`, `bootstrap-4`, `simple-bootstrap-4`, `bootstrap-5`, `simple-bootstrap-5`, `default` (Bootstrap 3) and `simple-default`. Length-aware paginators use the default view; simple and cursor paginators use the simple one.

```csharp
Paginator.UseBootstrapFive(); // at startup: Bootstrap 5 for every paginator
```

```blade
{{ Model.Posts.Links("pagination::simple-bootstrap-5") }}
```

`UseTailwind()`, `UseBootstrap()` (Bootstrap 4), `UseBootstrapThree()`, `UseBootstrapFour()` and `UseBootstrapFive()` set both defaults, as Laravel's do. `Paginator.DefaultView` and `Paginator.DefaultSimpleView` set one.

Views are compiled at build time. To change the HTML, add `Views/vendor/pagination/{name}.blade.html` to your application with `@model(LaraNet.Core.Pagination.PaginationView)`: it replaces the package's view of that name, as a view published to `resources/views/vendor/pagination` replaces Laravel's. A new name works too. `links($view, $data)` with extra data is not supported; the model has the paginator, its elements and the translated labels. The labels are the `pagination.previous` and `pagination.next` translations of the request's locale.

## API resources

A paginated resource collection writes `data`, then Laravel's `links` and `meta`:

```csharp
return ResourceCollection.For(page, post => new PostResource(post));
```

```json
{
  "data": [ ... ],
  "links": { "first": "...?page=1", "last": "...?page=4", "prev": null, "next": "...?page=2" },
  "meta": { "current_page": 1, "from": 1, "last_page": 4, "links": [ ... ], "path": "...", "per_page": 15, "to": 15, "total": 47 }
}
```

A subclass of `ResourceCollection` can override `PaginationInformation(request, paginated, @default)` to change them, as Laravel's `paginationInformation` does. `PreserveQuery()` and `WithQuery(...)` change the URLs. `With` and `Additional` are merged after `links` and `meta`.

## Inertia

The three paginators implement `IInertiaScrollable`, so `Inertia.Scroll(page)` sends the infinite-scroll metadata Laravel's Inertia adapter sends: the page name and the previous, next and current page (for a cursor paginator, the encoded cursors). A paginator is also a plain prop; its JSON is the JSON above.

```csharp
[InertiaPage("Posts/Index")]
public sealed partial class PostsIndexPage
{
    public required InertiaProp<LengthAwarePaginator<PostRow>> Posts { get; init; }
}

return await Inertia.Render(request, new PostsIndexPage { Posts = Inertia.Scroll(page) });
```

## Paginating a list

The paginators can be built from any list, for example a cached one:

```csharp
var page = new LengthAwarePaginator<Post>(items, total, perPage: 15, currentPage: 2, PaginatorOptions.For(request));
```

## Cost

A length-aware page builds at most a window of links around the current page, so its cost does not grow with the page count: the allocation test measures the same bytes for 10 pages and a million. The cursor getters are expression trees compiled once per ordered property and cached; building a page and its links uses no reflection. Writing the items uses your JSON context when you register one.

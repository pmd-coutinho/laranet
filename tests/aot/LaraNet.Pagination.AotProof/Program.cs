using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PaginationProof;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Resources;
using LaraNet.Core.Inertia;
using LaraNet.Core.Pagination;
using LaraNet.Core.Queue;
using Microsoft.AspNetCore.Http;

// M23 Native AOT proof: pagination in a native binary. Every check throws on a mismatch.
void Check(bool condition, string what)
{
    if (!condition)
        throw new Exception("AOT database proof failed: " + what);
    Console.WriteLine("ok   " + what);
}

static Request RequestFor(string path, string query, string accept = "application/json")
{
    var context = new DefaultHttpContext();
    context.Request.Method = "GET";
    context.Request.Scheme = "http";
    context.Request.Host = new HostString("localhost");
    context.Request.Path = path;
    context.Request.QueryString = new QueryString(query);
    context.Request.Headers.Accept = accept;
    return new Request(context.Request);
}

static async Task<string> BodyAsync(Response response)
{
    var context = new DefaultHttpContext();
    context.Response.Body = new MemoryStream();
    await response.WriteToAsync(context.Response, CancellationToken.None);
    return Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
}

var rows = Enumerable.Range(1, 47).Select(static i => new Row(i, "Item " + i)).ToArray();

// A length-aware page, as PaginateAsync builds it from the request.
var request = RequestFor("/items", "?page=2&sort=title");
var page = Paginator.ResolveCurrentPage(request);
var paginator = new LengthAwarePaginator<Row>(rows.Skip((page - 1) * 5).Take(5).ToArray(), rows.Length, 5, page, PaginatorOptions.For(request, "page")).WithQueryString();
var json = JsonSerializer.Serialize(paginator, ProofJson.Default.LengthAwarePaginatorRow).Replace("\\u0026", "&", StringComparison.Ordinal);
Check(json.StartsWith("{\"current_page\":2,\"data\":[{\"id\":6,\"title\":\"Item 6\"}", StringComparison.Ordinal), "length-aware JSON starts as Laravel's");
Check(json.Contains("\"next_page_url\":\"http://localhost/items?sort=title&page=3", StringComparison.Ordinal), "the query string is kept in the links");
Check(json.Contains("\"label\":\"&laquo; Previous\",\"page\":1,\"active\":false", StringComparison.Ordinal), "the previous link");
Check(json.EndsWith("\"per_page\":5,\"prev_page_url\":\"http://localhost/items?sort=title&page=1\",\"to\":10,\"total\":47}", StringComparison.Ordinal), "length-aware JSON ends as Laravel's");

var simple = new Paginator<Row>(rows.Take(6).ToArray(), 5, 1, new PaginatorOptions { Path = "http://localhost/items" });
Check(JsonSerializer.Serialize(simple, ProofJson.Default.PaginatorRow).Contains("\"next_page_url\":\"http://localhost/items?page=2", StringComparison.Ordinal), "a simple page reads one more row to know there is a next page");

// links(): the ported views render in the native binary.
var tailwind = paginator.ToHtml();
Check(tailwind.StartsWith("<nav role=\"navigation\" aria-label=\"Pagination Navigation\"", StringComparison.Ordinal), "the Tailwind links view");
Check(tailwind.Contains("aria-current=\"page\"", StringComparison.Ordinal) && tailwind.Contains("Showing", StringComparison.Ordinal), "the Tailwind links view marks the current page");
var bootstrap = paginator.ToHtml("pagination::bootstrap-5");
Check(bootstrap.Contains("<li class=\"page-item active\" aria-current=\"page\"><span class=\"page-link\">2</span></li>", StringComparison.Ordinal), "the Bootstrap 5 links view");
Check(PaginationViews.Has("pagination::simple-bootstrap-4") && PaginationViews.Has("pagination::default"), "every ported view is registered");

// Cursors.
var cursor = new Cursor([new("id", 15L)]);
Check(cursor.Encode() == "eyJpZCI6MTUsIl9wb2ludHNUb05leHRJdGVtcyI6dHJ1ZX0", "a cursor encodes as Laravel's");
Check(Cursor.Decode("eyJpZCI6MTUsIl9wb2ludHNUb05leHRJdGVtcyI6dHJ1ZX0=").Parameter("id") is 15L, "a cursor decodes");
Check(Cursor.FromEncoded("not a cursor") is null, "a value that is not a cursor is null");
var cursorPage = new CursorPaginator<Row>(rows.Skip(15).Take(6).ToArray(), 5, cursor, ["id"], static (row, _) => row.Id, new PaginatorOptions { Path = "http://localhost/items", PageName = "cursor" });
Check(cursorPage.NextCursor()!.Encode() == new Cursor([new("id", 20L)]).Encode(), "the next cursor is the last row's");
Check(((IInertiaScrollable)cursorPage).InertiaScrollMetadata.CurrentPage as string == cursor.Encode(), "Inertia scroll metadata of a cursor page");
Check(JsonSerializer.Serialize(cursorPage, ProofJson.Default.CursorPaginatorRow).Contains("\"prev_cursor\":\"", StringComparison.Ordinal), "cursor JSON");

// A paginated resource collection: links and meta.
var resource = ResourceCollection.For(paginator, static row => new RowResource(row));
var body = (await BodyAsync(resource.ToResponse(request))).Replace("\\u0026", "&", StringComparison.Ordinal);
Check(body.Contains("\"links\":{\"first\":\"http://localhost/items?sort=title&page=1\"", StringComparison.Ordinal), "a paginated resource's links");
Check(body.Contains("\"meta\":{\"current_page\":2,\"from\":6,\"last_page\":10", StringComparison.Ordinal), "a paginated resource's meta");

// Errors through the kernel: a model that is not found is a 404, a tampered cursor a 400.
await using var app = Application.Configure()
    .WithRoutes(static routes => routes.Map(static r =>
    {
        r.Get("/items/{id}", static (_, _) => throw new ModelNotFoundException("App.Models.Item", "99"));
        r.Get("/cursor", static (_, request) =>
        {
            Paginator.ResolveCurrentCursor(request);
            return ValueTask.FromResult(Response.Text("ok"));
        });
    }))
    .Build();
var missing = await app.Kernel.HandleAsync(RequestFor("/items/99", ""), default);
Check(missing.StatusCode == 404 && await BodyAsync(missing) == "{\n    \"message\": \"No query results for model [App.Models.Item] 99\"\n}", "ModelNotFoundException is Laravel's 404");
var tampered = await app.Kernel.HandleAsync(RequestFor("/cursor", "?cursor=bm9wZQ"), default);
Check(tampered.StatusCode == 400, "a tampered cursor is a 400");
var good = await app.Kernel.HandleAsync(RequestFor("/cursor", "?cursor=" + cursor.Encode()), default);
Check(good.StatusCode == 200, "a valid cursor passes");

Console.WriteLine("AOT database proof passed.");
return 0;

namespace PaginationProof
{
    public sealed record Row([property: JsonPropertyName("id")] int Id, [property: JsonPropertyName("title")] string Title);

    public sealed class RowResource(Row row) : JsonResource<Row>(row)
    {
        protected override ResourceObject ToArray(Request request) => new ResourceObject().Add("id", Model.Id).Add("title", Model.Title);
    }

    [JsonSerializable(typeof(LengthAwarePaginator<Row>))]
    [JsonSerializable(typeof(Paginator<Row>))]
    [JsonSerializable(typeof(CursorPaginator<Row>))]
    internal sealed partial class ProofJson : JsonSerializerContext;
}

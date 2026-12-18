using System.Text.Json.Nodes;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Resources;
using LaraNet.Core.Pagination;
using LaraNet.Data.Eloquent;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LaraNet.Tests.Database;

/// <summary>
/// M23: the paginators' JSON, URLs, page resolver, URL window, cursors and paginated API resources diffed against
/// what Laravel 12 answered for the same requests over the same rows (conformance/m23-laravel/recorded/laravel.json).
/// The JSON is compared after undoing PHP's escapes (<c>\/</c>, <c>\uXXXX</c>): keys, key order, numbers and strings
/// must be the same.
/// </summary>
public sealed class PaginationConformanceM23Tests(M23ItemsDatabase database) : IClassFixture<M23ItemsDatabase>
{
    private static TheoryData<int> Indexes(string section)
    {
        var data = new TheoryData<int>();
        for (var i = 0; i < M23Recording.Section(section).Count; i++)
            data.Add(i);
        return data;
    }

    public static TheoryData<int> Pages() => Indexes("pages");
    public static TheoryData<int> Urls() => Indexes("urls");
    public static TheoryData<int> CursorWalks() => Indexes("cursorWalks");
    public static TheoryData<int> CursorEncodings() => Indexes("cursorEncodings");
    public static TheoryData<int> Resources() => Indexes("resources");

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task Paginate_and_simple_paginate_answer_Laravels_json(int index)
    {
        var record = M23Recording.Section("pages")[index]!;
        var request = M23Http.RequestFor((string)record["uri"]!);
        var perPage = (int)record["perPage"]! is var p && p > 0 ? p : (int?)null;
        var pageName = (string?)record["pageName"] ?? "page";
        var page = (int?)record["page"];
        var total = (long?)record["total"];
        await using var db = database.Create();
        IQueryable<M23ItemRow> query = (string)record["table"]! == "items"
            ? db.Items.OrderBy(i => i.Id).Select(i => new M23ItemRow(i.Id, i.Title))
            : db.EmptyItems.OrderBy(i => i.Id).Select(i => new M23ItemRow(i.Id, i.Title));
        var json = (string)record["kind"]! == "paginate"
            ? M23Http.Serialize(await query.PaginateAsync(request, perPage, pageName, page, total))
            : M23Http.Serialize(await query.SimplePaginateAsync(request, perPage, pageName, page));
        M23Http.AssertSameJson((string)record["json"]!, json, (string)record["name"]!);
    }

    [Theory]
    [MemberData(nameof(Urls))]
    public async Task Query_strings_appends_fragments_paths_and_on_each_side_answer_Laravels_json(int index)
    {
        var record = M23Recording.Section("urls")[index]!;
        var request = M23Http.RequestFor((string)record["uri"]!);
        // The request's query as Laravel parsed it (parse_str), the input of WithQueryString.
        M23Http.AssertSameJson(record["query"]!.ToJsonString(), M23Http.ToJson(Paginator.ResolveQueryString(request))!.ToJsonString(), "query of " + record["name"]);

        await using var db = database.Create();
        var query = db.Items.OrderBy(i => i.Id).Select(i => new M23ItemRow(i.Id, i.Title));
        string json;
        if ((string)record["kind"]! == "paginate")
        {
            var paginator = await query.PaginateAsync(request, 3);
            foreach (var op in record["ops"]!.AsArray())
                Apply(paginator, op!.AsArray(), (count) => paginator.OnEachSide(count));
            json = M23Http.Serialize(paginator);
        }
        else
        {
            var paginator = await query.SimplePaginateAsync(request, 3);
            foreach (var op in record["ops"]!.AsArray())
                Apply(paginator, op!.AsArray(), static _ => { });
            json = M23Http.Serialize(paginator);
        }
        M23Http.AssertSameJson((string)record["json"]!, json, (string)record["name"]!);
    }

    private static void Apply<TSelf>(AbstractPaginator<M23ItemRow, TSelf> paginator, JsonArray op, Action<int> onEachSide)
        where TSelf : AbstractPaginator<M23ItemRow, TSelf>
    {
        switch ((string)op[0]!)
        {
            case "withQueryString": paginator.WithQueryString(); break;
            case "appends": paginator.Appends((string)op[1]!, M23Http.FromJson(op[2])); break;
            case "appendsArray": paginator.Appends((List<KeyValuePair<string, object?>>)M23Http.FromJson(op[1])!); break;
            case "fragment": paginator.Fragment((string)op[1]!); break;
            case "withPath": paginator.WithPath((string)op[1]!); break;
            case "onEachSide": onEachSide((int)op[1]!); break;
            default: throw new InvalidOperationException((string)op[0]!);
        }
    }

    [Fact]
    public void The_page_resolver_reads_the_page_as_Laravel_does()
    {
        foreach (var record in M23Recording.Section("pageResolver"))
        {
            var value = (string?)record!["value"];
            var query = value is null ? null : new Dictionary<string, string> { ["page"] = value };
            var request = Request.Create("GET", "/items", query: query);
            Assert.True((int)record["page"]! == Paginator.ResolveCurrentPage(request), $"page={value ?? "(none)"}");
            Assert.Equal((int)record["page"]!, Paginator.ParsePage(value));
        }
    }

    [Fact]
    public void The_url_window_is_Laravels_for_every_page_count_position_and_side()
    {
        var windows = M23Recording.Section("windows");
        Assert.True(windows.Count > 2000);
        foreach (var record in windows)
        {
            var window = UrlWindow.Make((int)record!["page"]!, (int)record["lastPage"]!, (int)record["onEachSide"]!);
            var because = $"onEachSide={record["onEachSide"]} lastPage={record["lastPage"]} page={record["page"]}";
            Assert.True(Same(record["first"], window.First), because + " first");
            Assert.True(Same(record["slider"], window.Slider), because + " slider");
            Assert.True(Same(record["last"], window.Last), because + " last");
        }

        static bool Same(JsonNode? expected, IReadOnlyList<int>? actual)
            => expected is null ? actual is null : actual is not null && expected.AsArray().Select(static n => (int)n!).SequenceEqual(actual);
    }

    [Theory]
    [MemberData(nameof(CursorEncodings))]
    public void Cursors_encode_as_Laravels(int index)
    {
        var record = M23Recording.Section("cursorEncodings")[index]!;
        var parameters = (List<KeyValuePair<string, object?>>)M23Http.FromJson(record["parameters"])!;
        var cursor = new Cursor(parameters, (bool)record["next"]!);
        Assert.Equal((string)record["encoded"]!, cursor.Encode());
        // And back.
        var decoded = Cursor.Decode(cursor.Encode());
        Assert.Equal(cursor.PointsToNextItems, decoded.PointsToNextItems);
        Assert.Equal(parameters.Select(static p => p.Key), decoded.Parameters.Select(static p => p.Key));
        Assert.Equal(parameters.Select(static p => p.Value), decoded.Parameters.Select(static p => p.Value));
    }

    [Fact]
    public void Cursors_decode_as_Laravels_and_values_PHP_would_build_a_broken_cursor_from_are_rejected()
    {
        foreach (var record in M23Recording.Section("cursorDecodings"))
        {
            var encoded = (string)record!["encoded"]!;
            var cursor = Cursor.FromEncoded(encoded);
            var laravelBuildsAWorkingCursor = record["array"] is JsonObject array && array["_pointsToNextItems"] is JsonValue next
                && next.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False
                && array.All(static p => p.Value is not JsonArray);
            if (laravelBuildsAWorkingCursor)
            {
                Assert.NotNull(cursor);
                var expected = record["array"]!.AsObject();
                Assert.Equal(expected.Select(static p => p.Key), cursor!.ToArray().Select(static p => p.Key));
                Assert.Equal(expected.Select(static p => M23Http.FromJson(p.Value)), cursor.ToArray().Select(static p => p.Value));
            }
            else
            {
                // Laravel returns null, throws an Error, or builds a cursor without a direction or with a list value
                // that fails in the query: LaraNet returns null, and the paginators answer 400.
                Assert.Null(cursor);
                if (encoded.Length > 0)
                    Assert.Throws<InvalidCursorException>(() => Cursor.Decode(encoded));
            }
        }
    }

    [Theory]
    [MemberData(nameof(CursorWalks))]
    public async Task Cursor_pagination_walks_forward_and_back_as_Laravel_does(int index)
    {
        var record = M23Recording.Section("cursorWalks")[index]!;
        var perPage = (int)record["perPage"]!;
        var order = (string)record["order"]!;
        var steps = record["steps"]!.AsArray();
        await using var db = database.Create();
        foreach (var step in steps)
        {
            var request = M23Http.RequestFor((string)step!["uri"]!);
            string json;
            if ((string?)record["table"] == "empty_items")
            {
                json = M23Http.Serialize(await db.EmptyItems.OrderBy(i => i.Id).CursorPaginateAsync(request, perPage));
            }
            else
            {
                IQueryable<M23Item> query = order switch
                {
                    "idAsc" => db.Items.OrderBy(i => i.Id),
                    "idDesc" => db.Items.OrderByDescending(i => i.Id),
                    "scoreDescIdAsc" => db.Items.OrderByDescending(i => i.Score).ThenBy(i => i.Id),
                    "scoreAscIdDesc" => db.Items.OrderBy(i => i.Score).ThenByDescending(i => i.Id),
                    _ => db.Items,
                };
                var paginator = await query.CursorPaginateAsync(request, perPage);
                if (record["withQueryString"] is not null)
                    paginator.WithQueryString();
                if ((string?)record["fragment"] is { } fragment)
                    paginator.Fragment(fragment);
                json = M23Http.Serialize(paginator);
            }
            M23Http.AssertSameJson((string)step["json"]!, json, $"{order}/{perPage} {step["uri"]}");
        }
    }

    private sealed class ItemResource(M23ItemRow item) : JsonResource<M23ItemRow>(item)
    {
        protected override ResourceObject ToArray(Request request) => new ResourceObject().Add("id", Model.Id).Add("title", Model.Title);
    }

    private sealed class ItemCollection(PaginatorBase paginator, IEnumerable<JsonResource> items) : ResourceCollection(paginator, items)
    {
        protected override JsonObject? With(Request request)
            => new() { ["meta"] = new JsonObject { ["extra"] = "yes" }, ["links"] = new JsonObject { ["self"] = "http://localhost/self" } };
    }

    private sealed class CustomInfoCollection(PaginatorBase paginator, IEnumerable<JsonResource> items) : ResourceCollection(paginator, items)
    {
        protected override JsonObject PaginationInformation(Request request, JsonObject paginated, JsonObject @default)
        {
            @default["links"]!["custom"] = "https://example.com";
            @default["meta"]!.AsObject().Remove("links");
            return @default;
        }
    }

    [Theory]
    [MemberData(nameof(Resources))]
    public async Task Paginated_resource_collections_answer_Laravels_links_and_meta(int index)
    {
        var record = M23Recording.Section("resources")[index]!;
        var request = M23Http.RequestFor("http://localhost/items?page=2&sort=title");
        await using var db = database.Create();
        var query = db.Items.OrderBy(i => i.Id).Select(i => new M23ItemRow(i.Id, i.Title));
        PaginatorBase paginator;
        IReadOnlyList<M23ItemRow> rows;
        switch ((string)record["kind"]!)
        {
            case "paginate":
                var lengthAware = await query.PaginateAsync(request, 5);
                (paginator, rows) = (lengthAware, lengthAware.Items);
                break;
            case "simplePaginate":
                var simple = await query.SimplePaginateAsync(request, 5);
                (paginator, rows) = (simple, simple.Items);
                break;
            default:
                var cursor = await db.Items.OrderBy(i => i.Id).CursorPaginateAsync(request, 5);
                var mapped = cursor.Through(static i => new M23ItemRow(i.Id, i.Title));
                (paginator, rows) = (mapped, mapped.Items);
                break;
        }
        var items = rows.Select(static r => (JsonResource)new ItemResource(r)).ToArray();
        JsonResource resource = (string)record["variant"]! switch
        {
            "collection" => new ResourceCollection(paginator, items),
            "custom" => new ItemCollection(paginator, items),
            "customInfo" => new CustomInfoCollection(paginator, items),
            "preserveQuery" => new ResourceCollection(paginator, items).PreserveQuery(),
            "withQuery" => new ResourceCollection(paginator, items).WithQuery([new("sort", "votes"), new("page", "7")]),
            _ => new ResourceCollection(paginator, items).Additional(new JsonObject { ["meta"] = new JsonObject { ["extra"] = 1 }, ["status"] = "ok" }),
        };
        var response = resource.ToResponse(request);
        Assert.Equal((int)record["status"]!, response.StatusCode);
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        await response.WriteToAsync(context.Response, CancellationToken.None);
        var body = System.Text.Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        M23Http.AssertSameJson((string)record["body"]!, body, $"{record["kind"]}/{record["variant"]}");
    }
}

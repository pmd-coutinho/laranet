using System.Text.Json.Nodes;
using LaraNet.Core.Pagination;
using Xunit;

namespace LaraNet.Tests.Database;

/// <summary>
/// M23: <c>Links()</c> renders Laravel's Tailwind, Bootstrap 3, 4 and 5 views, ported to the Blade dialect, to the same
/// bytes as Laravel 12, for length-aware, simple and cursor paginators (recorded by conformance/m23-laravel).
/// </summary>
[Collection("M23PaginationDefaults")]
public sealed class PaginationViewsM23Tests
{
    public static TheoryData<int> Cases()
    {
        var data = new TheoryData<int>();
        for (var i = 0; i < M23Recording.Section("html").Count; i++)
            data.Add(i);
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Links_render_Laravels_html_byte_for_byte(int index)
    {
        var record = M23Recording.Section("html")[index]!;
        var view = "pagination::" + (string)record["view"]!;
        var state = record["state"]!;
        var html = (string)record["kind"]! switch
        {
            "lengthAware" => LengthAware(record, state).ToHtml(view),
            "simple" => Simple(state).ToHtml(view),
            _ => CursorPage(state).ToHtml(view),
        };
        Assert.Equal((string)record["html"]!, html);
    }

    [Fact]
    public void Every_view_is_registered_and_the_default_views_are_Laravels()
    {
        foreach (var name in new[] { "tailwind", "simple-tailwind", "bootstrap-4", "simple-bootstrap-4", "bootstrap-5", "simple-bootstrap-5", "default", "simple-default" })
            Assert.True(PaginationViews.Has("pagination::" + name), name);
        Assert.Equal("pagination::tailwind", Paginator.DefaultView);
        Assert.Equal("pagination::simple-tailwind", Paginator.DefaultSimpleView);
    }

    private static PaginatorOptions Path => new() { Path = "http://localhost/items" };

    internal static LengthAwarePaginator<int> LengthAware(JsonNode record, JsonNode state)
    {
        var count = (int)record["items"]!;
        var paginator = new LengthAwarePaginator<int>(Enumerable.Range(1, count).ToArray(), (long)state["total"]!, (int)state["perPage"]!, (int)state["page"]!, Path);
        if (state["onEachSide"] is { } side)
            paginator.OnEachSide((int)side);
        if (state["query"] is JsonObject query)
            paginator.Appends(query.Select(static p => new KeyValuePair<string, object?>(p.Key, (string?)p.Value)));
        if (state["fragment"] is { } fragment)
            paginator.Fragment((string)fragment!);
        return paginator;
    }

    internal static Paginator<int> Simple(JsonNode state)
    {
        var items = (int)state["items"]!;
        return new Paginator<int>(Enumerable.Range(1, items).ToArray(), (int)state["perPage"]!, (int)state["page"]!, Path);
    }

    internal static CursorPaginator<int> CursorPage(JsonNode state)
    {
        var cursor = state["cursor"] is JsonObject c ? new Cursor([new("id", (long)c["id"]!)], (bool)c["next"]!) : null;
        var items = Enumerable.Range(1, (int)state["items"]!).ToArray();
        return new CursorPaginator<int>(items, 10, cursor, ["id"], static (item, _) => item, Path);
    }
}

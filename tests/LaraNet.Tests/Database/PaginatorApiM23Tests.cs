using System.Text.Json.Nodes;
using LaraNet.Core.Pagination;
using Xunit;

namespace LaraNet.Tests.Database;

/// <summary>M23: the paginators' own API beside their JSON: Through, URLs, items, elements, Links and argument checks.</summary>
[Collection("M23PaginationDefaults")]
public sealed class PaginatorApiM23Tests
{
    private static readonly PaginatorOptions Items = new() { Path = "http://localhost/items" };

    [Fact]
    public void Through_maps_the_items_and_keeps_the_page_links_and_query()
    {
        var page = new LengthAwarePaginator<int>([4, 5, 6], 30, 3, 2, Items).Appends("sort", "a").Fragment("top");
        var mapped = page.Through(static i => "#" + i);
        Assert.Equal(["#4", "#5", "#6"], mapped.Items);
        Assert.Equal(page.Total, mapped.Total);
        Assert.Equal("http://localhost/items?sort=a&page=3#top", mapped.NextPageUrl);
        Assert.Equal(M23Http.Serialize(page).Replace("[4,5,6]", "[\"#4\",\"#5\",\"#6\"]", StringComparison.Ordinal), M23Http.Serialize(mapped));

        var simple = new Paginator<int>([1, 2, 3, 4], 3, 1, Items).Through(static i => i * 10);
        Assert.Equal([10, 20, 30], simple.Items);
        Assert.True(simple.HasMorePages());

        var cursor = new CursorPaginator<int>([1, 2, 3, 4], 3, null, ["id"], static (i, _) => i, Items);
        var cursorMapped = cursor.Through(static i => i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(cursor.NextCursor()!.Encode(), cursorMapped.NextCursor()!.Encode());
        Assert.Equal(new Cursor([new("id", 3L)]).Encode(), cursor.GetCursorForItem(3).Encode());
    }

    [Fact]
    public void Urls_items_and_elements_are_Laravels()
    {
        var page = new LengthAwarePaginator<int>(Enumerable.Range(41, 10).ToArray(), 300, 10, 5, Items);
        Assert.Equal(41, page.FirstItem());
        Assert.Equal(50, page.LastItem());
        Assert.Equal(30, page.LastPage);
        Assert.Equal("http://localhost/items?page=1", page.Url(0));
        Assert.Equal([new(2, "http://localhost/items?page=2"), new(3, "http://localhost/items?page=3")], page.GetUrlRange(2, 3));
        var elements = page.Elements();
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10], elements[0].Pages.Select(static p => p.Key));
        Assert.True(elements[1].IsSeparator);
        Assert.Equal("...", elements[1].Separator);
        Assert.Equal([29, 30], elements[2].Pages.Select(static p => p.Key));
        Assert.False(page.OnFirstPage());
        Assert.False(page.OnLastPage());

        var empty = new LengthAwarePaginator<int>([], 0, 10, 1, Items);
        Assert.Null(empty.FirstItem());
        Assert.False(empty.HasPages());
        Assert.Equal(1, empty.LastPage);
        Assert.Equal("", empty.ToHtml());
    }

    [Fact]
    public void Links_is_html_content_that_renders_the_default_or_named_view()
    {
        var page = new LengthAwarePaginator<int>([1, 2], 20, 2, 1, Items);
        Assert.Equal(page.ToHtml(), page.Links().ToString());
        Assert.Equal(page.ToHtml("pagination::bootstrap-4"), page.Links("pagination::bootstrap-4").ToString());
        Paginator.UseBootstrapFive();
        try
        {
            Assert.Equal(page.ToHtml("pagination::bootstrap-5"), page.Links().ToString());
            Assert.Equal(new Paginator<int>([1, 2, 3], 2, 1, Items).ToHtml("pagination::simple-bootstrap-5"), new Paginator<int>([1, 2, 3], 2, 1, Items).Links().ToString());
        }
        finally
        {
            Paginator.UseTailwind();
        }
        var error = Assert.Throws<InvalidOperationException>(() => page.ToHtml("pagination::nope"));
        Assert.Contains("Views/vendor/pagination/nope.blade.html", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Paginators_check_their_arguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LengthAwarePaginator<int>([], 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Paginator<int>([], -1));
        Assert.Throws<ArgumentNullException>(() => new LengthAwarePaginator<int>(null!, 0, 10));
        // A paginator is a JSON object, not a JSON array, even though it enumerates its items.
        Assert.IsType<JsonObject>(JsonNode.Parse(M23Http.Serialize(new Paginator<int>([1], 10, 1, Items))));
        Assert.Equal([1, 2], (IEnumerable<int>)new Paginator<int>([1, 2], 10, 1, Items).Items);
    }
}

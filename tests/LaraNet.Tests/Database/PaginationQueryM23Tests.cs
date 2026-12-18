using LaraNet.Core.Pagination;
using LaraNet.Data.Eloquent;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LaraNet.Tests.Database;

/// <summary>
/// M23: the paginators send no more queries than Laravel's (one count and one page; one page of perPage + 1; one
/// keyset page), and a cursor can neither name a column nor add SQL: only the query's order columns are read from it,
/// and their values are parameters.
/// </summary>
public sealed class PaginationQueryM23Tests(M23ItemsDatabase database) : IClassFixture<M23ItemsDatabase>
{
    [Fact]
    public async Task Paginate_sends_one_count_and_one_page_query()
    {
        var counter = new M23CommandCounter();
        await using var db = database.Create(counter);
        var page = await db.Items.OrderBy(i => i.Id).PaginateAsync(M23Http.RequestFor("http://localhost/items?page=3"), 10);
        Assert.Equal([21, 22, 23, 24, 25, 26, 27, 28, 29, 30], page.Items.Select(static i => i.Id));
        Assert.Equal(47, page.Total);
        Assert.Collection(counter.Commands,
            static count => Assert.Contains("COUNT(*)", count, StringComparison.OrdinalIgnoreCase),
            static rows => Assert.Contains("LIMIT", rows, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Paginate_skips_the_page_query_when_the_count_is_zero_and_the_count_when_the_total_is_given()
    {
        var counter = new M23CommandCounter();
        await using var db = database.Create(counter);
        var empty = await db.EmptyItems.OrderBy(i => i.Id).PaginateAsync(M23Http.RequestFor("http://localhost/items"), 10);
        Assert.Empty(empty.Items);
        Assert.Contains("COUNT(*)", Assert.Single(counter.Commands), StringComparison.OrdinalIgnoreCase);

        counter.Reset();
        var given = await db.Items.OrderBy(i => i.Id).PaginateAsync(M23Http.RequestFor("http://localhost/items"), 10, total: 100);
        Assert.Equal(100, given.Total);
        Assert.DoesNotContain("COUNT(*)", Assert.Single(counter.Commands), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Simple_paginate_sends_one_query_for_one_item_more_than_the_page()
    {
        var counter = new M23CommandCounter();
        await using var db = database.Create(counter);
        var page = await db.Items.OrderBy(i => i.Id).SimplePaginateAsync(M23Http.RequestFor("http://localhost/items?page=5"), 10);
        Assert.Equal([41, 42, 43, 44, 45, 46, 47], page.Items.Select(static i => i.Id));
        Assert.False(page.HasMorePages());
        var sql = Assert.Single(counter.Commands);
        Assert.DoesNotContain("COUNT", sql, StringComparison.OrdinalIgnoreCase);

        counter.Reset();
        var full = await db.Items.OrderBy(i => i.Id).SimplePaginateAsync(M23Http.RequestFor("http://localhost/items?page=4"), 10);
        Assert.Equal(10, full.Count);
        Assert.True(full.HasMorePages());
        Assert.Single(counter.Commands);
    }

    [Fact]
    public async Task Cursor_paginate_sends_one_keyset_query_with_parameters()
    {
        var counter = new M23CommandCounter();
        await using var db = database.Create(counter);
        var cursor = new Cursor([new("score", 2L), new("id", 26L)]);
        var page = await db.Items.OrderByDescending(i => i.Score).ThenBy(i => i.Id)
            .CursorPaginateAsync(M23Http.RequestFor("http://localhost/items?cursor=" + cursor.Encode()), 5);
        // score 2 after id 26, then score 1 ...
        var expected = Enumerable.Range(1, 47).Select(static i => (Id: i, Score: i * 7 % 5))
            .OrderByDescending(static i => i.Score).ThenBy(static i => i.Id)
            .SkipWhile(static i => !(i.Score == 2 && i.Id == 26)).Skip(1).Take(5).Select(static i => i.Id);
        Assert.Equal(expected, page.Items.Select(static i => i.Id));
        var sql = Assert.Single(counter.Commands);
        Assert.Contains("WHERE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ORDER BY", sql, StringComparison.OrdinalIgnoreCase);
        // The cursor's values are parameters, not literals.
        Assert.DoesNotContain("26", sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cursor_cannot_name_a_column_or_add_sql()
    {
        var counter = new M23CommandCounter();
        await using var db = database.Create(counter);
        // Extra parameters are ignored: only the order columns are read.
        var injected = new Cursor([new("id; DROP TABLE items; --", 1L), new("title", "x' OR '1'='1"), new("id", 40L)]);
        var page = await db.Items.OrderBy(i => i.Id).CursorPaginateAsync(M23Http.RequestFor("http://localhost/items?cursor=" + injected.Encode()), 5);
        Assert.Equal([41, 42, 43, 44, 45], page.Items.Select(static i => i.Id));
        var sql = Assert.Single(counter.Commands);
        Assert.DoesNotContain("DROP", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("OR '1'", sql, StringComparison.Ordinal);
        // The next cursor names the order column only.
        Assert.Equal(["id"], page.NextCursor()!.Parameters.Select(static p => p.Key));

        // A string value for a string order column is a parameter too.
        counter.Reset();
        var text = new Cursor([new("title", "Item 1' OR 1=1 --")]);
        var byTitle = await db.Items.OrderBy(i => i.Title).CursorPaginateAsync(M23Http.RequestFor("http://localhost/items?cursor=" + text.Encode()), 3);
        Assert.Equal(["Item 10", "Item 11", "Item 12"], byTitle.Items.Select(static i => i.Title));
        Assert.DoesNotContain("OR 1=1", Assert.Single(counter.Commands), StringComparison.Ordinal);
        Assert.Equal(47, await db.Items.CountAsync());
    }

    [Fact]
    public async Task A_cursor_of_the_wrong_shape_is_an_invalid_cursor()
    {
        await using var db = database.Create();
        var query = db.Items.OrderBy(i => i.Id);
        foreach (var cursor in new[]
        {
            new Cursor([new("title", "Item 3")]),     // no value for the order column
            new Cursor([new("id", "5 OR 1=1")]),      // not an integer
            new Cursor([new("id", 1.5)]),             // not an integer
            new Cursor([new("id", true)]),            // not an integer
            new Cursor([new("id", null)]),            // null for a non-null column
            new Cursor([new("id", long.MaxValue)]),   // out of range
        })
        {
            await Assert.ThrowsAsync<InvalidCursorException>(() => query.CursorPaginateAsync(null, 5, cursor: cursor));
        }
    }

    [Fact]
    public async Task Cursor_pagination_rejects_an_order_it_cannot_key()
    {
        await using var db = database.Create();
        await Assert.ThrowsAsync<CursorPaginationException>(() => db.Items.OrderBy(i => i.Score * 2).CursorPaginateAsync(null, 5));
        await Assert.ThrowsAsync<CursorPaginationException>(() => db.Items.OrderBy(i => i.Id).Where(i => i.Score > 1).CursorPaginateAsync(null, 5));
        await Assert.ThrowsAsync<CursorPaginationException>(() => db.Items.OrderBy(i => i.Id).ThenBy(i => i.Id).CursorPaginateAsync(null, 5));
        // Ordered after Where is fine.
        var page = await db.Items.Where(i => i.Score > 1).OrderBy(i => i.Id).CursorPaginateAsync(null, 5);
        Assert.Equal(5, page.Count);
        Assert.All(page.Items, static i => Assert.True(i.Score > 1));
    }
}

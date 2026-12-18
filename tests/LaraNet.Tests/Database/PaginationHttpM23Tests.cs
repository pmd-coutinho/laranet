using System.Text;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Pagination;
using LaraNet.Core.Queue;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Data.Eloquent;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LaraNet.Tests.Database;

/// <summary>
/// M23: how pagination and the model conveniences answer over HTTP: FindOrFail's 404 (Laravel's JSON body), a cursor
/// a client tampered with is a 400 and never a 500, the web group renders the 404 page; and the Inertia scroll
/// metadata of the paginators.
/// </summary>
public sealed class PaginationHttpM23Tests(M23ItemsDatabase database) : IClassFixture<M23ItemsDatabase>
{
    private Application Build(bool web = false) => Application.Configure()
        .WithServices(s =>
        {
            if (web)
                s.AddWeb();
        })
        .WithRoutes(routes => routes.Map(r =>
        {
            r.Get("/items/{id}", async (_, request) =>
            {
                await using var db = database.Create();
                var item = await db.Items.FindOrFailAsync(int.Parse(request.RouteValues.GetString("id")!));
                return Response.Text(item.Title);
            });
            r.Get("/items", async (_, request) =>
            {
                await using var db = database.Create();
                var page = await db.Items.OrderBy(i => i.Id).CursorPaginateAsync(request, 5);
                return Response.Text(string.Join(',', page.Items.Select(static i => i.Id)));
            });
            if (web)
                r.Web().Group(w => w.Get("/web/items/{id}", async (_, request) =>
                {
                    await using var db = database.Create();
                    var item = await db.Items.FindOrFailAsync(int.Parse(request.RouteValues.GetString("id")!));
                    return Response.Text(item.Title);
                }));
        }))
        .Build();

    private static async Task<string> BodyAsync(Response response)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        await response.WriteToAsync(context.Response, CancellationToken.None);
        return Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
    }

    [Fact]
    public async Task FindOrFail_answers_404_with_Laravels_json_body()
    {
        await using var app = Build();
        var found = await app.Kernel.HandleAsync(M23Http.RequestFor("http://localhost/items/3", "application/json"), default);
        Assert.Equal(200, found.StatusCode);
        Assert.Equal("Item 3", found.TextBody);

        var response = await app.Kernel.HandleAsync(M23Http.RequestFor("http://localhost/items/99", "application/json"), default);
        var recorded = M23Recording.Laravel["notFoundJson"]!;
        Assert.Equal((int)recorded["status"]!, response.StatusCode);
        // Laravel names the model class; the C# class here is LaraNet.Tests.Database.M23Item where Laravel's is Item.
        var body = (await BodyAsync(response)).Replace(typeof(M23Item).FullName!, "Item", StringComparison.Ordinal);
        Assert.Equal((string)recorded["body"]!, body);
    }

    [Theory]
    [InlineData("not a cursor")]
    [InlineData("e30")] // {} : no direction
    [InlineData("eyJpZCI6WzEsMl0sIl9wb2ludHNUb05leHRJdGVtcyI6dHJ1ZX0")] // {"id":[1,2],...}
    [InlineData("eyJpZCI6IjUgT1IgMT0xIiwiX3BvaW50c1RvTmV4dEl0ZW1zIjp0cnVlfQ")] // {"id":"5 OR 1=1",...}
    [InlineData("eyJzY29yZSI6MSwiX3BvaW50c1RvTmV4dEl0ZW1zIjp0cnVlfQ")] // {"score":1,...}: no value for id
    [InlineData("eyJpZCI6MS41LCJfcG9pbnRzVG9OZXh0SXRlbXMiOnRydWV9")] // {"id":1.5,...}
    [InlineData("eyJpZCI6OTk5OTk5OTk5OTk5OTk5OTk5LCJfcG9pbnRzVG9OZXh0SXRlbXMiOnRydWV9")] // id overflows int
    public async Task A_tampered_cursor_answers_400_not_500(string cursor)
    {
        await using var app = Build();
        var response = await app.Kernel.HandleAsync(M23Http.RequestFor("http://localhost/items?cursor=" + Uri.EscapeDataString(cursor), "application/json"), default);
        Assert.Equal(400, response.StatusCode);
        Assert.Contains("\"message\"", await BodyAsync(response), StringComparison.Ordinal);

        var valid = await app.Kernel.HandleAsync(M23Http.RequestFor("http://localhost/items?cursor=" + new Cursor([new("id", 5L)]).Encode()), default);
        Assert.Equal(200, valid.StatusCode);
        Assert.Equal("6,7,8,9,10", valid.TextBody);
    }

    [Fact]
    public async Task The_web_group_renders_the_404_page_and_json_when_json_is_wanted()
    {
        await using var app = Build(web: true);
        var html = await app.Kernel.HandleAsync(M23Http.RequestFor("http://localhost/web/items/99", "text/html"), default);
        Assert.Equal(404, html.StatusCode);
        Assert.StartsWith("text/html", html.ContentType, StringComparison.Ordinal);
        Assert.DoesNotContain("No query results", await BodyAsync(html), StringComparison.Ordinal);

        var json = await app.Kernel.HandleAsync(M23Http.RequestFor("http://localhost/web/items/99", "application/json"), default);
        Assert.Equal(404, json.StatusCode);
        Assert.Contains("No query results for model [" + typeof(M23Item).FullName + "] 99", await BodyAsync(json), StringComparison.Ordinal);
    }

    [Fact]
    public void ModelNotFoundException_messages_are_Laravels()
    {
        Assert.Equal("No query results for model [Item] 99", new ModelNotFoundException("Item", "99").Message);
        Assert.Equal("No query results for model [Item].", new ModelNotFoundException("Item", "").Message);
        Assert.Equal("No query results for model [Item] 98, 99, 98", new ModelNotFoundException("Item", ["98", "99", "98"]).Message);
    }

    [Fact]
    public async Task Paginators_give_Inertia_scroll_metadata_as_Laravels_inertia_adapter_does()
    {
        await using var db = database.Create();
        var query = db.Items.OrderBy(i => i.Id);

        IInertiaScrollable first = await query.PaginateAsync(M23Http.RequestFor("http://localhost/items"), 10);
        Assert.Equal(new ScrollMetadata("page", null, 2, 1), first.InertiaScrollMetadata);
        IInertiaScrollable last = await query.PaginateAsync(M23Http.RequestFor("http://localhost/items?page=5"), 10);
        Assert.Equal(new ScrollMetadata("page", 4, null, 5), last.InertiaScrollMetadata);
        IInertiaScrollable simple = await query.SimplePaginateAsync(M23Http.RequestFor("http://localhost/items?p=2"), 10, "p");
        Assert.Equal(new ScrollMetadata("p", 1, 3, 2), simple.InertiaScrollMetadata);

        // Cursor: the cursor name, the encoded previous and next cursors, and the current cursor (1 on the first page).
        var start = await query.CursorPaginateAsync(M23Http.RequestFor("http://localhost/items"), 10);
        Assert.Equal(new ScrollMetadata("cursor", null, start.NextCursor()!.Encode(), 1), ((IInertiaScrollable)start).InertiaScrollMetadata);
        var nextUri = "http://localhost/items?cursor=" + start.NextCursor()!.Encode();
        var second = await query.CursorPaginateAsync(M23Http.RequestFor(nextUri), 10);
        var metadata = ((IInertiaScrollable)second).InertiaScrollMetadata;
        Assert.Equal("cursor", metadata.PageName);
        Assert.Equal(second.PreviousCursor()!.Encode(), metadata.PreviousPage);
        Assert.Equal(second.NextCursor()!.Encode(), metadata.NextPage);
        Assert.Equal(start.NextCursor()!.Encode(), metadata.CurrentPage);
    }
}

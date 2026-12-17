using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Resources;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Generated;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Routing;

public enum M21Category { Draft, Published }
public record M21Parent(string Name);
public record M21Post(string Slug);

public sealed class M21ParentBinder : IRouteModelBinder<M21Parent,string>
{
    public ValueTask<M21Parent?> BindAsync(string key, CancellationToken ct = default)
        => ValueTask.FromResult<M21Parent?>(new(key));
}

public sealed class M21Binder : IKeyedRouteModelBinder<M21Post,string>, IScopedRouteModelBinder<M21Parent,M21Post,string>,
    ITrashedRouteModelBinder<M21Post,string>, IResourcePolicy<M21Parent,M21Post>
{
    public ValueTask<M21Post?> BindAsync(string key, string field, CancellationToken ct = default)
        => ValueTask.FromResult<M21Post?>(field == "slug" && key != "deleted" ? new(key) : null);

    public ValueTask<M21Post?> BindAsync(M21Parent parent, string key, string? field, CancellationToken ct = default)
        => ValueTask.FromResult<M21Post?>(parent.Name == "alice" && field == "slug" ? new(key) : null);

    public ValueTask<M21Post?> BindTrashedAsync(string key, string? field = null, CancellationToken ct = default)
        => ValueTask.FromResult<M21Post?>(field == "slug" ? new(key) : null);

    public PolicyResult Authorize(M21Parent user, M21Post resource, string ability)
        => user.Name == resource.Slug && ability == "read" ? PolicyResult.Allow() : PolicyResult.Deny();
}

public class M21Marker : LaraNet.Core.Http.IMiddleware
{
    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
        => (await next(request)).WithHeader("X-Action", "show");
}

[Resource("authors.posts", Only = ["show"], Parameters = ["posts=post:slug"], Scoped = true, Missing = nameof(Missing))]
[Middleware<M21Marker>(Only = ["show"])]
public class M21Controller
{
    public static Response Missing(Request request) => Response.Redirect("/missing");
    public Response Show(M21Parent author, M21Post post) => Response.Text(author.Name + "/" + post.Slug);
    [Get("/m21/post/{post:slug}")]
    public Response Post(M21Post post) => Response.Text(post.Slug);
    [Get("/m21/state/{state}")]
    public Response State(M21Category state) => Response.Text(state.ToString());
    [Get("/m21/page/{page:int?}")]
    public Response Page(int? page) => Response.Text(page?.ToString() ?? "first");
    [Get("/m21/hello/{name?}")]
    public Response Hello(string name = "guest") => Response.Text(name);
}

[Invoke("/m21/invoke")]
public class M21Invokable
{
    public Response Invoke() => Response.Text("invoked");
}

public class RoutingM21Tests
{
    private static ServiceProvider Services()
    {
        var services = new ServiceCollection();
        GeneratedRouteRegistry.RegisterControllers(services);
        services.AddKeyedRouteModelBinder<M21Post,string,M21Binder>();
        services.AddScopedRouteModelBinder<M21Parent,M21Post,string,M21Binder>();
        services.AddPolicy<M21Parent,M21Post,M21Binder>();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task GeneratedActions()
    {
        var router = new RadixRouter();
        GeneratedRouteRegistry.MapRoutes(router);
        router.Get("/m21/trashed/{post:slug}", GeneratedDispatchers.M21Controller_Post).WithTrashed();
        await using var services = Services();
        var kernel = new HttpKernel(services,router);
        ValueTask<Response> Get(string path) => kernel.HandleAsync(Request.Create("GET",path),default);
        var ok = await Get("/authors/alice/posts/first");
        Assert.Equal("alice/first",ok.TextBody);
        Assert.Equal("show",ok.GetHeader("X-Action"));
        Assert.Equal("/missing",(await Get("/authors/bob/posts/first")).GetHeader("Location"));
        Assert.Equal("first",(await Get("/m21/post/first")).TextBody);
        Assert.Null((await Get("/m21/post/first")).GetHeader("X-Action"));
        Assert.Equal(404,(await Get("/m21/post/deleted")).StatusCode);
        Assert.Equal("deleted",(await Get("/m21/trashed/deleted")).TextBody);
        Assert.Equal("Published",(await Get("/m21/state/published")).TextBody);
        Assert.Equal(404,(await Get("/m21/state/9")).StatusCode);
        Assert.Equal("first",(await Get("/m21/page")).TextBody);
        Assert.Equal("42",(await Get("/m21/page/42")).TextBody);
        Assert.Equal("guest",(await Get("/m21/hello")).TextBody);
        Assert.Equal("invoked",(await Get("/m21/invoke")).TextBody);
        Assert.Equal("/authors/alice/posts/abc",new UrlGenerator(router).Route("authors.posts.show",("author","alice"),("post","abc")));
    }

    [Fact]
    public async Task Policies()
    {
        var router = new RadixRouter();
        RouteHandler Read = GeneratedDispatchers.M21Controller_Post;
        router.Get("/post/{post:slug}", Read).Can<M21Parent,M21Post>("read","post");
        router.Prefix("/group").Can<M21Parent,M21Post>("read","post").Group(g => g.Get("/{post:slug}",Read));
        await using var services = Services();
        var kernel = new HttpKernel(services,router);
        foreach (var prefix in new[] {"/post","/group"})
        {
            var request = Request.Create("GET",prefix+"/alice");
            Assert.Equal(401,(await kernel.HandleAsync(request,default)).StatusCode);
            request.SetUser(new M21Parent("bob"));
            Assert.Equal(403,(await kernel.HandleAsync(request,default)).StatusCode);
            request.SetUser(new M21Parent("alice"));
            Assert.Equal("alice",(await kernel.HandleAsync(request,default)).TextBody);
        }
    }

    [Fact]
    public async Task GroupsAndViews()
    {
        var r = new RadixRouter();
        r.Prefix("/admin").Name("admin.").Group(g =>
        {
            g.View("/home/{name?}", q => Response.Html(q.CurrentRouteName()!), 201, new Dictionary<string,string>{{"X-Test","yes"}}).Name("home");
            g.Fallback((_,_) => ValueTask.FromResult(Response.Text("admin")));
        });
        Assert.Equal("/admin/home", new UrlGenerator(r).Route("admin.home"));
        await using var services = Services();
        var kernel = new HttpKernel(services,r);
        var view = await kernel.HandleAsync(Request.Create("GET","/admin/home"),default);
        Assert.Equal(201,view.StatusCode);
        Assert.Equal("admin.home",view.TextBody);
        Assert.Equal("yes",view.GetHeader("X-Test"));
        Assert.Equal("admin", (await kernel.HandleAsync(Request.Create("GET","/admin/unknown"),default)).TextBody);
        Assert.False(r.Match("GET","/elsewhere").IsMatch);
    }

    [Fact]
    public async Task Downloads()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file,"0123456789");
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = "GET";
            ctx.Request.Headers.Range = "bytes=3-5";
            ctx.Response.Body = new MemoryStream();
            await Response.Download(file,"café.txt").WriteToAsync(ctx.Response,default);
            Assert.Equal(206,ctx.Response.StatusCode);
            Assert.Contains("caf%C3%A9.txt",ctx.Response.Headers.ContentDisposition.ToString());
            Assert.Equal("345"u8.ToArray(),((MemoryStream)ctx.Response.Body).ToArray());
            ctx.Response.Body = new MemoryStream();
            var stream = Response.StreamDownload((body,ct) => body.WriteAsync("stream"u8.ToArray(),ct).AsTask(),"file.txt");
            await stream.WriteToAsync(ctx.Response,default);
            Assert.Equal("stream"u8.ToArray(),((MemoryStream)ctx.Response.Body).ToArray());
            Assert.Contains("attachment",ctx.Response.Headers.ContentDisposition.ToString());
            Assert.Equal(204,Response.NoContent().StatusCode);
        }
        finally { File.Delete(file); }
    }

    private sealed class CustomCollection() : ResourceCollection([])
    {
        protected override System.Text.Json.Nodes.JsonObject With(Request request) => new() { ["total"] = 0 };
        protected override Response WithResponse(Request request, Response response) => response.WithHeader("X-Count", "0");
    }

    [Fact]
    public void ConditionalFields()
    {
        var response = new CustomCollection().ToResponse(Request.Create("GET","/"));
        Assert.Equal("0",response.GetHeader("X-Count"));
        Assert.Equal("""{"data":[],"total":0}""", ((System.Text.Json.Nodes.JsonObject)response.JsonPayload!).ToJsonString());
        var obj = new ResourceObject().WhenCounted("count",0).WhenCounted("absent",null)
            .WhenLoaded("loaded",true,() => null).WhenLoaded("missing",false,() => throw new Exception());
        Assert.Equal("""{"count":0,"loaded":null}""",obj.Fields.ToJsonString());
    }
}

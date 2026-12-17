using LaraNet.Core.Http;
using LaraNet.Core.Http.Resources;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using System.Text;

var router = new RadixRouter();
GeneratedRouteRegistry.MapRoutes(router);
var services = new ServiceCollection();
GeneratedRouteRegistry.RegisterControllers(services);
await using var provider = services.BuildServiceProvider();
var kernel = new HttpKernel(provider, router);
foreach (var (method, path, status, expected) in new[]
{
    ("GET", "/photos/10", 200, """{"data":{"id":"10","active":true}}"""),
    ("HEAD", "/photos/10", 200, ""),
    ("DELETE", "/photos/10", 405, """{"message":"The DELETE method is not supported for route photos\/10. Supported methods: GET, HEAD."}"""),
    ("GET", "/photos", 200, "stream")
})
{
    var ctx = new DefaultHttpContext();
    ctx.Request.Method = method;
    ctx.Request.Path = path;
    ctx.Response.Body = new MemoryStream();
    await kernel.HandleAsync(new Request(ctx.Request), default, ctx.Response);
    var actual = Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());
    if (ctx.Response.StatusCode != status || actual != expected ||
        status == 405 && ctx.Response.Headers.Allow != "GET, HEAD")
        throw new Exception($"{method} {path}: {ctx.Response.StatusCode} {actual}");
}
Console.WriteLine("OK: generated resources, conditional JSON, HEAD, 405 and stream");

[ApiResource("photos", Only = ["index", "show"])]
public class PhotoController
{
    public Response Show(string photo, Request request) => new PhotoResource(photo).ToResponse(request);
    public Response Index() => Response.Stream((body, ct) => body.WriteAsync("stream"u8.ToArray(), ct).AsTask());
}

public class PhotoResource(string id) : JsonResource<string>(id)
{
    protected override ResourceObject ToArray(Request request) =>
        new ResourceObject().Add("id", Model).When("active", Model == "10", true).When("missing", false, 1);
}

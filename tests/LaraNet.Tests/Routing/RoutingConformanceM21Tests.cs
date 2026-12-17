using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Http.Resources;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using static LaraNet.Tests.RouteDiagnosticsM6Tests;

namespace LaraNet.Tests.Routing;

public class RoutingConformanceM21Tests
{
    private static readonly JsonNode Recording = JsonNode.Parse(File.ReadAllText(Path.Combine(
        AppContext.BaseDirectory, "../../../../../conformance/m21-laravel/recorded/laravel.json")))!;

    private static DefaultHttpContext Context(string method = "GET", string path = "/")
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private static string Body(DefaultHttpContext ctx) => Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());

    private static async Task<string> Render(Response response)
    {
        var ctx = Context();
        await response.WriteToAsync(ctx.Response, default);
        return Body(ctx);
    }

    [Theory]
    [InlineData("method_handling")]
    [InlineData("optional_and_constraints")]
    [InlineData("fallback_and_redirects")]
    public async Task HttpCases(string section)
    {
        var r = new RadixRouter();
        static RouteHandler Text(string body, int status = 200) => (_, _) => ValueTask.FromResult(Response.Text(body, status));
        static RouteHandler Param(string prefix, string key) => (_, request) => ValueTask.FromResult(Response.Text(prefix + ":" + request.RouteParam(key)));
        if (section == "method_handling")
        {
            r.Get("/articles", Text("list")).Post("/articles", Text("created")).Get("/only-get", Text("hello"))
                .Put("/only-put", Text("updated")).Delete("/multi/{id}", Param("del","id"))
                .Patch("/multi/{id}", Param("patch","id")).Get("/multi/{id}", Param("get","id"))
                .Options("/custom-options", Text("custom-opt")).Get("/custom-options", Text("get-opt"));
        }
        else if (section == "optional_and_constraints")
        {
            r.Get("/docs/{path}", Param("docs","path")).Where("path",".*");
            r.Pattern("globalId", "[0-9]+");
            r.Get("/users/{name?}", Param("user","name")).Defaults("name","guest");
            r.Get("/archive/{year?}/{month?}", (_, q) => ValueTask.FromResult(Response.Text($"archive:{q.RouteParam("year")}/{q.RouteParam("month")}")))
                .Defaults("year","all").Defaults("month","00");
            r.Get("/num/{id}", Param("num","id")).WhereNumber("id");
            r.Get("/alpha/{code}", Param("alpha","code")).WhereAlpha("code");
            r.Get("/alnum/{code}", Param("alnum","code")).WhereAlphaNumeric("code");
            r.Get("/uuid/{id}", Param("uuid","id")).WhereUuid("id");
            r.Get("/ulid/{id}", Param("ulid","id")).WhereUlid("id");
            r.Get("/in/{cat}", Param("in","cat")).WhereIn("cat","movie","song","painting");
            r.Get("/regex/{slug}", Param("regex","slug")).Where("slug","[a-z0-9-]+");
            r.Get("/global/{globalId}", Param("global","globalId"));
        }
        else
        {
            r.Get("/home",Text("home")).Redirect("/here","/there").Redirect("/here-307","/there",307)
                .PermanentRedirect("/old","/new").Fallback(Text("fallback-body",404));
        }
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var kernel = new HttpKernel(provider,r);
        foreach (var x in Recording[section]!.AsArray())
        {
            var ctx = Context(x!["method"]?.ToString() ?? "GET", x["uri"]!.ToString());
            await kernel.HandleAsync(new Request(ctx.Request),default,ctx.Response);
            Assert.Equal((int)x["status"]!, ctx.Response.StatusCode);
            if (section == "method_handling") Assert.Equal(x["allow"]?.ToString() ?? "", ctx.Response.Headers.Allow.ToString());
            if (x["location"] != null) Assert.Equal(x["location"]!.ToString(), ctx.Response.Headers.Location.ToString());
            else if (x["body"] != null) Assert.Equal(x["body"]!.ToString(), Body(ctx));
        }
    }

    [Fact]
    public void PlainMatchAllocatesNothing()
    {
        var r = new RadixRouter();
        r.Get("/plain", (_,_) => ValueTask.FromResult(Response.Empty()));
        for (int i = 0; i < 1000; i++) r.Match("GET","/plain");
        var before = GC.GetAllocatedBytesForCurrentThread();
        var matches = 0;
        for (int i = 0; i < 10000; i++) if (r.Match("GET","/plain").IsMatch) matches++;
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(10000,matches);
        Assert.Equal(0,bytes);
    }

    [Fact]
    public void ResourceNamesMatchEnglishInflector()
    {
        foreach (var (word,singular) in Recording["singular"]!.AsObject())
        {
            var (diagnostics, source) = RunGenerator($$"""
                [Resource("{{word}}", Only=["show"])]
                public class Word { public Response Show(Request request) => Response.Empty(); }
                """);
            Assert.Empty(diagnostics);
            Assert.Contains($"/{word}/{{{singular!.ToString().Replace('-', '_')}}}",source);
        }
    }

    [Fact]
    public void GeneratedTables()
    {
        foreach (var (test, table) in Recording["resources"]!.AsObject())
        {
            var attribute = test switch
            {
                "apiResource" => "ApiResource(\"photos\")",
                "nested" => "Resource(\"photos.comments\")",
                "nested_api" => "ApiResource(\"photos.comments\")",
                "shallow" => "Resource(\"photos.comments\", Shallow=true)",
                "shallow_api" => "ApiResource(\"photos.comments\", Shallow=true)",
                "only" => "Resource(\"photos\", Only=[\"index\",\"show\"])",
                "except" => "Resource(\"photos\", Except=[\"create\",\"store\",\"update\",\"destroy\"])",
                "names" => "Resource(\"photos\", Only=[\"index\",\"create\"], Names=[\"create=photos.build\"])",
                "parameters" => "Resource(\"users\", Only=[\"show\",\"update\"], Parameters=[\"users=admin_user\"])",
                "singleton" => "Singleton(\"profile\")",
                "singleton_creatable" => "Singleton(\"profile\", Creatable=true)",
                "singleton_destroyable" => "Singleton(\"profile\", Destroyable=true)",
                "apiSingleton" => "ApiSingleton(\"profile\")",
                "apiSingleton_creatable" => "ApiSingleton(\"profile\", Creatable=true)",
                "nested_singleton" => "Singleton(\"photos.thumbnail\")",
                "resource" => "Resource(\"photos\")",
                _ => throw new Exception(test)
            };
            var methods = string.Join("\n", new[]{"index","create","store","show","edit","update","destroy"}
                .Select(action => $"public Response {action}(Request request) => Response.Empty();"));
            var (diagnostics, source) = RunGenerator($"[{attribute}] public class Photos {{ {methods} }}");
            Assert.Empty(diagnostics);
            var expected = new List<string>();
            foreach (var row in table!.AsArray())
                foreach (var method in row!["methods"]!.AsArray().Where(x => x!.ToString() != "HEAD"))
                {
                    expected.Add($"router.Map(\"{method}\", \"/{row["uri"]}\", GeneratedDispatchers.Photos_{row["action"]});");
                    expected.Add($"router.ConfigureResource(\"{row["name"]}\", \"{row["action"]}\", false, false, null);");
                }
            Assert.Equal(expected, source.Split('\n').Select(x => x.Trim()).Where(x => x.StartsWith("router.")));
        }
    }

    [Fact]
    public void Diagnostics()
    {
        Assert.Contains(RunGenerator("""[Resource("photos")] public class Photos {}""").Diagnostics, d => d.Id == "LN320");
        Assert.Contains(RunGenerator("""
            public class Photos {
                [Get("/photos/{id}")] public Response A(string id) => Response.Empty();
                [Get("/photos/{photo}")] public Response B(string photo) => Response.Empty();
            }
            """).Diagnostics, d => d.Id == "LN321");
    }

    [Theory]
    [InlineData("Resources",true)]
    [InlineData("ApiResources",false)]
    public void PluralResources(string attribute, bool create)
    {
        var (diagnostics, source) = RunGenerator($$"""
            public class Marker : IMiddleware
            {
                public ValueTask<Response> HandleAsync(Request request, NextMiddleware next) => next(request);
            }
            [{{attribute}}("posts","images", Only=["index","create"])]
            [Middleware<Marker>(Except=["create"])]
            public class Multiple
            {
                public Response Index() => Response.Empty();
                public Response Create() => Response.Empty();
            }
            """);
        Assert.Empty(diagnostics);
        Assert.Contains("Multiple_Index_Pipeline",source);
        Assert.DoesNotContain("Multiple_Create_Pipeline",source);
        foreach (var path in new[]{"posts","images"})
        {
            Assert.Contains($"router.ConfigureResource(\"{path}.index\"",source);
            Assert.Equal(create,source.Contains($"router.ConfigureResource(\"{path}.create\""));
        }
    }

    private sealed class Nested() : JsonResource<int>(0)
    {
        protected override ResourceObject ToArray(Request request)
        {
            var item = new ResourceObject().Add("name","nested")
                .MergeWhen(true,() => new ResourceObject().Add("flag",true))
                .When("omit",false,0);
            var list = new ResourceArray().When(false,() => throw new Exception())
                .When(true,() => null)
                .MergeWhen(true,() => new ResourceArray().Add(1).Add(2))
                .MergeWhen(false,() => throw new Exception()).Add(item.ToJson());
            var meta = new ResourceObject().When("secret",false,"hidden").Add("list",list.ToJson());
            return new ResourceObject().Add("meta",meta.ToJson());
        }
    }

    private sealed class User(int id, bool meta = true) : JsonResource<int>(id)
    {
        protected override ResourceObject ToArray(Request request) => new ResourceObject()
            .Add("id",Model).Add("name",Model == 1 ? "Alice" : "Bob")
            .When("secret",Model == 1,"top-secret")
            .When("fallback_secret",Model == 1,() => "yes",() => "no")
            .When("lazy",Model == 1,() => Model == 1 ? "computed" : throw new Exception())
            .WhenNotNull("nickname",Model == 1 ? "ali" : null)
            .MergeWhen(Model == 1,() => new ResourceObject().Add("role","admin").Add("level",99));
        protected override JsonObject? With(Request request) => meta ? new() { ["meta"] = new JsonObject { ["version"]="1.0" } } : null;
    }

    [Fact]
    public async Task Resources()
    {
        var req = Request.Create("GET","/");
        foreach (var (key,expected) in Recording["json_resources"]!.AsObject())
        {
            JsonResource resource = key switch
            {
                "nested" => new Nested(),
                "single_admin" => new User(1),
                "single_regular" => new User(2),
                "single_additional" => new User(2).Additional(new() { ["extra"]=new JsonObject { ["source"]="api" } }),
                "custom_wrap" => new Simple().Wrap("user"),
                "unwrapped_single_with_meta" => new User(2).WithoutWrapping(),
                "unwrapped_single" => new Simple(2).WithoutWrapping(),
                "collection" => new ResourceCollection([new User(1),new User(2)]).Additional(new() { ["meta"]=new JsonObject { ["total"]=2 } }),
                "unwrapped_collection" => new ResourceCollection([new User(1),new User(2)]).WithoutWrapping(),
                _ => throw new Exception(key)
            };
            var actual = await Render(resource.ToResponse(req));
            Assert.Equal(expected!.ToJsonString(), actual);
            Assert.True(JsonNode.DeepEquals(expected,JsonNode.Parse(actual)),actual);
        }
    }

    private sealed class Simple : JsonResource<int>
    {
        public Simple(int id = 1) : base(id) { }
        protected override ResourceObject ToArray(Request request) => new ResourceObject().Add("id",Model).When("name",Model == 2,"Bob");
    }

    [Fact]
    public async Task Options()
    {
        var payload = new JsonObject { ["url"]="https://example.com/a/b", ["unicode"]="café 日本語",
            ["html"]="<script>&'\"</script>", ["zero_float"]=1.0, ["list"]=new JsonArray("a","b") };
        foreach (var (key,expected) in Recording["json_options"]!.AsObject())
        {
            var flags = key switch
            {
                "default" => JsonEncodingOptions.Default,
                "pretty" => JsonEncodingOptions.PrettyPrint,
                "unescaped_slashes" => JsonEncodingOptions.UnescapedSlashes,
                "unescaped_unicode" => JsonEncodingOptions.UnescapedUnicode,
                "unescaped_both" => JsonEncodingOptions.UnescapedUnicode | JsonEncodingOptions.UnescapedSlashes,
                "force_object" => JsonEncodingOptions.ForceObject,
                "preserve_zero_fraction" => JsonEncodingOptions.PreserveZeroFraction,
                "hex_all" => JsonEncodingOptions.HexTag | JsonEncodingOptions.HexAmp | JsonEncodingOptions.HexApos | JsonEncodingOptions.HexQuot,
                _ => throw new Exception(key)
            };
            Assert.Equal(expected!.ToString(),await Render(Response.Json(payload,flags)));
        }
    }

    [Fact]
    public async Task EventStream()
    {
        static async IAsyncEnumerable<StreamedEvent> Events(params StreamedEvent[] events)
        {
            await Task.Yield();
            foreach (var item in events) yield return item;
        }
        foreach (var (key,expected) in Recording["event_stream"]!.AsObject())
        {
            var response = key switch
            {
                "default" => Response.EventStream(Events(new("hello world"),new("plain string"),new("{\"a\":1}","json"))),
                "custom_end" => Response.EventStream(Events(new StreamedEvent("ok","ping")),new StreamedEvent("bye","done")),
                "no_end" => Response.EventStream(Events(new StreamedEvent("only","msg")),endStreamWith:null),
                _ => throw new Exception(key)
            };
            Assert.Equal((int)expected!["status"]!,response.StatusCode);
            Assert.Equal(expected["content_type"]!.ToString(),response.ContentType);
            Assert.Equal(expected["cache_control"]!.ToString(),response.GetHeader("Cache-Control"));
            Assert.Equal(expected["x_accel_buffering"]!.ToString(),response.GetHeader("X-Accel-Buffering"));
            Assert.Equal(expected["body"]!.ToString(),await Render(response));
        }
    }
}

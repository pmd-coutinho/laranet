using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Resources;
using LaraNet.Core.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Routing;

/// <summary>
/// Regression tests from the review of the direct Utf8JsonWriter path: resource lifetime, the error path,
/// overload choices and Response compatibility. Each one failed against the first version of that change.
/// </summary>
public class JsonResourceP2ReviewTests
{
    private static async Task<string> RenderAsync(Response response, string method = "GET")
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Response.Body = new MemoryStream();
        await response.WriteToAsync(ctx.Response, CancellationToken.None);
        return Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());
    }

    private sealed class DelegateResource(Func<Request, ResourceObject> build) : JsonResource<int>(0)
    {
        protected override ResourceObject ToArray(Request request) => build(request);
    }

    // A resource that keeps the object its ToArray built: a lazy cache, or a static default.
    private sealed class CachingResource(string name) : JsonResource<string>(name)
    {
        private ResourceObject? _fields;
        protected override ResourceObject ToArray(Request request) => _fields ??= new ResourceObject().Add("name", Model);
    }

    private static class SharedLinks
    {
        public static ResourceObject? Value;
    }

    private sealed class SharedLinksResource(int id) : JsonResource<int>(id)
    {
        protected override ResourceObject ToArray(Request request)
            => new ResourceObject().Add("id", Model)
                .Add("links", SharedLinks.Value ??= new ResourceObject().Add("docs", "/docs"));
    }

    [Fact]
    public async Task ObjectKeptByTheResource_IsNotEmptiedAfterTheFirstItem()
    {
        var req = Request.Create("GET", "/");
        var same = new CachingResource("kept");
        var json = await RenderAsync(new ResourceCollection([same, same]).ToResponse(req));
        Assert.Equal("""{"data":[{"name":"kept"},{"name":"kept"}]}""", json);
    }

    [Fact]
    public async Task ObjectKeptInStaticState_SurvivesLaterResponses()
    {
        SharedLinks.Value = null;
        var req = Request.Create("GET", "/");
        var first = await RenderAsync(new SharedLinksResource(1).ToResponse(req));
        var second = await RenderAsync(new SharedLinksResource(2).ToResponse(req));
        Assert.Equal("""{"data":{"id":1,"links":{"docs":"/docs"}}}""", first);
        Assert.Equal("""{"data":{"id":2,"links":{"docs":"/docs"}}}""", second);
    }

    [Fact]
    public async Task ResponseWrittenTwice_RunsToArrayOnceAndWritesTheSameBytes()
    {
        var calls = 0;
        var req = Request.Create("GET", "/");
        var response = new DelegateResource(_ => new ResourceObject().Add("call", ++calls)).ToResponse(req);
        var first = await RenderAsync(response);
        var second = await RenderAsync(response);
        Assert.Equal(1, calls);
        Assert.Equal("""{"data":{"call":1}}""", first);
        Assert.Equal(first, second);
    }

    [Fact]
    public void ToResponse_RunsToArrayAndWith_BeforeReturning()
    {
        // Laravel and the original M21 path shape the resource when the controller returns it, so an
        // exception reaches the kernel's error handler and scoped services are still alive.
        var req = Request.Create("GET", "/");
        var resource = new DelegateResource(_ => throw new InvalidOperationException("shape failed"));
        Assert.Throws<InvalidOperationException>(() => resource.ToResponse(req));
    }

    [Fact]
    public async Task ToArrayFailure_GoesThroughTheKernelErrorHandler()
    {
        var router = new RadixRouter();
        router.Get("/items", (_, request) => ValueTask.FromResult(
            new ResourceCollection(Enumerable.Range(0, 200).Select(i => (JsonResource)new DelegateResource(_ =>
                i == 150 ? throw new InvalidOperationException("item failed") : new ResourceObject().Add("text", new string('x', 200)))))
                .ToResponse(request)));
        await using var services = new ServiceCollection().BuildServiceProvider();
        var kernel = new HttpKernel(services, router);
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/items";
        ctx.Response.Body = new MemoryStream();
        await kernel.HandleAsync(new Request(ctx.Request), default, ctx.Response);
        Assert.Equal(500, ctx.Response.StatusCode);
        // M24: Laravel's handler JSON for an exception that is not an HTTP exception.
        Assert.Equal("{\n    \"message\": \"Server Error\"\n}", Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray()));
    }

    [Fact]
    public async Task JsonNodeAddedThenChanged_KeepsTheValueItHadWhenAdded()
    {
        var req = Request.Create("GET", "/");
        var json = await RenderAsync(new DelegateResource(_ =>
        {
            var node = new JsonObject { ["step"] = 1 };
            var obj = new ResourceObject().Add("first", node);
            node["step"] = 2;
            var list = new ResourceArray().Add(node);
            node["step"] = 3;
            return obj.Add("list", list);
        }).ToResponse(req));
        Assert.Equal("""{"data":{"first":{"step":1},"list":[{"step":2}]}}""", json);
    }

    [Fact]
    public async Task AdditionalChangedAfterToResponse_DoesNotChangeTheBody()
    {
        var req = Request.Create("GET", "/");
        var extra = new JsonObject { ["meta"] = 1 };
        var response = new DelegateResource(_ => new ResourceObject().Add("id", 1)).Additional(extra).ToResponse(req);
        extra["meta"] = 2;
        Assert.Equal("""{"data":{"id":1},"meta":1}""", await RenderAsync(response));
    }

    [Fact]
    public async Task OverloadsWriteTheSameJsonAsTheOriginalJsonNodeConversions()
    {
        var req = Request.Create("GET", "/");
        char letter = 'A';
        char? maybeLetter = 'B';
        float ratio = 0.1f;
        float? maybeRatio = 0.3f;
        ulong big = 18_000_000_000_000_000_000UL;
        ulong? maybeBig = 1UL;
        var json = await RenderAsync(new DelegateResource(_ => new ResourceObject()
            .Add("char", letter)
            .Add("char_nullable", maybeLetter)
            .When("when_char", true, letter)
            .When("when_char_lazy", true, () => letter)
            .When("when_float", true, ratio)
            .When("when_float_nullable", true, maybeRatio)
            .When("when_float_lazy", true, () => ratio)
            .When("when_ulong", true, big)
            .When("when_ulong_nullable", true, maybeBig)
            .When("when_ulong_lazy", true, () => big)
            .WhenNotNull("not_null_float", maybeRatio)
            .WhenNotNull("not_null_char", maybeLetter)
            .WhenNotNull("not_null_ulong", maybeBig)
            .Add("list", new ResourceArray().Add(letter).When(true, () => ratio).When(true, () => letter).When(true, () => big))).ToResponse(req));

        Assert.Equal(
            """{"data":{"char":"A","char_nullable":"B","when_char":"A","when_char_lazy":"A","when_float":0.1,"when_float_nullable":0.3,"when_float_lazy":0.1,"when_ulong":18000000000000000000,"when_ulong_nullable":1,"when_ulong_lazy":18000000000000000000,"not_null_float":0.3,"not_null_char":"B","not_null_ulong":1,"list":["A",0.1,"A",18000000000000000000]}}""",
            json);
    }

    [Fact]
    public void JsonPayload_StillExposesTheResourceJson()
    {
        var req = Request.Create("GET", "/");
        var response = new DelegateResource(_ => new ResourceObject().Add("id", 7)).ToResponse(req);
        Assert.Equal("""{"data":{"id":7}}""", Assert.IsAssignableFrom<JsonNode>(response.JsonPayload).ToJsonString());
    }

    private sealed class UniqueResource(string token) : JsonResource<string>(token)
    {
        protected override ResourceObject ToArray(Request request)
        {
            var tags = new ResourceArray().Add(Model).When(true, () => Model + "-lazy");
            return new ResourceObject().Add("token", Model)
                .Add("tags", tags)
                .MergeWhen(true, () => new ResourceObject().Add("echo", request.Header("X-Token")))
                .Add("nested", new ResourceObject().Add("token", Model).Add("deep", new ResourceArray().Add(Model)));
        }
    }

    [Fact]
    public async Task ParallelRequestsThatHopThreads_EachWriteOnlyTheirOwnValues()
    {
        var failures = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(Enumerable.Range(0, 4000), new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (n, _) =>
        {
            var token = $"t{n}-{Guid.NewGuid():N}";
            var req = Request.Create("GET", "/", headers: new Dictionary<string, string> { ["X-Token"] = token });
            var items = Enumerable.Range(0, 1 + n % 7).Select(i => (JsonResource)new UniqueResource($"{token}-{i}")).ToArray();
            var built = new ResourceCollection(items).ToResponse(req);
            await Task.Yield();
            await Task.Delay(n % 3);
            var json = await RenderAsync(built);
            var expected = new JsonArray(items.Select((_, i) =>
            {
                var t = $"{token}-{i}";
                return (JsonNode)new JsonObject
                {
                    ["token"] = t, ["tags"] = new JsonArray(t, t + "-lazy"), ["echo"] = token,
                    ["nested"] = new JsonObject { ["token"] = t, ["deep"] = new JsonArray(t) }
                };
            }).ToArray());
            var want = new JsonObject { ["data"] = expected }.ToJsonString();
            if (json != want) failures.Add($"{n}: {json}");
        });
        Assert.Empty(failures);
    }

    private sealed class ReentrantResource(int id) : JsonResource<int>(id)
    {
        protected override ResourceObject ToArray(Request request)
        {
            var before = new ResourceObject().Add("before", Model);
            // A closure that renders another resource synchronously, as a cache warmer or a log line might.
            var inner = RenderAsync(new ResourceCollection([new UniqueResource($"inner-{Model}")]).ToResponse(request)).GetAwaiter().GetResult();
            return new ResourceObject().Add("id", Model).Add("before", before).When("inner", true, () => inner);
        }
    }

    [Fact]
    public async Task ResourceRenderedInsideToArray_DoesNotDisturbTheOuterResource()
    {
        var req = Request.Create("GET", "/", headers: new Dictionary<string, string> { ["X-Token"] = "x" });
        var json = await RenderAsync(new ResourceCollection([new ReentrantResource(1), new ReentrantResource(2)]).ToResponse(req));
        var node = JsonNode.Parse(json)!["data"]!.AsArray();
        Assert.Equal(2, node.Count);
        Assert.Equal("""{"before":1}""", node[0]!["before"]!.ToJsonString());
        Assert.Equal("""{"before":2}""", node[1]!["before"]!.ToJsonString());
        Assert.Contains("inner-2", node[1]!["inner"]!.GetValue<string>());
    }

    // Call shapes that compiled against the original JsonNode-only API. The same source, built against the
    // legacy oracle, gives the JsonNode conversions it used; the typed overloads must write the same JSON.
    [Fact]
    public async Task ExistingCallShapes_WriteWhatTheJsonNodeOverloadsWrote()
    {
        var req = Request.Create("GET", "/");
        short s = -3; byte b = 7; sbyte sb = -8; ushort us = 9; uint ui = 4_000_000_000; char c = '\u00e9';
        int? ni = null; int? ni2 = 5; long? nl = 6; double? nd = null; decimal dm = 1.10m; float f = 1.1f;
        var when = new DateTime(2026, 12, 17, 1, 2, 3, DateTimeKind.Utc);
        var id = Guid.Parse("6f9619ff-8b86-d011-b42d-00cf4fc964ff");
        JsonNode? GetNode() => new JsonObject { ["k"] = "v" };
        object boxed = 3;

        var json = await RenderAsync(new DelegateResource(_ => new ResourceObject()
            .Add("null", null).Add("default", default).Add("short", s).Add("byte", b).Add("sbyte", sb).Add("ushort", us)
            .Add("uint", ui).Add("char", c).Add("ni", ni).Add("ni2", ni2).Add("nl", nl).Add("nd", nd).Add("decimal", dm)
            .Add("float", f).Add("date", when).Add("guid", id).Add("node", GetNode()).Add("cast", (JsonNode)(int)boxed)
            .Add("array", new JsonArray(1, "two")).Add("value", JsonValue.Create(2.5))
            .When("w_null", true, null).When("w_lazy_null", true, () => null).When("w_short", true, s)
            .When("w_uint", true, ui).When("w_ushort", true, () => us).When("w_date", true, when).When("w_lazy_date", true, () => when)
            .When("w_lazy_nint", true, () => ni2).When("w_lazy_ternary", true, () => ni2 > 0 ? 1 : null)
            .When("w_else", false, () => 1, () => 2.5).When("w_node", true, GetNode)
            .WhenNotNull("nn_short", (short?)s).WhenNotNull("nn_uint", (uint?)ui).WhenNotNull("nn_date", (DateTime?)when)
            .WhenNotNull("nn_null", (string?)null).WhenLoaded("wl_int", true, () => 1).WhenLoaded("wl_null", true, () => null)
            .WhenCounted("count", 0)).ToResponse(req));

        var legacy = new LegacyResourceObject()
            .Add("null", null).Add("default", default).Add("short", s).Add("byte", b).Add("sbyte", sb).Add("ushort", us)
            .Add("uint", ui).Add("char", c).Add("ni", ni).Add("ni2", ni2).Add("nl", nl).Add("nd", nd).Add("decimal", dm)
            .Add("float", f).Add("date", when).Add("guid", id).Add("node", GetNode()).Add("cast", (JsonNode)(int)boxed)
            .Add("array", new JsonArray(1, "two")).Add("value", JsonValue.Create(2.5))
            .When("w_null", true, null).When("w_lazy_null", true, () => null).When("w_short", true, s)
            .When("w_uint", true, ui).When("w_ushort", true, () => us).When("w_date", true, when).When("w_lazy_date", true, () => when)
            .When("w_lazy_nint", true, () => ni2).When("w_lazy_ternary", true, () => ni2 > 0 ? 1 : null)
            .When("w_else", false, () => 1, () => 2.5).When("w_node", true, GetNode)
            .WhenNotNull("nn_short", (short?)s).WhenNotNull("nn_uint", (uint?)ui).WhenNotNull("nn_date", (DateTime?)when)
            .WhenNotNull("nn_null", (string?)null).WhenLoaded("wl_int", true, () => 1).WhenLoaded("wl_null", true, () => null)
            .WhenCounted("count", 0);
        Assert.Equal(new JsonObject { ["data"] = legacy.ToJson() }.ToJsonString(), json);
    }

    [Fact]
    public async Task ExtremeNumbersAndEscaping_MatchTheOracle()
    {
        var req = Request.Create("GET", "/");
        double[] doubles = [0.1 + 0.2, 1e300, -1e-300, -0.0, double.Epsilon, double.MaxValue, 123456789.125];
        float[] floats = [float.MaxValue, 1e-45f, 3.4028235E+38f, 0.3f];
        decimal[] decimals = [decimal.MaxValue, 1.10m, -0.000001m, 0m];
        long[] longs = [long.MinValue, long.MaxValue];
        string[] strings = ["\u2028\u2029", "\ud83d\ude00", "\u0000\u001f", "</script>", "+&'\"", "\ud800"];

        ResourceObject New()
        {
            var obj = new ResourceObject();
            var list = new ResourceArray();
            for (var i = 0; i < doubles.Length; i++) { obj.Add($"d{i}", doubles[i]); list.Add(doubles[i]); }
            for (var i = 0; i < floats.Length; i++) { obj.Add($"f{i}", floats[i]); list.Add(floats[i]); }
            for (var i = 0; i < decimals.Length; i++) { obj.Add($"m{i}", decimals[i]); list.Add(decimals[i]); }
            for (var i = 0; i < longs.Length; i++) { obj.Add($"l{i}", longs[i]); list.Add(longs[i]); }
            for (var i = 0; i < strings.Length; i++) { obj.Add($"s{i}" + strings[i], strings[i]); list.Add(strings[i]); }
            return obj.Add("list", list).Add("ulong_max", ulong.MaxValue);
        }

        LegacyResourceObject Old()
        {
            var obj = new LegacyResourceObject();
            var list = new LegacyResourceArray();
            for (var i = 0; i < doubles.Length; i++) { obj.Add($"d{i}", doubles[i]); list.Add(doubles[i]); }
            for (var i = 0; i < floats.Length; i++) { obj.Add($"f{i}", floats[i]); list.Add(floats[i]); }
            for (var i = 0; i < decimals.Length; i++) { obj.Add($"m{i}", decimals[i]); list.Add(decimals[i]); }
            for (var i = 0; i < longs.Length; i++) { obj.Add($"l{i}", longs[i]); list.Add(longs[i]); }
            for (var i = 0; i < strings.Length; i++) { obj.Add($"s{i}" + strings[i], strings[i]); list.Add(strings[i]); }
            return obj.Add("list", list.ToJson()).Add("ulong_max", ulong.MaxValue);
        }

        var json = await RenderAsync(new DelegateResource(_ => New()).ToResponse(req));
        var legacy = await RenderAsync(new LegacyDelegate(Old).ToResponse(req));
        Assert.Equal(legacy, json);
    }

    [Fact]
    public async Task DynamicKeysBeyondCacheCapacity_AndInlineOverflowOverwrites_MatchTheOracle()
    {
        var req = Request.Create("GET", "/");

        // Exercise > 2,000 unique dynamic keys (larger than the bounded PropertyNameCache) and
        // inline -> overflow -> indexed transitions with overwrites in every tier.
        var obj = new ResourceObject();
        var legacyObj = new LegacyResourceObject();
        for (var i = 0; i < 2_200; i++)
        {
            var key = $"dyn_{i}_\"<>";
            obj.Add(key, i);
            legacyObj.Add(key, i);
        }
        // Overwrite an inline key (index 2), an overflow key (index 7), and an indexed key (index 1000).
        obj.Add("dyn_2_\"<>", -2).Add("dyn_7_\"<>", -7).Add("dyn_1000_\"<>", -1000);
        legacyObj.Add("dyn_2_\"<>", -2).Add("dyn_7_\"<>", -7).Add("dyn_1000_\"<>", -1000);

        var json = await RenderAsync(new DelegateResource(_ => obj).ToResponse(req));
        var legacy = await RenderAsync(new LegacyDelegate(() => legacyObj).ToResponse(req));
        Assert.Equal(legacy, json);

        // Also exercise compact JsonResource options transitions in every order.
        var r1 = await RenderAsync(new DelegateResource(_ => new ResourceObject().Add("id", 1))
            .Additional(new JsonObject { ["meta"] = "a" }).Wrap("item").ToResponse(req));
        Assert.Equal("""{"item":{"id":1},"meta":"a"}""", r1);

        var r2 = await RenderAsync(new DelegateResource(_ => new ResourceObject().Add("id", 1))
            .Wrap("item").Additional(new JsonObject { ["meta"] = "a" }).WithoutWrapping().ToResponse(req));
        Assert.Equal("""{"data":{"id":1},"meta":"a"}""", r2);

        var r3 = await RenderAsync(new DelegateResource(_ => new ResourceObject().Add("id", 1))
            .WithoutWrapping().Additional(new JsonObject { ["meta"] = "a" }).Wrap("post").ToResponse(req));
        Assert.Equal("""{"post":{"id":1},"meta":"a"}""", r3);
    }

    private sealed class LegacyDelegate(Func<LegacyResourceObject> build) : LegacyJsonResource<int>(0)
    {
        protected override LegacyResourceObject ToArray(Request request) => build();
    }
}

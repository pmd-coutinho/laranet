using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Resources;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace LaraNet.Tests.Routing;

[JsonSerializable(typeof(JsonNode))]
internal partial class LegacyResourceJsonContext : JsonSerializerContext;

/// <summary>
/// Reference oracle preserving the original M21 JsonNode-tree implementation of JsonResource
/// for byte-for-byte equivalence testing against the direct Utf8JsonWriter path.
/// </summary>
internal sealed class LegacyResourceObject
{
    internal JsonObject Fields { get; } = new();
    public JsonObject ToJson() => (JsonObject)Fields.DeepClone();
    public LegacyResourceObject Add(string key, JsonNode? value) { Fields[key] = value?.DeepClone(); return this; }
    public LegacyResourceObject When(string key, bool condition, Func<JsonNode?> value, Func<JsonNode?>? otherwise = null)
        => condition ? Add(key, value()) : otherwise == null ? this : Add(key, otherwise());
    public LegacyResourceObject When(string key, bool condition, JsonNode? value) => condition ? Add(key, value) : this;
    public LegacyResourceObject WhenLoaded(string key, bool loaded, Func<JsonNode?> value) => When(key, loaded, value);
    public LegacyResourceObject WhenCounted(string key, int? count) => When(key, count.HasValue, count);
    public LegacyResourceObject WhenNotNull(string key, JsonNode? value) => When(key, value != null, value);
    public LegacyResourceObject MergeWhen(bool condition, Func<LegacyResourceObject> fields)
    {
        if (condition)
            foreach (var pair in fields().Fields)
                Add(pair.Key, pair.Value);
        return this;
    }
}

internal sealed class LegacyResourceArray
{
    private readonly JsonArray _items = [];
    public LegacyResourceArray Add(JsonNode? value) { _items.Add(value?.DeepClone()); return this; }
    public LegacyResourceArray When(bool condition, Func<JsonNode?> value, Func<JsonNode?>? otherwise = null)
        => condition ? Add(value()) : otherwise == null ? this : Add(otherwise());
    public LegacyResourceArray MergeWhen(bool condition, Func<LegacyResourceArray> values)
    {
        if (condition)
            foreach (var item in values()._items)
                Add(item);
        return this;
    }
    public JsonArray ToJson() => (JsonArray)_items.DeepClone();
}

internal abstract class LegacyJsonResource
{
    private string? _wrap = "data";
    private JsonObject? _additional;

    public LegacyJsonResource Wrap(string key) { _wrap = key; return this; }
    public LegacyJsonResource WithoutWrapping() { _wrap = null; return this; }
    public LegacyJsonResource Additional(JsonObject fields) { _additional = fields; return this; }
    protected virtual JsonObject? With(Request request) => null;
    public abstract JsonNode Resolve(Request request);

    public Response ToResponse(Request request)
    {
        var data = Resolve(request);
        var with = With(request);
        if ((_wrap != null && !(data is JsonObject obj && obj.ContainsKey(_wrap))) ||
            (_wrap == null && (with?.Count > 0 || _additional?.Count > 0)))
            data = new JsonObject { [_wrap ?? "data"] = data };
        if (data is JsonObject result)
        {
            Merge(result, with);
            Merge(result, _additional);
        }
        return Response.Json(data, LegacyResourceJsonContext.Default.JsonNode);
    }

    private static void Merge(JsonObject target, JsonObject? extra)
    {
        if (extra == null) return;
        foreach (var (key, value) in extra)
        {
            if (!target.TryGetPropertyValue(key, out var current)) target[key] = value?.DeepClone();
            else if (current is JsonObject nested && value is JsonObject more) Merge(nested, more);
            else
            {
                var array = current is JsonArray items ? (JsonArray)items.DeepClone() : new JsonArray(current?.DeepClone());
                if (value is JsonArray list)
                    foreach (var item in list) array.Add(item?.DeepClone());
                else array.Add(value?.DeepClone());
                target[key] = array;
            }
        }
    }
}

internal abstract class LegacyJsonResource<T>(T model) : LegacyJsonResource
{
    protected T Model => model;
    protected abstract LegacyResourceObject ToArray(Request request);
    public override JsonNode Resolve(Request request) => ToArray(request).Fields;
}

internal class LegacyResourceCollection(IEnumerable<LegacyJsonResource> items) : LegacyJsonResource
{
    public override JsonNode Resolve(Request request)
        => new JsonArray(items.Select(item => item.Resolve(request)).ToArray());
}

public class JsonResourceM21Tests
{
    private static async Task<byte[]> RenderBytesAsync(Response response, string method = "GET")
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Response.Body = new MemoryStream();
        await response.WriteToAsync(ctx.Response, CancellationToken.None);
        return ((MemoryStream)ctx.Response.Body).ToArray();
    }

    private static async Task<string> RenderStringAsync(Response response, string method = "GET")
        => Encoding.UTF8.GetString(await RenderBytesAsync(response, method));

    private sealed record RichItem(
        int Id,
        string Name,
        string? Nickname,
        bool IsAdmin,
        bool Loaded,
        int? CommentsCount,
        long BigId,
        ulong UnsignedId,
        float Ratio,
        double Score,
        decimal Price,
        bool IncludeNested,
        bool HasWrapCollisionKey);

    private sealed class NewRichResource(RichItem item, JsonObject? with = null, bool directNesting = false) : JsonResource<RichItem>(item)
    {
        protected override JsonObject? With(Request request) => with;

        protected override ResourceObject ToArray(Request request)
        {
            var innerObj = new ResourceObject()
                .Add("tag", Model.Name)
                .Add("nullable_str", (string?)null)
                .Add("nullable_int", (int?)null)
                .Add("literal_null", null)
                .When("admin_only", Model.IsAdmin, () => "yes", () => "no")
                .When("lazy_skip", false, () => throw new InvalidOperationException("Must not evaluate"))
                .MergeWhen(Model.IsAdmin, () => new ResourceObject()
                    .Add("perm", "all")
                    .Add("level", 99)
                    .When("deep_flag", Model.IncludeNested, true));

            var innerArr = new ResourceArray()
                .Add(Model.Id)
                .Add((string?)null)
                .Add(Model.Score)
                .When(Model.IsAdmin, () => "admin-tag", () => "guest-tag")
                .When(false, () => throw new InvalidOperationException("Must not evaluate"))
                .MergeWhen(Model.IncludeNested, () =>
                {
                    var nested = new ResourceArray().Add(true).Add(Model.Price);
                    return directNesting ? nested.Add(innerObj) : nested.Add(innerObj.ToJson());
                });

            var obj = new ResourceObject()
                .Add("id", Model.Id)
                .Add("name", Model.Name)
                .Add("big_id", Model.BigId)
                .Add("unsigned_id", Model.UnsignedId)
                .Add("ratio", Model.Ratio)
                .Add("score", Model.Score)
                .Add("price", Model.Price)
                .Add("active", Model.IsAdmin)
                .Add("explicit_null", null)
                .When("secret", Model.IsAdmin, "top-secret")
                .When("fallback", Model.IsAdmin, () => "allow", () => "deny")
                .WhenLoaded("profile", Model.Loaded, () => Model.Loaded ? "loaded-profile" : throw new InvalidOperationException())
                .WhenCounted("comments_count", Model.CommentsCount)
                .WhenNotNull("nickname", Model.Nickname)
                .MergeWhen(Model.IsAdmin, () => new ResourceObject()
                    .Add("role", "admin")
                    .Add("name", Model.Name + " (admin)")); // tests in-place duplicate key overwrite!
            if (directNesting)
                obj.When("nested_obj", Model.IncludeNested, () => innerObj)
                   .When("nested_arr", Model.IncludeNested, () => innerArr);
            else
                obj.When("nested_obj", Model.IncludeNested, () => innerObj.ToJson())
                   .When("nested_arr", Model.IncludeNested, () => innerArr.ToJson());

            if (Model.HasWrapCollisionKey)
                obj.Add("data", "self-wrapped");

            return obj;
        }
    }

    private sealed class LegacyRichResource(RichItem item, JsonObject? with = null) : LegacyJsonResource<RichItem>(item)
    {
        protected override JsonObject? With(Request request) => with;

        protected override LegacyResourceObject ToArray(Request request)
        {
            var innerObj = new LegacyResourceObject()
                .Add("tag", Model.Name)
                .Add("nullable_str", (string?)null)
                .Add("nullable_int", (int?)null)
                .Add("literal_null", null)
                .When("admin_only", Model.IsAdmin, () => "yes", () => "no")
                .When("lazy_skip", false, () => throw new InvalidOperationException("Must not evaluate"))
                .MergeWhen(Model.IsAdmin, () => new LegacyResourceObject()
                    .Add("perm", "all")
                    .Add("level", 99)
                    .When("deep_flag", Model.IncludeNested, true));

            var innerArr = new LegacyResourceArray()
                .Add(Model.Id)
                .Add((string?)null)
                .Add(Model.Score)
                .When(Model.IsAdmin, () => "admin-tag", () => "guest-tag")
                .When(false, () => throw new InvalidOperationException("Must not evaluate"))
                .MergeWhen(Model.IncludeNested, () => new LegacyResourceArray()
                    .Add(true)
                    .Add(Model.Price)
                    .Add(innerObj.ToJson()));

            var obj = new LegacyResourceObject()
                .Add("id", Model.Id)
                .Add("name", Model.Name)
                .Add("big_id", Model.BigId)
                .Add("unsigned_id", Model.UnsignedId)
                .Add("ratio", Model.Ratio)
                .Add("score", Model.Score)
                .Add("price", Model.Price)
                .Add("active", Model.IsAdmin)
                .Add("explicit_null", null)
                .When("secret", Model.IsAdmin, "top-secret")
                .When("fallback", Model.IsAdmin, () => "allow", () => "deny")
                .WhenLoaded("profile", Model.Loaded, () => Model.Loaded ? "loaded-profile" : throw new InvalidOperationException())
                .WhenCounted("comments_count", Model.CommentsCount)
                .WhenNotNull("nickname", Model.Nickname)
                .MergeWhen(Model.IsAdmin, () => new LegacyResourceObject()
                    .Add("role", "admin")
                    .Add("name", Model.Name + " (admin)"))
                .When("nested_obj", Model.IncludeNested, () => innerObj.ToJson())
                .When("nested_arr", Model.IncludeNested, () => innerArr.ToJson());

            if (Model.HasWrapCollisionKey)
                obj.Add("data", "self-wrapped");

            return obj;
        }
    }

    private sealed class NewCollectionWithMeta(IEnumerable<JsonResource> items, JsonObject? with) : ResourceCollection(items)
    {
        protected override JsonObject? With(Request request) => with;
    }

    private sealed class LegacyCollectionWithMeta(IEnumerable<LegacyJsonResource> items, JsonObject? with) : LegacyResourceCollection(items)
    {
        protected override JsonObject? With(Request request) => with;
    }

    private static RichItem MakeItem(int i) => new(
        Id: i,
        Name: (i % 5) switch
        {
            0 => $"Item #{i}",
            1 => $"café 日本語 {i}",
            2 => $"<script>&'\"/\\{i}</script>",
            3 => $"line1\nline2\t\"quoted\" {i}",
            _ => $"plain-{i}"
        },
        Nickname: i % 3 == 0 ? null : $"nick-{i}",
        IsAdmin: i % 2 == 0,
        Loaded: i % 4 == 0,
        CommentsCount: i % 3 == 0 ? null : (i % 5 == 0 ? 0 : i * 2),
        BigId: 1_000_000_000_000L + i,
        UnsignedId: 10_000_000_000_000UL + (ulong)i,
        Ratio: i == 0 ? 0f : i / 4.0f,
        Score: i % 2 == 0 ? 1.0 : i + 0.125,
        Price: i * 1.25m,
        IncludeNested: i % 3 != 1,
        HasWrapCollisionKey: false);

    [Fact]
    public async Task Collection100_WithConditionalsNestedAndMetadata_MatchesOracleByteForByte()
    {
        var req = Request.Create("GET", "/items");
        var items = Enumerable.Range(1, 100).Select(MakeItem).ToArray();

        JsonObject MakeWith() => new()
        {
            ["meta"] = new JsonObject { ["version"] = "2.0", ["count"] = 100 },
            ["links"] = new JsonObject { ["self"] = "/items?page=1" }
        };

        JsonObject MakeAdditional() => new()
        {
            ["meta"] = new JsonObject { ["source"] = "api" }, // overlaps "meta" in With -> deep merge!
            ["extra"] = new JsonArray("a", "b", null, 3)
        };

        // Test both ToJson()-based nesting and direct ResourceObject/ResourceArray nesting
        foreach (var directNesting in new[] { false, true })
        {
            var newCol = new NewCollectionWithMeta(items.Select(x => new NewRichResource(x, directNesting: directNesting)), MakeWith())
                .Additional(MakeAdditional());
            var oldCol = new LegacyCollectionWithMeta(items.Select(x => new LegacyRichResource(x)), MakeWith())
                .Additional(MakeAdditional());

            var newBytes = await RenderBytesAsync(newCol.ToResponse(req));
            var oldBytes = await RenderBytesAsync(oldCol.ToResponse(req));
            Assert.Equal(oldBytes, newBytes);
        }
    }

    [Fact]
    public async Task EquivalenceOracle_BroadMatrixOfSingleAndCollectionResources_MatchesByteForByte()
    {
        var req = Request.Create("GET", "/");
        var rng = new Random(20261217);

        // Wrap modes: 0=default("data"), 1=custom("items"), 2=WithoutWrapping
        // With/Additional modes: none, with-only, additional-only, disjoint, overlapping-object, overlapping-scalar, overlapping-wrap-key
        JsonObject? BuildMeta(int mode, string wrapKey) => mode switch
        {
            0 => null,
            1 => new JsonObject { ["meta"] = new JsonObject { ["a"] = 1, ["tag"] = "café <x>" } },
            2 => new JsonObject { ["extra"] = new JsonArray(1, "two", null) },
            3 => new JsonObject { ["meta"] = new JsonObject { ["b"] = 2 }, ["flag"] = true },
            4 => new JsonObject { ["meta"] = "scalar-merge", ["flag"] = 42 },
            5 => new JsonObject { [wrapKey] = new JsonObject { ["injected"] = true }, ["meta"] = 1 },
            6 => new JsonObject(), // empty JsonObject
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };

        var casesChecked = 0;

        // 1. Exhaustive single-resource matrix (wrapMode × withMode × additionalMode × selfWrapKey)
        for (var wrapMode = 0; wrapMode < 3; wrapMode++)
        {
            var wrapKey = wrapMode == 1 ? "item" : "data";
            for (var withMode = 0; withMode <= 6; withMode++)
            {
                for (var addMode = 0; addMode <= 6; addMode++)
                {
                    foreach (var selfWrap in new[] { false, true })
                    {
                        var item = MakeItem(rng.Next(0, 50)) with { HasWrapCollisionKey = selfWrap };
                        var newRes = new NewRichResource(item, BuildMeta(withMode, wrapKey), directNesting: (casesChecked & 1) == 1);
                        var oldRes = new LegacyRichResource(item, BuildMeta(withMode, wrapKey));

                        if (wrapMode == 1) { newRes.Wrap("item"); oldRes.Wrap("item"); }
                        else if (wrapMode == 2) { newRes.WithoutWrapping(); oldRes.WithoutWrapping(); }

                        var addNew = BuildMeta(addMode, wrapKey);
                        var addOld = BuildMeta(addMode, wrapKey);
                        if (addNew is not null) newRes.Additional(addNew);
                        if (addOld is not null) oldRes.Additional(addOld);

                        var newBytes = await RenderBytesAsync(newRes.ToResponse(req));
                        var oldBytes = await RenderBytesAsync(oldRes.ToResponse(req));
                        Assert.Equal(oldBytes, newBytes);
                        casesChecked++;
                    }
                }
            }
        }

        // 2. Collection matrix (0, 1, 5, 25 items × wrapMode × with/additional combinations)
        foreach (var count in new[] { 0, 1, 5, 25 })
        {
            var items = Enumerable.Range(0, count).Select(i => MakeItem(rng.Next(0, 100))).ToArray();
            for (var wrapMode = 0; wrapMode < 3; wrapMode++)
            {
                var wrapKey = wrapMode == 1 ? "entries" : "data";
                foreach (var (withMode, addMode) in new[] { (0, 0), (1, 0), (0, 2), (1, 2), (1, 3), (1, 4), (5, 0), (0, 5), (6, 6) })
                {
                    var newCol = new NewCollectionWithMeta(
                        items.Select(x => new NewRichResource(x, directNesting: (casesChecked & 1) == 1)),
                        BuildMeta(withMode, wrapKey));
                    var oldCol = new LegacyCollectionWithMeta(
                        items.Select(x => new LegacyRichResource(x)),
                        BuildMeta(withMode, wrapKey));

                    if (wrapMode == 1) { newCol.Wrap("entries"); oldCol.Wrap("entries"); }
                    else if (wrapMode == 2) { newCol.WithoutWrapping(); oldCol.WithoutWrapping(); }

                    var addNew = BuildMeta(addMode, wrapKey);
                    var addOld = BuildMeta(addMode, wrapKey);
                    if (addNew is not null) newCol.Additional(addNew);
                    if (addOld is not null) oldCol.Additional(addOld);

                    var newBytes = await RenderBytesAsync(newCol.ToResponse(req));
                    var oldBytes = await RenderBytesAsync(oldCol.ToResponse(req));
                    Assert.Equal(oldBytes, newBytes);
                    casesChecked++;
                }
            }
        }

        Assert.True(casesChecked >= 400, $"Expected broad equivalence coverage, ran {casesChecked} cases.");
    }

    [Fact]
    public async Task LargeObject_Over16FieldsWithDuplicateOverwrites_PreservesOrderAndMatchesOracle()
    {
        var req = Request.Create("GET", "/");

        ResourceObject BuildNew()
        {
            var obj = new ResourceObject();
            for (var i = 0; i < 30; i++)
                obj.Add($"field_{i}", i);
            obj.Add("field_5", "overwritten-5");
            obj.Add("field_25", (string?)null);
            obj.MergeWhen(true, () => new ResourceObject().Add("field_0", true).Add("field_30", 30.5));
            return obj;
        }

        LegacyResourceObject BuildOld()
        {
            var obj = new LegacyResourceObject();
            for (var i = 0; i < 30; i++)
                obj.Add($"field_{i}", i);
            obj.Add("field_5", "overwritten-5");
            obj.Add("field_25", (string?)null);
            obj.MergeWhen(true, () => new LegacyResourceObject().Add("field_0", true).Add("field_30", 30.5));
            return obj;
        }

        var newRes = new DelegateResource(_ => BuildNew());
        var oldRes = new LegacyDelegateResource(_ => BuildOld());

        Assert.Equal(await RenderBytesAsync(oldRes.ToResponse(req)), await RenderBytesAsync(newRes.ToResponse(req)));
    }

    [Fact]
    public async Task SharedJsonNode_AddedTwice_WorksWithoutAliasingErrorOnResponseAndToJson()
    {
        var req = Request.Create("GET", "/");
        var shared = new JsonObject { ["k"] = "v", ["n"] = 7 };

        var res = new DelegateResource(_ => new ResourceObject().Add("a", shared).Add("b", shared));
        var json = await RenderStringAsync(res.ToResponse(req));
        Assert.Equal("""{"data":{"a":{"k":"v","n":7},"b":{"k":"v","n":7}}}""", json);

        var resolved = res.Resolve(req);
        Assert.Equal("""{"a":{"k":"v","n":7},"b":{"k":"v","n":7}}""", resolved.ToJsonString());
    }

    [Fact]
    public async Task HeadRequest_SuppressesResourceBody()
    {
        var req = Request.Create("HEAD", "/items");
        var col = new ResourceCollection([new NewRichResource(MakeItem(1)), new NewRichResource(MakeItem(2))]);
        var bytes = await RenderBytesAsync(col.ToResponse(req), method: "HEAD");
        Assert.Empty(bytes);
    }

    [Fact]
    public async Task CustomJsonResourceSubclass_OverridingOnlyResolve_StillWorks()
    {
        var req = Request.Create("GET", "/");
        var res = new CustomResolveOnlyResource().Additional(new JsonObject { ["meta"] = 1 });
        var json = await RenderStringAsync(res.ToResponse(req));
        Assert.Equal("""{"data":{"custom":true},"meta":1}""", json);
    }

    private sealed class DelegateResource(Func<Request, ResourceObject> build) : JsonResource<int>(0)
    {
        protected override ResourceObject ToArray(Request request) => build(request);
    }

    private sealed class LegacyDelegateResource(Func<Request, LegacyResourceObject> build) : LegacyJsonResource<int>(0)
    {
        protected override LegacyResourceObject ToArray(Request request) => build(request);
    }

    private sealed class CustomResolveOnlyResource : JsonResource
    {
        public override JsonNode Resolve(Request request) => new JsonObject { ["custom"] = true };
    }
}

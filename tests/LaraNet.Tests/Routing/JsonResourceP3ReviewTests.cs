using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Resources;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace LaraNet.Tests.Routing;

/// <summary>
/// Regression tests from the review of the second JsonResource allocation pass: the property-name cache, the
/// writer's structural validation, and a fuzzed comparison with the original JsonNode-tree oracle.
/// </summary>
public class JsonResourceP3ReviewTests
{
    private static async Task<string> RenderAsync(Response response)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Response.Body = new MemoryStream();
        await response.WriteToAsync(ctx.Response, CancellationToken.None);
        return Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());
    }

    private static string Write(ResourcePayload payload)
    {
        var buffer = new ArrayBufferWriter<byte>();
        payload.WriteTo(buffer);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private sealed class DelegateResource(Func<Request, ResourceObject> build, JsonObject? with = null) : JsonResource<int>(0)
    {
        protected override ResourceObject ToArray(Request request) => build(request);
        protected override JsonObject? With(Request request) => with;
    }

    private sealed class LegacyDelegate(Func<LegacyResourceObject> build, JsonObject? with = null) : LegacyJsonResource<int>(0)
    {
        protected override LegacyResourceObject ToArray(Request request) => build();
        protected override JsonObject? With(Request request) => with;
    }

    private sealed class NodeResource(Func<JsonNode?> build) : JsonResource
    {
        public override JsonNode Resolve(Request request) => build()!;
    }

    private sealed class LegacyNodeResource(Func<JsonNode?> build) : LegacyJsonResource
    {
        public override JsonNode Resolve(Request request) => build()!;
    }

    // Keys that are built at run time are new string instances each time, as keys from a dictionary or a database row are.
    private static string Dynamic(string text) => new(text.AsSpan());

    [Fact]
    public void WritingDynamicKeys_AllocatesNothingPerKey()
    {
        // This runs cold, before the JIT tiers anything up: that is where .NET 10.0.16's precompiled
        // ContainsAnyInRange allocated 96 B a key (1,920 B a payload). The best of three rounds skips a one-off.
        var perPayload = long.MaxValue;
        for (var round = 0; round < 3; round++)
            perPayload = Math.Min(perPayload, WriteDynamicPayloads());

        // The writer is reused, so writing 20 properties allocates nothing; caching each new key instance took ~2 KB.
        Assert.True(perPayload < 128, $"writing a payload with 20 dynamic keys allocated {perPayload} B");
    }

    private static long WriteDynamicPayloads()
    {
        // Each payload has its own key instances with the same text, as each request's dictionary keys would. Each
        // payload is written once, so no instance is seen twice.
        const int Payloads = 200;
        var payloads = new ResourcePayload[Payloads];
        for (var p = 0; p < Payloads; p++)
        {
            var obj = new ResourceObject();
            for (var k = 0; k < 20; k++)
                obj.Add(Dynamic($"attribute_{k}"), k);
            payloads[p] = new ResourcePayload(ResourceValue.From(obj), "data", null);
        }

        var buffer = new ArrayBufferWriter<byte>(64 * 1024);
        payloads[0].WriteTo(buffer);
        buffer.ResetWrittenCount();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var p = 1; p < Payloads; p++)
        {
            payloads[p].WriteTo(buffer);
            buffer.ResetWrittenCount();
        }
        return (GC.GetAllocatedBytesForCurrentThread() - before) / (Payloads - 1);
    }

    [Fact]
    public void LargeDynamicKey_IsNotKeptAliveAfterTheResponse()
    {
        var weak = WriteOnceWithLargeKey();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(weak.IsAlive, "a 1 MiB property name stayed reachable after its response was written");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference WriteOnceWithLargeKey()
    {
        var key = new string('k', 1 << 20);
        var payload = new ResourcePayload(ResourceValue.From(new ResourceObject().Add(key, 1)), "data", null);
        Assert.True(Write(payload).Length > 1 << 20);
        return new WeakReference(key);
    }

    [Fact]
    public async Task ConcurrentWritesWithCollidingAndEscapedKeys_AlwaysWriteTheirOwnKeys()
    {
        // Many key texts (so slots collide and are overwritten), many instances of each text (so equal keys arrive
        // as different references), and keys that need escaping, written from many threads at once.
        string[] texts = Enumerable.Range(0, 3_000).Select(i => (i % 7) switch
        {
            0 => $"k{i}",
            1 => $"quote\"{i}",
            2 => $"ctl\u0001\n{i}",
            3 => $"html<&>'{i}",
            4 => $"ünïcødé-{i}-日本",
            5 => $"pair\U0001F600{i}",
            _ => $"line\u2028{i}",
        }).ToArray();
        var expected = texts.Select(t => JsonValue.Create(t).ToJsonString()).ToArray();

        var failures = 0;
        var start = new ManualResetEventSlim();
        var threads = Enumerable.Range(0, 16).Select(t => Task.Factory.StartNew(() =>
        {
            start.Wait();
            var rng = new Random(t);
            var buffer = new ArrayBufferWriter<byte>();
            for (var round = 0; round < 400; round++)
            {
                var picks = new int[8];
                var obj = new ResourceObject();
                for (var j = 0; j < picks.Length; j++)
                {
                    picks[j] = rng.Next(texts.Length);
                    var text = texts[picks[j]];
                    obj.Add(rng.Next(2) == 0 ? text : Dynamic(text), j);
                }
                buffer.ResetWrittenCount();
                new ResourcePayload(ResourceValue.From(obj), null, null).WriteTo(buffer);
                var json = Encoding.UTF8.GetString(buffer.WrittenSpan);

                var sb = new StringBuilder("{");
                var seen = new HashSet<int>();
                var order = new List<(int Pick, int Value)>();
                for (var j = 0; j < picks.Length; j++)
                {
                    var existing = order.FindIndex(o => o.Pick == picks[j]);
                    if (existing >= 0) order[existing] = (picks[j], j);
                    else order.Add((picks[j], j));
                }
                for (var j = 0; j < order.Count; j++)
                    sb.Append(j == 0 ? "" : ",").Append(expected[order[j].Pick]).Append(':').Append(order[j].Value);
                sb.Append('}');
                if (json != sb.ToString())
                    Interlocked.Increment(ref failures);
                using var _ = JsonDocument.Parse(buffer.WrittenMemory);
            }
        }, TaskCreationOptions.LongRunning)).ToArray();
        start.Set();
        await Task.WhenAll(threads);
        Assert.Equal(0, failures);
    }

    // A user converter that writes two values where one belongs. The writer's checks must still catch it.
    private sealed class TwoValues;

    private sealed class TwoValuesConverter : JsonConverter<TwoValues>
    {
        public override TwoValues Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, TwoValues value, JsonSerializerOptions options)
        {
            writer.WriteNumberValue(1);
            writer.WriteNumberValue(2);
        }
    }

    [Fact]
    public async Task UserConverterWritingInvalidJson_IsRejectedNotSent()
    {
        var info = JsonMetadataServices.CreateValueInfo<TwoValues>(new JsonSerializerOptions { TypeInfoResolver = JsonTypeInfoResolver.Combine() }, new TwoValuesConverter());
        var req = Request.Create("GET", "/");
        var response = new NodeResource(() => new JsonObject { ["x"] = JsonValue.Create(new TwoValues(), info) }).ToResponse(req);

        string? body = null;
        var error = await Record.ExceptionAsync(async () => body = await RenderAsync(response));
        // The writer throws here. With SkipValidation it sent {"data":{"x":1,2}} as a 200.
        Assert.True(error is JsonException or InvalidOperationException, $"expected the writer to reject the converter's output, got body {body}");
        Assert.Null(body);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Fuzzed equivalence with the JsonNode-tree oracle. Every output must also parse with a strict reader.
    // ---------------------------------------------------------------------------------------------------------

    private static readonly string[] KeyPool =
    [
        "id", "data", "meta", "name", "links", "title", "a", "b", "c", "",
        "quote\"key", "back\\slash", "ctl\u0001\u001f", "tab\tnl\n", "html<script>&'", "ünïcødé", "日本語",
        "emoji\U0001F600", "line\u2028para\u2029", "slash/key", "+plus", "`tick`", new string('x', 300),
    ];

    private sealed record Pair(ResourceObject New, LegacyResourceObject Old);

    private static string PickKey(Random rng)
        => rng.Next(4) == 0 ? Dynamic(KeyPool[rng.Next(KeyPool.Length)]) : KeyPool[rng.Next(KeyPool.Length)];

    private static string PickString(Random rng) => rng.Next(6) switch
    {
        0 => "plain",
        1 => "esc\"\\/\b\f\n\r\t\u0000\u007f",
        2 => "<b>&amp;</b>'",
        3 => "ünï\U0001F600\u2028",
        4 => "",
        _ => new string('v', rng.Next(1, 600)),
    };

    private static Pair BuildObject(Random rng, int depth)
    {
        var n = new ResourceObject();
        var o = new LegacyResourceObject();
        var fields = rng.Next(0, depth == 0 ? 24 : 8);
        for (var i = 0; i < fields; i++)
        {
            var key = PickKey(rng);
            switch (rng.Next(depth < 3 ? 14 : 11))
            {
                case 0: { var v = rng.Next(int.MinValue, int.MaxValue); n.Add(key, v); o.Add(key, v); break; }
                case 1: { var v = rng.NextInt64(); n.Add(key, v); o.Add(key, v); break; }
                case 2: { var v = rng.Next(2) == 0; n.Add(key, v); o.Add(key, v); break; }
                case 3: { var v = (rng.NextDouble() - 0.5) * Math.Pow(10, rng.Next(-20, 20)); n.Add(key, v); o.Add(key, v); break; }
                case 4: { var v = (decimal)rng.Next() / 1000m; n.Add(key, v); o.Add(key, v); break; }
                case 5: { var v = PickString(rng); n.Add(key, v); o.Add(key, v); break; }
                case 6: n.Add(key, (string?)null); o.Add(key, null); break;
                case 7: { var v = PickString(rng); n.When(key, false, v); o.When(key, false, v); break; }
                case 8: { int? v = rng.Next(2) == 0 ? rng.Next() : null; n.WhenNotNull(key, v); o.WhenNotNull(key, v); break; }
                case 9: { var node = new JsonObject { [PickKey(rng)] = PickString(rng), ["arr"] = new JsonArray(1, "x", null) }; n.Add(key, node); o.Add(key, node); break; }
                case 10: { var v = (float)rng.NextDouble(); n.Add(key, v); o.Add(key, v); break; }
                case 11: { var child = BuildObject(rng, depth + 1); n.Add(key, child.New); o.Add(key, child.Old.ToJson()); break; }
                case 12:
                {
                    var na = new ResourceArray();
                    var oa = new LegacyResourceArray();
                    for (var j = rng.Next(0, 5); j > 0; j--)
                    {
                        if (rng.Next(2) == 0) { var child = BuildObject(rng, depth + 1); na.Add(child.New); oa.Add(child.Old.ToJson()); }
                        else { var s = PickString(rng); na.Add(s); oa.Add(s); }
                    }
                    n.Add(key, na); o.Add(key, oa.ToJson());
                    break;
                }
                default:
                {
                    var child = BuildObject(rng, depth + 1);
                    var cond = rng.Next(2) == 0;
                    n.MergeWhen(cond, () => child.New); o.MergeWhen(cond, () => child.Old);
                    break;
                }
            }
        }
        return new Pair(n, o);
    }

    private static JsonObject? PickExtras(Random rng)
    {
        if (rng.Next(3) != 0) return null;
        var extras = new JsonObject();
        for (var i = rng.Next(0, 3); i >= 0; i--)
            extras[rng.Next(3) == 0 ? "data" : PickKey(rng)] = rng.Next(2) == 0 ? PickString(rng) : new JsonObject { ["n"] = rng.Next(10) };
        return extras;
    }

    private static async Task<string> Outcome(Func<Task<string>> render)
    {
        try
        {
            var json = await render();
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
            return json;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return "threw " + e.GetType().Name;
        }
    }

    [Fact]
    public async Task FuzzedResources_MatchTheOracleAndParseStrictly()
    {
        var req = Request.Create("GET", "/");
        for (var seed = 0; seed < 1_500; seed++)
        {
            var rng = new Random(seed);
            var with = PickExtras(rng);
            var additional = PickExtras(rng);
            var wrap = rng.Next(4) switch { 0 => null, 1 => "item", 2 => PickKey(rng), _ => "data" };

            JsonResource resource;
            LegacyJsonResource legacy;
            switch (rng.Next(4))
            {
                case 0:
                {
                    var pair = BuildObject(rng, 0);
                    resource = new DelegateResource(_ => pair.New, with);
                    legacy = new LegacyDelegate(() => pair.Old, with);
                    break;
                }
                case 1:
                {
                    var pairs = Enumerable.Range(0, rng.Next(0, 30)).Select(_ => BuildObject(rng, 1)).ToArray();
                    resource = new ResourceCollection(pairs.Select(p => (JsonResource)new DelegateResource(_ => p.New)).ToList());
                    legacy = new LegacyResourceCollection(pairs.Select(p => (LegacyJsonResource)new LegacyDelegate(() => p.Old)).ToList());
                    break;
                }
                case 2:
                {
                    // Mixed items: shaped objects, nested collections, plain JsonNode resources and null.
                    var newItems = new List<JsonResource>();
                    var oldItems = new List<LegacyJsonResource>();
                    for (var i = rng.Next(0, 8); i > 0; i--)
                    {
                        switch (rng.Next(4))
                        {
                            case 0: { var p = BuildObject(rng, 2); newItems.Add(new DelegateResource(_ => p.New)); oldItems.Add(new LegacyDelegate(() => p.Old)); break; }
                            case 1:
                            {
                                var inner = Enumerable.Range(0, rng.Next(0, 4)).Select(_ => BuildObject(rng, 2)).ToArray();
                                newItems.Add(new ResourceCollection(inner.Select(p => new DelegateResource(_ => p.New))));
                                oldItems.Add(new LegacyResourceCollection(inner.Select(p => new LegacyDelegate(() => p.Old))));
                                break;
                            }
                            case 2: { var s = PickString(rng); newItems.Add(new NodeResource(() => new JsonObject { ["s"] = s })); oldItems.Add(new LegacyNodeResource(() => new JsonObject { ["s"] = s })); break; }
                            default: newItems.Add(new NodeResource(() => null)); oldItems.Add(new LegacyNodeResource(() => null)); break;
                        }
                    }
                    resource = new ResourceCollection(rng.Next(2) == 0 ? newItems : newItems.Select(x => x));
                    legacy = new LegacyResourceCollection(oldItems);
                    break;
                }
                default:
                {
                    var s = PickString(rng);
                    resource = new NodeResource(() => new JsonObject { ["data"] = s, ["k"] = new JsonArray(1, 2) });
                    legacy = new LegacyNodeResource(() => new JsonObject { ["data"] = s, ["k"] = new JsonArray(1, 2) });
                    break;
                }
            }

            // Apply the same option calls in the same random order to both.
            for (var step = rng.Next(0, 4); step > 0; step--)
            {
                switch (rng.Next(3))
                {
                    case 0: resource.Wrap(wrap!); legacy.Wrap(wrap!); break;
                    case 1: resource.WithoutWrapping(); legacy.WithoutWrapping(); break;
                    default: if (additional is not null) { resource.Additional(additional); legacy.Additional(additional); } break;
                }
            }

            var actual = await Outcome(() => RenderAsync(resource.ToResponse(req)));
            var expected = await Outcome(() => RenderAsync(legacy.ToResponse(req)));
            Assert.True(expected == actual, $"seed {seed}:\n expected {expected}\n actual   {actual}");
        }
    }

    [Fact]
    public void ResourceObjectAcrossInlineOverflowAndIndexedTiers_MatchesTheOracleAtEverySize()
    {
        for (var size = 0; size <= 40; size++)
        {
            var n = new ResourceObject();
            var o = new LegacyResourceObject();
            for (var i = 0; i < size; i++) { n.Add($"f{i}", i); o.Add($"f{i}", i); }
            // Overwrite every key once, and merge an object that overlaps half of the keys and adds new ones.
            for (var i = 0; i < size; i++) { n.Add($"f{i}", -i); o.Add($"f{i}", -i); }
            var merge = new ResourceObject();
            var mergeOld = new LegacyResourceObject();
            for (var i = size / 2; i < size + 7; i++) { merge.Add($"f{i}", i * 10); mergeOld.Add($"f{i}", i * 10); }
            n.MergeWhen(true, () => merge);
            o.MergeWhen(true, () => mergeOld);
            n.MergeWhen(true, () => n);

            var expected = o.ToJson().ToJsonString();
            Assert.Equal(expected, n.ToJson().ToJsonString());
            Assert.Equal(expected, Write(new ResourcePayload(ResourceValue.From(n), null, null)));
        }
    }
}

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Resources;
using LaraNet.Core.Support;
using Xunit;

namespace LaraNet.Tests.Helpers;

public sealed partial class ArrAndCollectionConformanceM26Tests
{
    private static readonly JsonSerializerOptions LooseJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly JsonObject Recorded = JsonNode.Parse(
        File.ReadAllText(Path.Combine(StrConformanceM26Tests.FindRepoRoot(), "conformance", "m26-laravel", "recorded", "laravel.json")))!.AsObject();

    private static void AssertJsonEqual(JsonNode? expected, object? actual, string label)
    {
        var expStr = expected?.ToJsonString(LooseJson) ?? "null";
        var actStr = JsonSerializer.Serialize(actual, LooseJson);
        Assert.True(expStr == actStr, $"Mismatch for {label}:\n  expected: {expStr}\n  actual:   {actStr}");
    }

    private static Dictionary<string, object?> AsKeyedDict<TK, TV>(Collection<TK, TV> c) where TK : notnull
        => c.ToDictionary().ToDictionary(kv => kv.Key.ToString()!, kv => (object?)kv.Value);

    private static object AsPhpJson<TK, TV>(Collection<TK, TV> c) where TK : notnull
        => c.IsList() ? (object)c.Values().ToList() : AsKeyedDict(c);

    [Fact]
    public void ArrMatchesEveryRecordedLaravelKey()
    {
        var exp = Recorded["arr"]!.AsObject();
        var checkedKeys = new HashSet<string>(StringComparer.Ordinal);
        void Cmp(string key, object? actual)
        {
            checkedKeys.Add(key);
            AssertJsonEqual(exp[key], actual, "arr." + key);
        }

        var nested = Arr.Map(
            ("products", Arr.Map(
                ("desk", Arr.Map(("price", 100), ("meta", Arr.Map(("color", "oak"))))),
                ("chair", Arr.Map(("price", 50), ("meta", Arr.Map(("color", null))))))),
            ("items", new List<object?>
            {
                Arr.Map(("id", 1), ("name", "a")),
                Arr.Map(("id", 2), ("name", "b")),
            }),
            ("a.b", "literal-dot"),
            ("a", Arr.Map(("b", "nested-dot"))),
            ("empty", new List<object?>()),
            ("nullVal", null));

        Cmp("get_nested", Arr.Get(nested, "products.desk.price"));
        Cmp("get_missing_default", Arr.Get(nested, "products.missing.price", "fallback"));
        Cmp("get_null_vs_missing", Arr.Map(
            ("nullVal_with_default", Arr.Get(nested, "nullVal", "fallback")),
            ("missing_with_default", Arr.Get(nested, "missing", "fallback")),
            ("exists_nullVal", Arr.Exists(nested, "nullVal")),
            ("exists_missing", Arr.Exists(nested, "missing")),
            ("has_nullVal", Arr.Has(nested, "nullVal")),
            ("has_missing", Arr.Has(nested, "missing"))));
        Cmp("get_numeric_segment", Arr.Get(nested, "items.1.name"));
        Cmp("get_literal_dot_wins", Arr.Get(nested, "a.b"));
        Cmp("has_all", Arr.HasAll(nested, ["products.desk.price", "nullVal"]));
        Cmp("has_any", Arr.HasAny(nested, ["nope", "products.desk.price"]));
        Cmp("dot", Arr.Dot(nested));
        Cmp("undot", Arr.Undot(new Dictionary<string, object?>
        {
            ["products.desk.price"] = 100,
            ["products.chair.price"] = 50,
            ["a.0"] = "x",
            ["a.1"] = "y",
            ["n"] = null,
        }));
        Cmp("roundtrip_empty", Arr.Undot(Arr.Dot(Arr.Map(("empty", new List<object?>()), ("sub", Arr.Map(("x", 1), ("y", null)))))));
        Cmp("only", Arr.Only(Arr.Map(("name", "Desk"), ("price", 100), ("orders", 10)), ["name", "price"]));
        Cmp("except", Arr.Except(Arr.Map(("name", "Desk"), ("price", 100), ("orders", 10)), ["price"]));
        Cmp("onlyValues", Arr.OnlyValues(Arr.Map(("a", 1), ("b", 2), ("c", 3)), [1, 3]));
        Cmp("exceptValues", Arr.ExceptValues(Arr.Map(("a", 1), ("b", 2), ("c", 3)), [2]));
        Cmp("collapse", Arr.Collapse<int>([[1, 2], [3, 4], [5]]));
        var flat = Arr.Map(("a", new List<object?> { 1, new List<object?> { 2, new List<object?> { 3 } } }), ("b", 4));
        Cmp("flatten_inf", Arr.Flatten(flat.Values));
        Cmp("flatten_1", Arr.Flatten(flat.Values, 1));
        var (divK, divV) = Arr.Divide(Arr.Map(("name", "Desk"), ("price", 100)));
        Cmp("divide", new object[] { divK, divV });
        Cmp("crossJoin", Arr.CrossJoin(new object?[] { 1, 2 }, new object?[] { "a", "b" }));
        Cmp("isAssoc", new[] { Arr.IsAssoc(Arr.Map(("a", 1))), Arr.IsAssoc(new List<object?> { 1, 2, 3 }), Arr.IsAssoc(new List<object?>()) });
        Cmp("isList", new[] { Arr.IsList(new List<object?> { 1, 2, 3 }), Arr.IsList(Arr.Map(("a", 1))), Arr.IsList(Arr.Map(("1", "a"), ("0", "b"))), Arr.IsList(new List<object?>()) });
        Cmp("join", new[] { Arr.Join(["Tailwind", "Alpine", "Laravel"], ", "), Arr.Join(["Tailwind", "Alpine", "Laravel"], ", ", ", and ") });
        Cmp("pluck", Arr.Pluck((List<object?>)nested["items"]!, "name"));
        Cmp("pluck_keyed", Arr.Pluck((List<object?>)nested["items"]!, "name", "id"));
        Cmp("prependKeysWith", Arr.PrependKeysWith(Arr.Map(("name", "Desk"), ("price", 100)), "product."));
        Cmp("query", Arr.Query(Arr.Map(("name", "Taylor"), ("order", Arr.Map(("column", "created_at"), ("direction", "desc"))))));
        Cmp("toCssClasses", Arr.ToCssClasses([("p-4", true), ("font-bold", true), ("bg-red", false)]));
        Cmp("toCssStyles", Arr.ToCssStyles([("background-color: blue", true), ("color: white", true), ("font-bold", false)]));
        Cmp("wrap", new object[] { Arr.Wrap("str"), Arr.Wrap<object?>(null), Arr.Wrap<int>([1, 2]) });

        checkedKeys.Add("sole");
        Assert.True(exp["sole"]!["ok"]!["ok"]!.GetValue<bool>());
        Assert.Equal(exp["sole"]!["ok"]!["value"]!.GetValue<int>(), Arr.Sole([10]));
        Assert.False(exp["sole"]!["empty"]!["ok"]!.GetValue<bool>());
        var soleEmptyEx = Assert.Throws<ItemNotFoundException>(() => Arr.Sole(Array.Empty<int>()));
        Assert.EndsWith(nameof(ItemNotFoundException), exp["sole"]!["empty"]!["exception"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, exp["sole"]!["empty"]!["message"]!.GetValue<string>());
        Assert.NotEmpty(soleEmptyEx.Message);
        Assert.False(exp["sole"]!["multi"]!["ok"]!.GetValue<bool>());
        var soleMultiEx = Assert.Throws<MultipleItemsFoundException>(() => Arr.Sole([1, 2]));
        Assert.EndsWith(nameof(MultipleItemsFoundException), exp["sole"]!["multi"]!["exception"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(exp["sole"]!["multi"]!["message"]!.GetValue<string>(), soleMultiEx.Message);

        Cmp("whereNotNull", Arr.WhereNotNull(Arr.Map(("a", 1), ("b", null), ("c", 0), ("d", ""))));
        Cmp("select", Arr.Select([Arr.Map(("id", 1), ("name", "a"), ("secret", "x")), Arr.Map(("id", 2), ("name", "b"), ("secret", "y"))], ["id", "name"]));

        // Verify EVERY recorded key in arr was compared
        foreach (var (k, _) in exp)
            Assert.Contains(k, checkedKeys);
    }

    [Fact]
    public void ArrIsListSortRecursiveUndotPushAndMutatorsBehaveLikeLaravel()
    {
        // Regression for M4: OrderedDictionary implements IList, so IsList/IsAssoc/SortRecursive/ToList/Push must check IDictionary first.
        var map = Arr.Map(("b", 1), ("a", 2));
        Assert.False(Arr.IsList(map));
        Assert.True(Arr.IsAssoc(map));

        var sorted = Assert.IsType<OrderedDictionary<string, object?>>(Arr.SortRecursive(map));
        Assert.Equal(["a", "b"], sorted.Keys.ToArray());
        var sortedDesc = Assert.IsType<OrderedDictionary<string, object?>>(Arr.SortRecursiveDesc(map));
        Assert.Equal(["b", "a"], sortedDesc.Keys.ToArray());

        var toListKept = Assert.IsType<OrderedDictionary<string, object?>>(Arr.ToList(map));
        Assert.Equal(["b", "a"], toListKept.Keys.ToArray());

        Assert.Throws<InvalidOperationException>(() => Arr.Push(Arr.Map(("m", map)), "m", 99));

        // Regression for M5: Undot(Dot(...)) rebuilds lists from sequential numeric segments.
        var rt = Arr.Undot(Arr.Dot(Arr.Map(("tags", new List<object?> { "x", "y" }))));
        var tags = Assert.IsType<List<object?>>(rt["tags"]);
        Assert.Equal(["x", "y"], tags);

        // Accessible, Add, Pull, Push, Prepend, Forget, Typed getters, From, MapSpread
        Assert.True(Arr.Accessible(map));
        Assert.True(Arr.Accessible(new List<object?>()));
        Assert.False(Arr.Accessible("scalar"));

        var mut = Arr.Map(("a", 1));
        Arr.Add(mut, "a", 2);
        Arr.Add(mut, "b", 3);
        Assert.Equal(1, mut["a"]);
        Assert.Equal(3, mut["b"]);
        Assert.Equal(3, Arr.Pull(mut, "b"));
        Assert.False(Arr.Has(mut, "b"));
        Arr.Push(mut, "list", "x", "y");
        Assert.Equal(new object?[] { "x", "y" }, Assert.IsType<List<object?>>(mut["list"]));
        var prep = Arr.Prepend(mut, "first", "head");
        Assert.Equal("head", prep.Keys.First());
        Arr.Forget(mut, "a");
        Assert.False(Arr.Has(mut, "a"));

        var typed = Arr.Map(("s", "hi"), ("i", 7), ("f", 2.5), ("b", true), ("arr", new List<object?> { 1 }));
        Assert.Equal("hi", Arr.String(typed, "s"));
        Assert.Equal(7, Arr.Integer(typed, "i"));
        Assert.Equal(2.5, Arr.Float(typed, "f"));
        Assert.True(Arr.Boolean(typed, "b"));
        Assert.NotNull(Arr.Array_(typed, "arr"));
        Assert.Throws<InvalidOperationException>(() => Arr.Integer(typed, "s"));

        var fromCopy = Assert.IsType<OrderedDictionary<string, object?>>(Arr.From(map));
        Assert.Equal(2, fromCopy.Count);
        Assert.Equal(["1:a", "2:b"], Arr.MapSpread<object?, string>([new object?[] { 1, "a" }, new object?[] { 2, "b" }], (x, y) => $"{x}:{y}"));
    }

    [Fact]
    public void ArrRejectsExcessiveDotPathDepth()
    {
        var deepPath = string.Join('.', Enumerable.Repeat("a", Collection<int, int>.MaxDepth + 5));
        var map = Arr.Map();
        Assert.Throws<ArgumentException>(() => Arr.Get(map, deepPath));
        Assert.Throws<ArgumentException>(() => Arr.Set(map, deepPath, 1));
    }

    [Fact]
    public void CollectionAndLazyCollectionMatchEveryRecordedLaravelKey()
    {
        var exp = Recorded["collections"]!.AsObject();
        var checkedKeys = new HashSet<string>(StringComparer.Ordinal);
        void Cmp(string key, object? actual)
        {
            checkedKeys.Add(key);
            AssertJsonEqual(exp[key], actual, "collections." + key);
        }

        var itemsDict = new OrderedDictionary<string, OrderedDictionary<string, object?>>
        {
            ["first"] = Arr.Map(("name", "b"), ("group", "x"), ("score", 20), ("meta", Arr.Map(("k", "m1")))),
            ["second"] = Arr.Map(("name", "a"), ("group", "y"), ("score", 20), ("meta", Arr.Map(("k", "m2")))),
            ["third"] = Arr.Map(("name", "c"), ("group", "x"), ("score", 10), ("meta", Arr.Map(("k", "m1")))),
            ["fourth"] = Arr.Map(("name", "a"), ("group", "y"), ("score", 30), ("meta", Arr.Map(("k", "m2")))),
        };
        var col = Collection.Make(itemsDict);
        var lazy = new LazyCollection<string, OrderedDictionary<string, object?>>(() => itemsDict);

        Cmp("filter_keeps_keys", AsKeyedDict(Collection.Make(new Dictionary<int, string> { [10] = "a", [20] = "b", [30] = "c" }).Filter((_, k) => k != 20)));
        Cmp("values_reindexes", Collection.Make(new Dictionary<int, string> { [10] = "a", [30] = "c" }).Values().ToList());
        Cmp("reject_keeps_keys", AsKeyedDict(Collection.Make(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2, ["c"] = 3 }).Reject(v => v == 2)));

        checkedKeys.Add("sole_empty");
        Assert.False(exp["sole_empty"]!["ok"]!.GetValue<bool>());
        var colSoleEmptyEx = Assert.Throws<ItemNotFoundException>(() => Collection.Empty<int>().Sole());
        Assert.EndsWith(nameof(ItemNotFoundException), exp["sole_empty"]!["exception"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, exp["sole_empty"]!["message"]!.GetValue<string>());
        Assert.NotEmpty(colSoleEmptyEx.Message);

        checkedKeys.Add("sole_multi");
        Assert.False(exp["sole_multi"]!["ok"]!.GetValue<bool>());
        var colSoleMultiEx = Assert.Throws<MultipleItemsFoundException>(() => Collection.Of(1, 2).Sole());
        Assert.EndsWith(nameof(MultipleItemsFoundException), exp["sole_multi"]!["exception"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(exp["sole_multi"]!["message"]!.GetValue<string>(), colSoleMultiEx.Message);

        checkedKeys.Add("sole_one");
        Assert.True(exp["sole_one"]!["ok"]!.GetValue<bool>());
        Assert.Equal(exp["sole_one"]!["value"]!.GetValue<int>(), Collection.Of(42).Sole());

        checkedKeys.Add("firstOrFail_empty");
        Assert.False(exp["firstOrFail_empty"]!["ok"]!.GetValue<bool>());
        var colFirstFailEx = Assert.Throws<ItemNotFoundException>(() => Collection.Empty<int>().FirstOrFail());
        Assert.EndsWith(nameof(ItemNotFoundException), exp["firstOrFail_empty"]!["exception"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, exp["firstOrFail_empty"]!["message"]!.GetValue<string>());
        Assert.NotEmpty(colFirstFailEx.Message);

        Cmp("chunk_preserves_keys", Collection.Make(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2, ["c"] = 3, ["d"] = 4, ["e"] = 5 }).Chunk(2).Values().Select(AsKeyedDict).ToList());
        Cmp("chunkWhile", Collection.Of("a", "a", "b", "b", "b", "a").ChunkWhile((v, _, chunk) => v == chunk.Last()).Values().Select(AsPhpJson).ToList());
        Cmp("sliding", Collection.Of(1, 2, 3, 4, 5).Sliding(3, 1).Values().Select(c => c.Values().ToList()).ToList());
        Cmp("split", Collection.Of(1, 2, 3, 4, 5).Split(3).Values().Select(c => c.Values().ToList()).ToList());
        Cmp("splitIn", Collection.Of(1, 2, 3, 4, 5, 6, 7).SplitIn(3).Values().Select(c => c.Values().ToList()).ToList());
        var (partPass, partFail) = Collection.Make(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2, ["c"] = 3, ["d"] = 4 }).Partition(v => v % 2 == 0);
        Cmp("partition_keeps_keys", new object[] { AsKeyedDict(partPass), AsKeyedDict(partFail) });

        Cmp("groupBy_nested", AsKeyedDict(col.GroupBy("meta.k", preserveKeys: true).Map(g => g.Keys().ToList())));
        Cmp("groupBy_multi", AsKeyedDict(col.GroupBy("group", preserveKeys: true).Map(g => AsKeyedDict(g.GroupBy("meta.k", preserveKeys: true).Map(h => h.Keys().ToList())))));
        Cmp("sortBy_multi_stable", col.SortBy(
            SortCriterion<OrderedDictionary<string, object?>>.By(x => x["score"]),
            SortCriterion<OrderedDictionary<string, object?>>.By(x => x["name"])).Keys().ToList());

        Cmp("unique_loose", AsPhpJson(Collection.Of<object?>(1, "1", 2, "2", 2).Unique()));
        Cmp("unique_strict", AsPhpJson(Collection.Of<object?>(1, "1", 2, "2", 2).UniqueStrict()));
        Cmp("duplicates_strict", AsPhpJson(Collection.Of<object?>(1, "1", 2, "2", 2).DuplicatesStrict()));
        Cmp("countBy", AsKeyedDict(Collection.Of("alice@gmail.com", "bob@yahoo.com", "carlos@gmail.com").CountBy(e => e[(e.IndexOf('@') + 1)..])));

        Cmp("stats", Arr.Map(
            ("sum", Collection.Of(1, 2, 3, 4).Sum(x => x)),
            ("avg", Collection.Of(1, 2, 3, 4).Avg()),
            ("median_even", Collection.Of(10, 10, 20, 40).Median()),
            ("median_odd", Collection.Of(10, 10, 20).Median()),
            ("mode", Collection.Of(10, 10, 20, 40).Mode()?.Values().ToList()),
            ("percentage", Collection.Of(1, 1, 2, 2, 2).Percentage(v => v == 1))));

        Cmp("diff_intersect", Arr.Map(
            ("diff", AsPhpJson(Collection.Of(1, 2, 3, 4, 5).Diff([2, 4, 6]))),
            ("diffKeys", AsKeyedDict(Collection.Make(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2, ["c"] = 3 }).DiffKeys(["b"]))),
            ("intersect", AsPhpJson(Collection.Of(1, 2, 3, 4, 5).Intersect([2, 4, 6]))),
            ("intersectByKeys", AsKeyedDict(Collection.Make(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2, ["c"] = 3 }).IntersectByKeys(["b", "d"]))),
            ("union", AsKeyedDict(Collection.Make(new Dictionary<int, string> { [1] = "a", [2] = "b" }).Union(Collection.Make(new Dictionary<int, string> { [2] = "B", [3] = "c" }))))));

        Cmp("combine_zip", Arr.Map(
            ("combine", AsKeyedDict(Collection.Of("name", "age").Combine(new object?[] { "George", 29 }))),
            ("zip", Collection.Of("Chair", "Desk").Zip([100, 200]).Values().Select(p => new object?[] { p.Left, p.Right }).ToList()),
            ("pipe", Collection.Of(1, 2, 3).Pipe(c => c.Sum(x => x)))));

        // Regression for N6: Splice renumbers removed integer keys and refuses replacement on string keys.
        var sp1 = Collection.Of(1, 2, 3, 4, 5);
        var sp1Removed = sp1.Splice(2);
        var sp2 = Collection.Of(1, 2, 3, 4, 5);
        var sp2Removed = sp2.Splice(1, 2, [9, 10]);
        var sp3 = Collection.Make(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2, ["c"] = 3 });
        var sp3Removed = sp3.Splice(1, 1);
        Cmp("splice", Arr.Map(
            ("tail_removed", AsPhpJson(sp1Removed)),
            ("tail_left", AsPhpJson(sp1)),
            ("replace_removed", AsPhpJson(sp2Removed)),
            ("replace_left", AsPhpJson(sp2)),
            ("assoc_removed", AsKeyedDict(sp3Removed)),
            ("assoc_left", AsKeyedDict(sp3))));
        Assert.Throws<NotSupportedException>(() =>
            Collection.Make(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 }).Splice(0, 1, [99]));

        Cmp("lazy_matches_eager", Arr.Map(
            ("filter_keys", lazy.Filter((v, _) => (string)v["group"]! == "x").Keys().ToList()),
            ("chunk", lazy.Chunk(2).Values().Collect().Values().Select(c => c.Keys().ToList()).ToList()),
            ("take", Collection.Lazy(Enumerable.Range(1, 100)).Filter(n => n % 2 == 0).Take(5).Values().ToList())));

        // Verify EVERY recorded key in collections was compared
        foreach (var (k, _) in exp)
            Assert.Contains(k, checkedKeys);
    }

    [Fact]
    public void CollectionExtendedMethodsLazyAndInteropWork()
    {
        // New B2 methods: HasMany, GetOrPut, WhereInStrict/WhereNotInStrict, DoesntContainStrict,
        // ReduceWithKeys, ReduceSpread, MapToDictionary, DiffUsing/IntersectUsing, PipeInto, Unshift,
        // ToBase, FromJson/ToPrettyJson, MapSpread/EachSpread, CollapseWithKeys, MergeRecursive/ReplaceRecursive
        var c = Collection.Of(1, 2, 3);
        Assert.True(c.HasMany());
        Assert.Equal([1, 2, 3], c.ToArray());
        Assert.Equal(c.ToBase().ToArray(), c.ToArray());
        Assert.Equal(4, c.Unshift(0).Count);
        Assert.Equal(0, c.First());

        var dictCol = Collection.Make(new Dictionary<string, int> { ["a"] = 1 });
        Assert.Equal(1, dictCol.GetOrPut("a", 99));
        Assert.Equal(2, dictCol.GetOrPut("b", () => 2));
        Assert.Equal(2, dictCol["b"]);

        var objCol = Collection.Of<object?>(1, "1", 2);
        Assert.Single(objCol.WhereInStrict(x => x, [1]));
        Assert.Equal(2, objCol.WhereNotInStrict(x => x, [1]).Count);
        Assert.True(objCol.DoesntContainStrict("2"));
        Assert.False(objCol.DoesntContainStrict(1));

        var reduced = Collection.Make(new Dictionary<string, int> { ["a"] = 2, ["b"] = 3 })
            .ReduceWithKeys((acc, v, k) => acc + $"{k}:{v};", "");
        Assert.Equal("a:2;b:3;", reduced);
        var (sum, count) = Collection.Of(10, 20, 30).ReduceSpread((s, n, v) => (s + v, n + 1), 0, 0);
        Assert.Equal((60, 3), (sum, count));

        var byGroup = Collection.Of(("x", 1), ("y", 2), ("x", 3))
            .MapToDictionary((pair, _) => KeyValuePair.Create(pair.Item1, pair.Item2));
        Assert.Equal([1, 3], byGroup["x"]);

        Assert.Equal(["a"], Collection.Of("a", "B").DiffUsing(["b"], StringComparer.OrdinalIgnoreCase.Compare).Values().ToArray());
        Assert.Equal(["B"], Collection.Of("a", "B").IntersectUsing(["b"], StringComparer.OrdinalIgnoreCase.Compare).Values().ToArray());
        Assert.Equal(["a"], Collection.Make(new Dictionary<string, int> { ["a"] = 1, ["B"] = 2 })
            .DiffKeysUsing([KeyValuePair.Create("b", 9)], StringComparer.OrdinalIgnoreCase.Compare).Keys().ToArray());
        Assert.Equal(["a"], Collection.Make(new Dictionary<string, int> { ["a"] = 1, ["B"] = 2 })
            .DiffAssocUsing([KeyValuePair.Create("b", 2)], StringComparer.OrdinalIgnoreCase.Compare).Keys().ToArray());
        Assert.Equal(["B"], Collection.Make(new Dictionary<string, int> { ["a"] = 1, ["B"] = 2 })
            .IntersectAssocUsing([KeyValuePair.Create("b", 2)], StringComparer.OrdinalIgnoreCase.Compare).Keys().ToArray());

        Assert.Equal(6, Collection.Of(1, 2, 3).PipeInto(x => x.Sum(v => v)));

        var pairs = Collection.Of<IReadOnlyList<int>>([1, 2], [3, 4]);
        Assert.Equal([3, 7], pairs.MapSpread((a, b) => a + b).ToArray());
        var spreadSum = 0;
        pairs.EachSpread((a, b) => spreadSum += a * b);
        Assert.Equal(14, spreadSum);

        var collapsed = Collection.Of(
            Collection.Make(new Dictionary<string, int> { ["a"] = 1 }),
            Collection.Make(new Dictionary<string, int> { ["b"] = 2 })).CollapseWithKeys();
        Assert.Equal(2, collapsed["b"]);

        var merged = Collection.Make(Arr.Map(("a", 1), ("nested", Arr.Map(("x", 1)))))
            .MergeRecursive(Arr.Map(("a", 2), ("nested", Arr.Map(("y", 2)))));
        Assert.Equal(new object?[] { 1, 2 }, Assert.IsType<List<object?>>(merged["a"]));
        var replaced = Collection.Make(Arr.Map(("a", 1), ("nested", Arr.Map(("x", 1), ("z", 9)))))
            .ReplaceRecursive(Arr.Map(("a", 2), ("nested", Arr.Map(("x", 99)))));
        Assert.Equal(2, replaced["a"]);
        Assert.Equal(99, Arr.Get(replaced["nested"], "x"));
        Assert.Equal(9, Arr.Get(replaced["nested"], "z"));

        var json = Collection.Of(1, 2, 3).ToPrettyJson(TestIntListJsonContext.Default.ListInt32);
        Assert.Contains('\n', json);
        Assert.Equal([1, 2, 3], Collection.FromJson(json, TestIntListJsonContext.Default.ListInt32).ToArray());

        // Infinite LazyCollection + WithHeartbeat
        static IEnumerable<int> Naturals() { for (var i = 1; ; i++) yield return i; }
        var beats = 0;
        var firstFiveEvens = Collection.Lazy(Naturals())
            .WithHeartbeat(TimeSpan.Zero, () => beats++)
            .Filter(x => x % 2 == 0)
            .Take(5)
            .Values()
            .Collect();
        Assert.Equal([2, 4, 6, 8, 10], firstFiveEvens.ToArray());
        Assert.True(beats > 0);

        // M21 & M23 interop
        var paginator = Collection.Range(1, 25).Paginate(perPage: 10, page: 2);
        Assert.Equal(25, paginator.Total);
        Assert.Equal(10, paginator.Items.Count);
        Assert.Equal(11, paginator.ToCollection().First());

        var simple = Collection.Range(1, 25).SimplePaginate(perPage: 10, page: 2);
        Assert.True(simple.HasMorePages());
        Assert.Equal(10, simple.Items.Count);

        var rc = Collection.Range(1, 3).ToResourceCollection(i => new SimpleNumResource(i));
        Assert.NotNull(rc);

        // Additional Arr & Collection methods backed by Same rows (N9)
        Assert.True(Arr.Every([2, 4], (v, _) => v % 2 == 0));
        Assert.True(Arr.Some([1, 2], (v, _) => v == 2));
        Assert.Equal([3, 2, 1], Arr.SortDesc([1, 3, 2]));
        Assert.Equal(3, Arr.Shuffle([1, 2, 3]).Count);

        var flip = Collection.Make(new Dictionary<string, string> { ["a"] = "x", ["b"] = "y" }).Flip();
        Assert.Equal("a", flip["x"]);
        Assert.True(Collection.Of(1).IsNotEmpty());
        Assert.True(Collection.Of(1).ContainsOneItem());
        Assert.True(Collection.Of(1).HasSole());
        Assert.True(Collection.Of(1, 2).ContainsManyItems());
        Assert.Equal(2, Collection.Of(1, 2).MapWithKeys((v, _) => KeyValuePair.Create($"k{v}", v))["k2"]);
        Assert.Equal([1, 3], Collection.Of(("g", 1), ("h", 2), ("g", 3)).MapToGroups((p, _) => KeyValuePair.Create(p.Item1, p.Item2))["g"].ToArray());
        Assert.Equal([1, 10, 2, 20], Collection.Of(1, 2).FlatMap(v => new[] { v, v * 10 }).ToArray());
        var tr = Collection.Of(1, 2);
        tr.Transform(v => v * 3);
        Assert.Equal([3, 6], tr.ToArray());
        Assert.Single(Collection.Of<object?>(1, "1").WhereStrict(x => x, 1));
        Assert.Equal([2, 3], Collection.Of(1, 2, 3, 4).WhereBetween(x => x, 2, 3).Values().ToArray());
        Assert.Equal([1, 4], Collection.Of(1, 2, 3, 4).WhereNotBetween(x => x, 2, 3).Values().ToArray());
        Assert.Equal(["hi"], Collection.Of<object?>(1, "hi", 2).WhereInstanceOf<string>().Values().ToArray());
        Assert.Equal(2, Collection.Of(1, 2, 3).FirstWhere(x => x, 2));
        Assert.True(Collection.Of<object?>(1, "1").ContainsStrict(1));
        Assert.True(Collection.Of(2, 4).Every(x => x % 2 == 0));
        Assert.True(Collection.Of(1, 2).Some(x => x == 2));
        Assert.Equal(6, Collection.Of(1, 2, 3).Reduce((acc, v) => acc + v, 0));
        Assert.Equal(2.0, Collection.Of(1, 2, 3).Average());
        Assert.Equal([3, 4], Collection.Of(1, 2, 3, 4, 5).ForPage(2, 2).Values().ToArray());
        Assert.Equal([1, 3, 5], Collection.Of(1, 2, 3, 4, 5).Nth(2).Values().ToArray());
        Assert.Equal([1, 2], Collection.Of(1, 2, 3, 4).TakeWhile(x => x < 3).Values().ToArray());
        Assert.Equal([1, 2], Collection.Of(1, 2, 3, 4).TakeUntil(x => x == 3).Values().ToArray());
        Assert.Equal([3, 4], Collection.Of(1, 2, 3, 4).SkipUntil(x => x == 3).Values().ToArray());
        Assert.Equal([1, 2, 0, 0], Collection.Of(1, 2).Pad(4, 0).ToArray());
        Assert.Equal([3, 2, 1], Collection.Of(1, 3, 2).SortDesc().Values().ToArray());
        Assert.Equal([3, 2, 1], Collection.Of(1, 3, 2).SortByDesc(x => x).Values().ToArray());
        Assert.Equal(["a", "b"], Collection.Make(new Dictionary<string, int> { ["b"] = 1, ["a"] = 2 }).SortKeys().Keys().ToArray());
        Assert.Equal(["b", "a"], Collection.Make(new Dictionary<string, int> { ["a"] = 2, ["b"] = 1 }).SortKeysDesc().Keys().ToArray());
        Assert.Equal(["a", "B"], Collection.Make(new Dictionary<string, int> { ["B"] = 1, ["a"] = 2 }).SortKeysUsing(StringComparer.OrdinalIgnoreCase.Compare).Keys().ToArray());
        Assert.Equal(3, Collection.Of(1, 2, 3).Shuffle().Count);
        Assert.Equal([2], Collection.Of(1, 2, 2, 3).Duplicates().Values().ToArray());
        Assert.Equal(["b"], Collection.Make(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 }).DiffAssoc(Collection.Make(new Dictionary<string, int> { ["a"] = 1, ["b"] = 9 })).Keys().ToArray());
        Assert.Equal(["a"], Collection.Make(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 }).IntersectAssoc(Collection.Make(new Dictionary<string, int> { ["a"] = 1, ["b"] = 9 })).Keys().ToArray());
        Assert.Equal("a-b", Collection.Of("a", "b").Implode("-"));
        Assert.Equal(6, Collection.Of(1, 2).PipeThrough([c => ((Collection<int, int>)c!).Sum(x => x), v => (int)v! * 2]));
        Assert.Equal(1, Collection.Of(1).UnlessEmpty(c => c.Map(x => x)).First());
        Assert.Empty(Collection.Empty<int>().UnlessNotEmpty(c => c));
        Assert.Equal(2, Collection.Of(1, 2).Ensure<int>().Count);
        var sh = Collection.Of(10, 20);
        Assert.Equal(10, sh.Shift());
        Assert.Equal([1, 2, 1, 2], Collection.Of(1, 2).Multiply(2).ToArray());
        var tappedLazy = 0;
        Assert.Equal([1, 2], Collection.Lazy([1, 2]).TapEach(_ => tappedLazy++).ToList());
        Assert.Equal(2, tappedLazy);
        Assert.Equal([1, 2], Collection.Lazy([1, 2]).TakeUntilTimeout(DateTimeOffset.UtcNow.AddMinutes(1)).ToList());
    }

    private sealed class SimpleNumResource(int value) : JsonResource<int>(value)
    {
        protected override ResourceObject ToArray(Request request) => new ResourceObject().Add("id", Model);
    }

    [JsonSerializable(typeof(List<int>))]
    private sealed partial class TestIntListJsonContext : JsonSerializerContext;
}

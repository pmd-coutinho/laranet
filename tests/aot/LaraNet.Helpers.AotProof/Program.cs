using System.Text.Json.Serialization;
using LaraNet.Core.Localization;
using LaraNet.Core.Support;
using LaraNet.Testing.Fakes;

// 1. Str, Stringable, Markdown (inline + autolink safe mode), Ulid, Uuid
var slug = Str.Slug("Café résumé naïve!");
if (slug != "cafe-resume-naive") throw new Exception($"Bad slug: {slug}");
var chained = Str.Of("  Hello World  ").Trim().Lower().Replace("world", "laranet").Title().Value;
if (chained != "Hello Laranet") throw new Exception($"Bad Stringable: {chained}");
var md = Str.Markdown("**bold** [bad](javascript:alert(1)) <javascript:alert(1)> <vbscript:msgbox(1)> <file:///etc/passwd> <script>x</script>");
if (!md.Contains("<strong>bold</strong>", StringComparison.Ordinal)
    || md.Contains("href=", StringComparison.Ordinal)
    || md.Contains("<script", StringComparison.Ordinal))
    throw new Exception($"Bad Markdown: {md}");
if (!Str.IsUuid(Str.Uuid7().ToString()) || !Str.IsUlid(Str.Ulid().ToString()))
    throw new Exception("Bad UUID/ULID");

// 2. Arr (dot paths, IsList/IsAssoc, Undot roundtrip)
var map = Arr.Map(("user", Arr.Map(("name", "Ana"))), ("tags", new List<object?> { "a", "b" }));
if (Arr.Get(map, "user.name") as string != "Ana") throw new Exception("Bad Arr.Get");
if (Arr.IsList(map) || !Arr.IsAssoc(map)) throw new Exception("Bad Arr.IsList/IsAssoc");
var roundtripped = Arr.Undot(Arr.Dot(map));
if (roundtripped["tags"] is not List<object?> rtTags || rtTags.Count != 2) throw new Exception("Bad Arr.Undot");

// 3. Collection & LazyCollection (SortBy, GroupBy, KeyBy, Pluck string path, IDataSource, AOT JSON)
var items = Collection.Of(
    new AotItem(2, "b", "x"),
    new AotItem(1, "a", "y"),
    new AotItem(3, "c", "x"));
var sorted = items.SortBy(x => x.Id).Values();
if (sorted[0].Id != 1 || sorted[2].Id != 3) throw new Exception("Bad SortBy");
var grouped = items.GroupBy(x => x.Group);
if (grouped["x"].Count != 2 || grouped["y"].Count != 1) throw new Exception("Bad GroupBy");
var keyed = items.KeyBy(x => x.Name);
if (keyed["b"].Id != 2) throw new Exception("Bad KeyBy");
var pluckedPath = Collection.Of<object?>(new AotRow("alpha"), new AotRow("beta")).Pluck("meta.name");
if (pluckedPath[0] as string != "alpha" || pluckedPath[1] as string != "beta") throw new Exception("Bad Pluck string path");

var json = items.ToJson(AotJsonContext.Default.AotItem);
var prettyJson = items.ToPrettyJson(AotJsonContext.Default.ListAotItem);
var parsed = Collection.FromJson(json, AotJsonContext.Default.ListAotItem);
if (parsed.Count != 3 || !prettyJson.Contains('\n')) throw new Exception("Bad AOT Collection JSON");

var sum = Collection.Range(1, 5).Map(x => x * 2).Filter(x => x > 4).Sum(x => x);
if (sum != 24) throw new Exception($"Bad Collection sum: {sum}");
static IEnumerable<int> Counter() { for (var i = 1; ; i++) yield return i; }
var lazy = Collection.Lazy(Counter()).Take(3).Values().Collect();
if (lazy.Count != 3 || lazy[2] != 3) throw new Exception("Bad LazyCollection");

// 4. Number
if (Number.Clamp(150, 0, 100) != 100) throw new Exception("Bad Number.Clamp");
if (Number.Format(1000, locale: "en") != "1,000") throw new Exception("Bad Number.Format");
var pairs = Number.Pairs(25L, 10L);
if (pairs.Count != 3 || pairs[0] != (0L, 9L)) throw new Exception("Bad Number.Pairs");

// 5. Pipeline
var piped = Pipeline.Send(5).Through((v, next) => next(v * 2)).Then(v => v + 1);
if (piped != 11) throw new Exception($"Bad Pipeline: {piped}");

// 6. Lottery
Lottery.AlwaysWin();
if (Lottery.Odds(1, 1000).Winner(() => 1).Loser(() => 0).Choose() != 1) throw new Exception("Bad Lottery");
Lottery.DetermineResultsNormally();

// 7. Benchmark
var (val, ms) = Benchmark.Value(() => 42);
if (val != 42 || ms < 0) throw new Exception("Bad Benchmark");

// 8. SleepFake
using (var sleep = SleepFake.Start())
{
    Sleep.For(5).Seconds().Run();
    sleep.AssertSleptTimes(1);
}

// 9. Process (real child process, array form without shell, plus timeout/kill)
var procResult = await Process.RunAsync(["/bin/echo", "aot-ok"]);
if (!procResult.Successful || procResult.Output.Trim() != "aot-ok")
    throw new Exception($"Bad Process: {procResult.ExitCode} {procResult.Output}");
var timedOut = false;
try
{
    await Process.Command(["/bin/sleep", "10"]).Timeout(0.2).RunAsync();
}
catch (ProcessTimedOutException)
{
    timedOut = true;
}
if (!timedOut) throw new Exception("Process timeout did not fire under AOT");

// 10. ProcessFake
using (var fake = ProcessFake.Start().Stub("fake*", ProcessFake.Result("stubbed")))
{
    var fakeResult = await Process.RunAsync("fake-cmd");
    if (fakeResult.Output != "stubbed") throw new Exception("Bad ProcessFake");
    fake.AssertRan("fake*");
}

// 11. Concurrency
var concurrent = await Concurrency.RunAsync(() => 10, () => 20);
if (concurrent[0] + concurrent[1] != 30) throw new Exception("Bad Concurrency");

Console.WriteLine("LaraNet.Helpers.AotProof OK");

sealed record AotItem(int Id, string Name, string Group);

sealed class AotRow(string name) : IDataSource
{
    private readonly OrderedDictionary<string, object?> _meta = Arr.Map(("name", name));

    public bool TryGetData(string key, out object? value)
    {
        if (key == "meta")
        {
            value = _meta;
            return true;
        }
        value = null;
        return false;
    }
}

[JsonSerializable(typeof(AotItem))]
[JsonSerializable(typeof(List<AotItem>))]
sealed partial class AotJsonContext : JsonSerializerContext;

using System.Text;
using System.Text.RegularExpressions;
using BenchmarkDotNet.Attributes;
using LaraNet.Core.Support;

namespace LaraNet.FinalRound.Benchmarks;

public sealed record M26Item(int Id, int Group, int Score, string Name);

public class M26CollectionBenchmarks
{
    private M26Item[] _source = null!;
    private Collection<int, M26Item> _col = null!;

    [GlobalSetup]
    public void Setup()
    {
        var rng = new Random(42);
        _source = Enumerable.Range(0, 100)
            .Select(i => new M26Item(i, i % 5, rng.Next(0, 1000), $"name-{i}"))
            .ToArray();
        _col = Collection.Make(_source);
    }

    // 1. Pluck
    [Benchmark]
    public List<string> Linq_Pluck() => _source.Select(static x => x.Name).ToList();

    [Benchmark]
    public Collection<int, string> Collection_Pluck() => _col.Pluck(static x => x.Name);

    // 2. KeyBy
    [Benchmark]
    public Dictionary<string, M26Item> Linq_KeyBy() => _source.ToDictionary(static x => x.Name);

    [Benchmark]
    public Collection<string, M26Item> Collection_KeyBy() => _col.KeyBy(static x => x.Name);

    // 3. GroupBy
    [Benchmark]
    public Dictionary<int, List<M26Item>> Linq_GroupBy()
        => _source.GroupBy(static x => x.Group).ToDictionary(static g => g.Key, static g => g.ToList());

    [Benchmark]
    public Collection<int, Collection<int, M26Item>> Collection_GroupBy() => _col.GroupBy(static x => x.Group);

    // 4. Sum
    [Benchmark]
    public int Linq_Sum() => _source.Sum(static x => x.Id);

    [Benchmark]
    public long Collection_Sum() => _col.Sum(static x => (long)x.Id);

    // 5. Filter -> Map -> Values (Where -> Select -> ToList)
    [Benchmark]
    public List<int> Linq_Filter_Map_List()
        => _source.Where(static x => (x.Id & 1) == 0).Select(static x => x.Id * 2).ToList();

    [Benchmark]
    public Collection<int, int> Collection_Filter_Map_Values()
        => _col.Filter(static x => (x.Id & 1) == 0).Map(static x => x.Id * 2).Values();

    [Benchmark]
    public List<int> LazyCollection_Filter_Map_ToList()
        => Collection.Lazy(_source).Filter(static x => (x.Id & 1) == 0).Map(static x => x.Id * 2).ToList();

    // 6. SortBy -> Take(10)
    [Benchmark]
    public List<M26Item> Linq_SortBy_Take10()
        => _source.OrderBy(static x => x.Score).Take(10).ToList();

    [Benchmark]
    public Collection<int, M26Item> Collection_SortBy_Take10()
        => _col.SortBy(static x => x.Score).Take(10);

    // 7. Chunk(10)
    [Benchmark]
    public List<M26Item[]> Linq_Chunk10() => _source.Chunk(10).ToList();

    [Benchmark]
    public Collection<int, Collection<int, M26Item>> Collection_Chunk10() => _col.Chunk(10);
}

public class M26StrBenchmarks
{
    private const string SlugInput = "Hello, LaraNet 12 World! Fast Framework";
    private const string SlugAlreadyClean = "hello-laranet-12-world";
    private const string SnakeInput = "FooBarBazQuxOrderController";
    private const string CamelInput = "foo_bar_baz_qux_order_controller";
    private const string StudlyInput = "foo_bar-baz qux_order";
    private const string LongText = "LaraNet is a .NET 10 web framework inspired by Laravel with Roslyn source generators, Native AOT support, and raw Kestrel HTTP hosting.";
    private const string UrlSample = "https://api.example.com/v1/posts/42";
    private static readonly string[] Needles = ["GraphQL", "MongoDB", "Kestrel"];
    private static readonly Regex WildcardCompiled = new("^api/.*\\/posts$", RegexOptions.Compiled);

    // 1. Slug (transform)
    [Benchmark]
    public string HandWritten_Slug()
    {
        var sb = new StringBuilder(SlugInput.Length);
        var lastDash = true;
        foreach (var ch in SlugInput)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                lastDash = false;
            }
            else if (!lastDash)
            {
                sb.Append('-');
                lastDash = true;
            }
        }
        if (sb.Length > 0 && sb[^1] == '-') sb.Length--;
        return sb.ToString();
    }

    [Benchmark]
    public string Str_Slug() => Str.Slug(SlugInput);

    // 2. Slug (already clean fast path)
    [Benchmark]
    public string Str_Slug_Unchanged() => Str.Slug(SlugAlreadyClean);

    // 3. Snake
    [Benchmark]
    public string HandWritten_Snake()
    {
        var sb = new StringBuilder(SnakeInput.Length + 8);
        for (var i = 0; i < SnakeInput.Length; i++)
        {
            var c = SnakeInput[i];
            if (char.IsUpper(c))
            {
                if (i > 0) sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    [Benchmark]
    public string Str_Snake() => Str.Snake(SnakeInput);

    // 4. Camel
    [Benchmark]
    public string HandWritten_Camel()
    {
        var sb = new StringBuilder(CamelInput.Length);
        var upperNext = false;
        foreach (var c in CamelInput)
        {
            if (c is '_' or '-' or ' ')
            {
                upperNext = sb.Length > 0;
            }
            else if (upperNext)
            {
                sb.Append(char.ToUpperInvariant(c));
                upperNext = false;
            }
            else
            {
                sb.Append(sb.Length == 0 ? char.ToLowerInvariant(c) : c);
            }
        }
        return sb.ToString();
    }

    [Benchmark]
    public string Str_Camel() => Str.Camel(CamelInput);

    // 5. Studly
    [Benchmark]
    public string HandWritten_Studly()
    {
        var sb = new StringBuilder(StudlyInput.Length);
        var upperNext = true;
        foreach (var c in StudlyInput)
        {
            if (c is '_' or '-' or ' ')
            {
                upperNext = true;
            }
            else if (upperNext)
            {
                sb.Append(char.ToUpperInvariant(c));
                upperNext = false;
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    [Benchmark]
    public string Str_Studly() => Str.Studly(StudlyInput);

    // 6. Limit
    [Benchmark]
    public string HandWritten_Limit()
        => LongText.Length <= 50 ? LongText : string.Concat(LongText.AsSpan(0, 50).TrimEnd(), "...");

    [Benchmark]
    public string Str_Limit() => Str.Limit(LongText, 50);

    // 7. Between
    [Benchmark]
    public string HandWritten_Between()
    {
        var start = UrlSample.IndexOf("https://", StringComparison.Ordinal);
        if (start < 0) return UrlSample;
        start += "https://".Length;
        var end = UrlSample.LastIndexOf("/v1", StringComparison.Ordinal);
        return end < start ? UrlSample[start..] : UrlSample[start..end];
    }

    [Benchmark]
    public string Str_Between() => Str.Between(UrlSample, "https://", "/v1");

    // 8. Contains (any of needles)
    [Benchmark]
    public bool HandWritten_ContainsAny()
    {
        foreach (var n in Needles)
            if (LongText.Contains(n, StringComparison.Ordinal))
                return true;
        return false;
    }

    [Benchmark]
    public bool Str_ContainsAny() => Str.Contains(LongText, Needles);

    // 9. Is (wildcard)
    [Benchmark]
    public bool HandWritten_IsWildcard_Regex() => WildcardCompiled.IsMatch("api/v1/posts");

    [Benchmark]
    public bool Str_IsWildcard() => Str.Is("api/*/posts", "api/v1/posts");
}

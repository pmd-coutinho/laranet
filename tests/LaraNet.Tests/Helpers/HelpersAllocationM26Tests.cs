using LaraNet.Core.Support;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Helpers;

public sealed class HelpersAllocationM26Tests(ITestOutputHelper output)
{
    [Fact]
    public void StrReturnsOriginalReferenceWithZeroAllocationWhenUnchanged()
    {
        var clean = "hello world";
        var upper = "ABC";
        var title = "Abc Def";
        var slug = "abc-def";
        var snake = "abc_def";
        var studly = "AbcDef";
        var ascii = "abc";

        Assert.Same(clean, Str.Trim(clean));
        Assert.Same(clean, Str.Ltrim(clean));
        Assert.Same(clean, Str.Rtrim(clean));
        Assert.Same(clean, Str.Lower(clean));
        Assert.Same(clean, Str.Squish(clean));
        Assert.Same(clean, Str.Replace("missing", "x", clean));
        Assert.Same(clean, Str.ChopStart(clean, "nope"));
        Assert.Same(clean, Str.ChopEnd(clean, "nope"));
        Assert.Same(clean, Str.Start(clean, "hello"));
        Assert.Same(clean, Str.Finish(clean, "world"));
        Assert.Same(upper, Str.Upper(upper));
        Assert.Same(title, Str.Title(title));
        Assert.Same(slug, Str.Slug(slug));
        Assert.Same(snake, Str.Snake(snake));
        Assert.Same(studly, Str.Studly(studly));
        Assert.Same(ascii, Str.Ascii(ascii));
        Assert.Same(ascii, Str.Limit(ascii, 10));

        // Warm up JIT
        for (var i = 0; i < 20; i++)
        {
            _ = Str.Trim(clean);
            _ = Str.Lower(clean);
            _ = Str.Upper(upper);
            _ = Str.Title(title);
            _ = Str.Slug(slug);
            _ = Str.Snake(snake);
            _ = Str.Studly(studly);
            _ = Str.Ascii(ascii);
            _ = Str.Limit(ascii, 10);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            _ = Str.Trim(clean);
            _ = Str.Lower(clean);
            _ = Str.Upper(upper);
            _ = Str.Title(title);
            _ = Str.Slug(slug);
            _ = Str.Snake(snake);
            _ = Str.Studly(studly);
            _ = Str.Ascii(ascii);
            _ = Str.Limit(ascii, 10);
        }
        var delta = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"Str unchanged 900 calls allocated: {delta} B");
        Assert.Equal(0, delta);
    }

    [Fact]
    public void CollectionChainsStayWithinAllocationBudgetAgainstLinq()
    {
        var source = Enumerable.Range(0, 100)
            .Select(i => new Item(i, i % 5, $"name-{i}"))
            .ToArray();
        var col = Collection.Make(source);

        static long Measure(Func<object> fn)
        {
            for (var i = 0; i < 50; i++)
                _ = fn();
            var start = GC.GetAllocatedBytesForCurrentThread();
            _ = fn();
            return GC.GetAllocatedBytesForCurrentThread() - start;
        }

        var pluckLinq = Measure(() => source.Select(x => x.Name).ToList());
        var pluckCol = Measure(() => col.Pluck(x => x.Name));
        output.WriteLine($"Pluck: LINQ={pluckLinq} B, Collection={pluckCol} B, extra={pluckCol - pluckLinq} B");
        Assert.True(pluckCol - pluckLinq <= 512, $"Pluck extra {pluckCol - pluckLinq} B exceeded 512 B");

        var keyByLinq = Measure(() => source.ToDictionary(x => x.Name));
        var keyByCol = Measure(() => col.KeyBy(x => x.Name));
        output.WriteLine($"KeyBy: LINQ={keyByLinq} B, Collection={keyByCol} B, extra={keyByCol - keyByLinq} B");
        Assert.True(keyByCol - keyByLinq <= 512, $"KeyBy extra {keyByCol - keyByLinq} B exceeded 512 B");

        var groupByLinq = Measure(() => source.GroupBy(x => x.Group).ToDictionary(g => g.Key, g => g.ToList()));
        var groupByCol = Measure(() => col.GroupBy(x => x.Group));
        output.WriteLine($"GroupBy: LINQ={groupByLinq} B, Collection={groupByCol} B, extra={groupByCol - groupByLinq} B");
        Assert.True(groupByCol - groupByLinq <= 512, $"GroupBy extra {groupByCol - groupByLinq} B exceeded 512 B");

        var sumLinq = Measure(() => (object)source.Sum(x => x.Id));
        var sumCol = Measure(() => (object)col.Sum(x => x.Id));
        output.WriteLine($"Sum: LINQ={sumLinq} B, Collection={sumCol} B, extra={sumCol - sumLinq} B");
        Assert.True(sumCol - sumLinq <= 512, $"Sum extra {sumCol - sumLinq} B exceeded 512 B");

        // Eager Collection materializes Map (100 ints), Filter (50 ints + 50 preserved keys), and Values (50 ints)
        // per Laravel's eager key-preserving semantics; documented in docs/decisions/2026-12-19-m26-helpers.md and
        // docs/parity/collections.md (use plain LINQ when key preservation is not needed).
        var mfvLinq = Measure(() => source.Select(x => x.Id * 2).Where(x => x % 4 == 0).ToList());
        var mfvEager = Measure(() => col.Map(x => x.Id * 2).Filter(x => x % 4 == 0).Values());
        output.WriteLine($"Map->Filter->Values: LINQ={mfvLinq} B, EagerCollection={mfvEager} B (extra={mfvEager - mfvLinq} B)");
        Assert.True(mfvEager - mfvLinq <= 2048, $"Eager Collection Map->Filter->Values extra {mfvEager - mfvLinq} B exceeded documented bound");
    }

    private sealed record Item(int Id, int Group, string Name);
}

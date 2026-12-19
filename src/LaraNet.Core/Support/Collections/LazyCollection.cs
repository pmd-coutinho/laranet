using System.Collections;
using System.Numerics;

namespace LaraNet.Core.Support;

/// <summary>
/// Laravel's <c>LazyCollection</c>: the same methods as <see cref="Collection{TKey, TValue}"/>, evaluated one item at a
/// time over a source that may be unbounded (a generator, a cursor, a file). Nothing runs until the collection is
/// enumerated or a terminal method (<c>First</c>, <c>ToList</c>, <c>Sum</c>…) is called, and <c>Take</c>, <c>First</c> and
/// friends stop pulling as soon as they have enough. The source is a function, so a second pass re-runs it (<see cref="Remember"/>
/// caches). Methods that must see every item (<c>SortBy</c>, <c>GroupBy</c>, <c>Reverse</c>…) collect first, as Laravel's do.
/// </summary>
public sealed class LazyCollection<TKey, TValue> : IEnumerable<TValue> where TKey : notnull
{
    private readonly Func<IEnumerable<KeyValuePair<TKey, TValue>>> _source;

    /// <summary>A lazy collection over a function that produces the pairs for each pass.</summary>
    public LazyCollection(Func<IEnumerable<KeyValuePair<TKey, TValue>>> source) => _source = source;

    internal static LazyCollection<int, TValue> FromValues(Func<IEnumerable<TValue>> values)
        => new(() => values().Select((v, i) => new KeyValuePair<int, TValue>(i, v)));

    private IEnumerable<KeyValuePair<TKey, TValue>> Pairs() => _source();

    /// <summary>The key and value of each item, evaluated as it is enumerated.</summary>
    public IEnumerable<KeyValuePair<TKey, TValue>> Entries => Pairs();

    /// <inheritdoc/>
    public IEnumerator<TValue> GetEnumerator()
    {
        foreach (var (_, value) in Pairs())
            yield return value;
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // ------------------------------------------------------------------------------------------ eager bridge

    /// <summary><c>collect()</c> / <c>eager()</c>: runs the source to the end.</summary>
    public Collection<TKey, TValue> Collect() => Collection.Make(Pairs());

    /// <summary><c>all()</c>.</summary>
    public List<KeyValuePair<TKey, TValue>> All() => [.. Pairs()];

    /// <summary><c>toArray</c> of the values.</summary>
    public List<TValue> ToList() => [.. this];

    /// <summary><c>remember()</c>: caches what has been read so another pass (even a concurrent enumerator in the same thread) does not run the source again.</summary>
    public LazyCollection<TKey, TValue> Remember()
    {
        var cache = new List<KeyValuePair<TKey, TValue>>();
        IEnumerator<KeyValuePair<TKey, TValue>>? source = null;
        var done = false;
        return new LazyCollection<TKey, TValue>(() => Iterate());

        IEnumerable<KeyValuePair<TKey, TValue>> Iterate()
        {
            for (var i = 0; ; i++)
            {
                if (i >= cache.Count)
                {
                    if (done)
                        yield break;
                    source ??= Pairs().GetEnumerator();
                    if (!source.MoveNext())
                    {
                        done = true;
                        source.Dispose();
                        yield break;
                    }
                    cache.Add(source.Current);
                }
                yield return cache[i];
            }
        }
    }

    private LazyCollection<TK, TV> Next<TK, TV>(Func<IEnumerable<KeyValuePair<TKey, TValue>>, IEnumerable<KeyValuePair<TK, TV>>> step) where TK : notnull
        => new(() => step(Pairs()));

    private TResult Eager<TResult>(Func<Collection<TKey, TValue>, TResult> operation) => operation(Collect());

    // ------------------------------------------------------------------------------------------ deferred

    /// <summary><c>map($callback)</c>.</summary>
    public LazyCollection<TKey, TResult> Map<TResult>(Func<TValue, TResult> callback)
        => Next(pairs => pairs.Select(p => new KeyValuePair<TKey, TResult>(p.Key, callback(p.Value))));

    /// <summary><c>map($callback)</c> with the key.</summary>
    public LazyCollection<TKey, TResult> Map<TResult>(Func<TValue, TKey, TResult> callback)
        => Next(pairs => pairs.Select(p => new KeyValuePair<TKey, TResult>(p.Key, callback(p.Value, p.Key))));

    /// <summary><c>mapWithKeys($callback)</c>.</summary>
    public LazyCollection<TNewKey, TResult> MapWithKeys<TNewKey, TResult>(Func<TValue, TKey, KeyValuePair<TNewKey, TResult>> callback) where TNewKey : notnull
        => Next(pairs => pairs.Select(p => callback(p.Value, p.Key)));

    /// <summary><c>flatMap($callback)</c>.</summary>
    public LazyCollection<int, TResult> FlatMap<TResult>(Func<TValue, IEnumerable<TResult>> callback)
        => new(() => Pairs().SelectMany(p => callback(p.Value)).Select((v, i) => new KeyValuePair<int, TResult>(i, v)));

    /// <summary><c>filter($callback)</c>.</summary>
    public LazyCollection<TKey, TValue> Filter(Func<TValue, bool> callback) => Next(pairs => pairs.Where(p => callback(p.Value)));

    /// <summary><c>filter($callback)</c> with the key.</summary>
    public LazyCollection<TKey, TValue> Filter(Func<TValue, TKey, bool> callback) => Next(pairs => pairs.Where(p => callback(p.Value, p.Key)));

    /// <summary><c>reject($callback)</c>.</summary>
    public LazyCollection<TKey, TValue> Reject(Func<TValue, bool> callback) => Filter(v => !callback(v));

    /// <summary><c>where($key, $operator, $value)</c>.</summary>
    public LazyCollection<TKey, TValue> Where<TField>(Func<TValue, TField> selector, string @operator, TField value)
    {
        var test = Collection<TKey, TValue>.Operator<TField>(@operator);
        return Filter(item => test(selector(item), value));
    }

    /// <summary><c>whereNotNull</c>.</summary>
    public LazyCollection<TKey, TValue> WhereNotNull<TField>(Func<TValue, TField?> selector) => Filter(item => selector(item) is not null);

    /// <summary><c>take($limit)</c>: stops reading the source after that many items (a negative limit needs the whole source).</summary>
    public LazyCollection<TKey, TValue> Take(int limit)
        => limit < 0 ? new(() => Collect().Take(limit).Entries) : Next(pairs => TakeIterator(pairs, limit));

    private static IEnumerable<KeyValuePair<TKey, TValue>> TakeIterator(IEnumerable<KeyValuePair<TKey, TValue>> pairs, int limit)
    {
        if (limit == 0)
            yield break;
        var taken = 0;
        foreach (var pair in pairs)
        {
            yield return pair;
            if (++taken >= limit)
                yield break;
        }
    }

    /// <summary><c>skip($count)</c>.</summary>
    public LazyCollection<TKey, TValue> Skip(int count) => Next(pairs => pairs.Skip(count));

    /// <summary><c>takeWhile($callback)</c>.</summary>
    public LazyCollection<TKey, TValue> TakeWhile(Func<TValue, bool> callback) => Next(pairs => pairs.TakeWhile(p => callback(p.Value)));

    /// <summary><c>takeUntil($callback)</c>.</summary>
    public LazyCollection<TKey, TValue> TakeUntil(Func<TValue, bool> callback) => TakeWhile(v => !callback(v));

    /// <summary><c>skipWhile($callback)</c>.</summary>
    public LazyCollection<TKey, TValue> SkipWhile(Func<TValue, bool> callback) => Next(pairs => pairs.SkipWhile(p => callback(p.Value)));

    /// <summary><c>skipUntil($callback)</c>.</summary>
    public LazyCollection<TKey, TValue> SkipUntil(Func<TValue, bool> callback) => SkipWhile(v => !callback(v));

    /// <summary><c>slice($offset, $length)</c> (a negative offset needs the whole source).</summary>
    public LazyCollection<TKey, TValue> Slice(int offset, int? length = null)
    {
        if (offset < 0 || length < 0)
            return new(() => Collect().Slice(offset, length).Entries);
        var skipped = Skip(offset);
        return length is null ? skipped : skipped.Take(length.Value);
    }

    /// <summary><c>values()</c>.</summary>
    public LazyCollection<int, TValue> Values() => new(() => this.Select((v, i) => new KeyValuePair<int, TValue>(i, v)));

    /// <summary><c>keys()</c>.</summary>
    public LazyCollection<int, TKey> Keys() => new(() => Pairs().Select((p, i) => new KeyValuePair<int, TKey>(i, p.Key)));

    /// <summary><c>pluck($value)</c>.</summary>
    public LazyCollection<int, TResult> Pluck<TResult>(Func<TValue, TResult> selector) => Map(selector).Values();

    /// <summary><c>unique($callback)</c>.</summary>
    public LazyCollection<TKey, TValue> Unique<TField>(Func<TValue, TField> selector) where TField : notnull
        => Next(pairs => UniqueIterator(pairs, selector));

    private static IEnumerable<KeyValuePair<TKey, TValue>> UniqueIterator<TField>(IEnumerable<KeyValuePair<TKey, TValue>> pairs, Func<TValue, TField> selector) where TField : notnull
    {
        var seen = new HashSet<TField>();
        foreach (var pair in pairs)
        {
            if (seen.Add(selector(pair.Value)))
                yield return pair;
        }
    }

    /// <summary><c>chunk($size)</c>: each chunk is a <see cref="Collection{TKey, TValue}"/> with its items' keys; chunks are produced as the source is read.</summary>
    public LazyCollection<int, Collection<TKey, TValue>> Chunk(int size)
    {
        if (size <= 0)
            return new(() => []);
        return new(() => ChunkIterator(size));
    }

    private IEnumerable<KeyValuePair<int, Collection<TKey, TValue>>> ChunkIterator(int size)
    {
        var index = 0;
        var builder = new Collection<TKey, TValue>.Builder();
        foreach (var (key, value) in Pairs())
        {
            builder.Put(key, value);
            if (builder.Count >= size)
            {
                yield return new(index++, builder.Build());
                builder = new Collection<TKey, TValue>.Builder();
            }
        }
        if (builder.Count > 0)
            yield return new(index, builder.Build());
    }

    /// <summary><c>sliding($size, $step)</c>.</summary>
    public LazyCollection<int, Collection<TKey, TValue>> Sliding(int size = 2, int step = 1)
        => new(() => Collect().Sliding(size, step).Entries);

    /// <summary><c>concat($items)</c>.</summary>
    public LazyCollection<int, TValue> Concat(IEnumerable<TValue> items) => new(() => this.Concat(items).Select((v, i) => new KeyValuePair<int, TValue>(i, v)));

    /// <summary><c>zip($items)</c>.</summary>
    public LazyCollection<int, (TValue Left, TOther Right)> Zip<TOther>(IEnumerable<TOther> other)
        => new(() => this.Zip(other).Select((p, i) => new KeyValuePair<int, (TValue, TOther)>(i, p)));

    /// <summary><c>nth($step, $offset)</c>.</summary>
    public LazyCollection<int, TValue> Nth(int step, int offset = 0)
        => new(() => this.Where((_, i) => i % step == offset).Select((v, i) => new KeyValuePair<int, TValue>(i, v)));

    /// <summary><c>tapEach($callback)</c>: runs the callback for each item as it passes through.</summary>
    public LazyCollection<TKey, TValue> TapEach(Action<TValue> callback)
        => Next(pairs => pairs.Select(p =>
        {
            callback(p.Value);
            return p;
        }));

    /// <summary><c>pipe($callback)</c>.</summary>
    public TResult Pipe<TResult>(Func<LazyCollection<TKey, TValue>, TResult> callback) => callback(this);

    /// <summary><c>tap($callback)</c>.</summary>
    public LazyCollection<TKey, TValue> Tap(Action<LazyCollection<TKey, TValue>> callback)
    {
        callback(this);
        return this;
    }

    /// <summary><c>when($condition, $callback, $default)</c>.</summary>
    public LazyCollection<TKey, TValue> When(bool condition, Func<LazyCollection<TKey, TValue>, LazyCollection<TKey, TValue>> callback, Func<LazyCollection<TKey, TValue>, LazyCollection<TKey, TValue>>? @default = null)
        => condition ? callback(this) : @default?.Invoke(this) ?? this;

    /// <summary><c>unless</c>.</summary>
    public LazyCollection<TKey, TValue> Unless(bool condition, Func<LazyCollection<TKey, TValue>, LazyCollection<TKey, TValue>> callback, Func<LazyCollection<TKey, TValue>, LazyCollection<TKey, TValue>>? @default = null)
        => When(!condition, callback, @default);

    /// <summary><c>takeUntilTimeout($timeout)</c>: stops when the time is up.</summary>
    public LazyCollection<TKey, TValue> TakeUntilTimeout(DateTimeOffset until, TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        return Next(pairs => pairs.TakeWhile(_ => time.GetUtcNow() < until));
    }

    /// <summary><c>throttle($seconds)</c>: waits between items (through <see cref="Sleep"/>, so a fake can skip the wait).</summary>
    public LazyCollection<TKey, TValue> Throttle(TimeSpan delay)
        => Next(pairs => pairs.Select(p =>
        {
            Sleep.For(delay);
            return p;
        }));

    // ------------------------------------------------------------------------------------------ terminal

    /// <summary>The number of items (reads the whole source).</summary>
    public int Count() => Pairs().Count();

    /// <summary><c>first()</c>: stops at the first item.</summary>
    public TValue? First()
    {
        foreach (var (_, value) in Pairs())
            return value;
        return default;
    }

    /// <summary><c>first($callback, $default)</c>: stops at the first match.</summary>
    public TValue? First(Func<TValue, bool> callback, TValue? @default = default)
    {
        foreach (var (_, value) in Pairs())
        {
            if (callback(value))
                return value;
        }
        return @default;
    }

    /// <summary><c>firstOrFail()</c>.</summary>
    public TValue FirstOrFail()
    {
        foreach (var (_, value) in Pairs())
            return value;
        throw new ItemNotFoundException();
    }

    /// <summary><c>firstOrFail($callback)</c>.</summary>
    public TValue FirstOrFail(Func<TValue, bool> callback)
    {
        foreach (var (_, value) in Pairs())
        {
            if (callback(value))
                return value;
        }
        throw new ItemNotFoundException();
    }

    /// <summary><c>last()</c>.</summary>
    public TValue? Last()
    {
        TValue? last = default;
        foreach (var (_, value) in Pairs())
            last = value;
        return last;
    }

    /// <summary><c>sole()</c>: reads at most two items.</summary>
    public TValue Sole(Func<TValue, bool>? callback = null)
    {
        var found = 0;
        TValue? item = default;
        foreach (var (_, value) in Pairs())
        {
            if (callback is not null && !callback(value))
                continue;
            if (++found > 1)
                throw new MultipleItemsFoundException(found);
            item = value;
        }
        return found == 0 ? throw new ItemNotFoundException() : item!;
    }

    /// <summary><c>isEmpty()</c>: reads at most one item.</summary>
    public bool IsEmpty() => !Pairs().Any();

    /// <summary><c>isNotEmpty()</c>.</summary>
    public bool IsNotEmpty() => Pairs().Any();

    /// <summary><c>contains($callback)</c>.</summary>
    public bool Contains(Func<TValue, bool> callback) => this.Any(callback);

    /// <summary><c>every($callback)</c>.</summary>
    public bool Every(Func<TValue, bool> callback) => this.All(callback);

    /// <summary><c>each($callback)</c>: stops when the callback returns false.</summary>
    public LazyCollection<TKey, TValue> Each(Func<TValue, TKey, bool> callback)
    {
        foreach (var (key, value) in Pairs())
        {
            if (!callback(value, key))
                break;
        }
        return this;
    }

    /// <summary><c>each($callback)</c>.</summary>
    public LazyCollection<TKey, TValue> Each(Action<TValue> callback)
    {
        foreach (var (_, value) in Pairs())
            callback(value);
        return this;
    }

    /// <summary><c>reduce($callback, $initial)</c>.</summary>
    public TResult Reduce<TResult>(Func<TResult, TValue, TResult> callback, TResult initial)
    {
        var carry = initial;
        foreach (var (_, value) in Pairs())
            carry = callback(carry, value);
        return carry;
    }

    /// <summary><c>sum($callback)</c>.</summary>
    public TNumber Sum<TNumber>(Func<TValue, TNumber> selector) where TNumber : INumber<TNumber>
    {
        var sum = TNumber.Zero;
        foreach (var (_, value) in Pairs())
            sum += selector(value);
        return sum;
    }

    /// <summary><c>implode($glue)</c>.</summary>
    public string Implode(string glue = "") => Collect().Implode(glue);

    // ------------------------------------------------------------------------------------------ methods that need everything

    /// <summary><c>sortBy</c> (collects first).</summary>
    public LazyCollection<TKey, TValue> SortBy<TField>(Func<TValue, TField> selector, bool descending = false) => new(() => Collect().SortBy(selector, descending).Entries);

    /// <summary><c>sort</c>.</summary>
    public LazyCollection<TKey, TValue> Sort() => new(() => Collect().Sort().Entries);

    /// <summary><c>sortKeys</c>.</summary>
    public LazyCollection<TKey, TValue> SortKeys(bool descending = false) => new(() => Collect().SortKeys(descending).Entries);

    /// <summary><c>reverse</c>.</summary>
    public LazyCollection<TKey, TValue> Reverse() => new(() => Collect().Reverse().Entries);

    /// <summary><c>shuffle</c>.</summary>
    public LazyCollection<TKey, TValue> Shuffle() => new(() => Collect().Shuffle().Entries);

    /// <summary><c>groupBy</c>.</summary>
    public LazyCollection<TGroup, Collection<TKey, TValue>> GroupBy<TGroup>(Func<TValue, TGroup> selector) where TGroup : notnull
        => new(() => Collect().GroupBy(selector).Entries);

    /// <summary><c>keyBy</c>.</summary>
    public LazyCollection<TNewKey, TValue> KeyBy<TNewKey>(Func<TValue, TNewKey> selector) where TNewKey : notnull
        => new(() => Collect().KeyBy(selector).Entries);

    /// <summary><c>countBy</c>.</summary>
    public LazyCollection<TGroup, int> CountBy<TGroup>(Func<TValue, TGroup> selector) where TGroup : notnull
        => new(() => Collect().CountBy(selector).Entries);

    /// <summary><c>partition</c>.</summary>
    public (Collection<TKey, TValue> Passed, Collection<TKey, TValue> Failed) Partition(Func<TValue, bool> callback) => Eager(c => c.Partition(callback));

    /// <summary>
    /// <c>withHeartbeat($interval, $callback)</c>: invokes <paramref name="callback"/> whenever at least
    /// <paramref name="interval"/> has elapsed between yielded items.
    /// </summary>
    public LazyCollection<TKey, TValue> WithHeartbeat(TimeSpan interval, Action callback, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var provider = clock ?? TimeProvider.System;
        return Next(pairs => Iterate(pairs, interval, callback, provider));

        static IEnumerable<KeyValuePair<TKey, TValue>> Iterate(
            IEnumerable<KeyValuePair<TKey, TValue>> pairs,
            TimeSpan interval,
            Action callback,
            TimeProvider provider)
        {
            var last = provider.GetTimestamp();
            foreach (var pair in pairs)
            {
                if (provider.GetElapsedTime(last) >= interval)
                {
                    callback();
                    last = provider.GetTimestamp();
                }
                yield return pair;
            }
        }
    }
}

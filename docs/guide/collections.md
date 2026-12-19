# Arrays and collections

LaraNet provides `Arr`, `Collection<TKey, TValue>` and `LazyCollection<TKey, TValue>` in `LaraNet.Core.Support` for code ported from Laravel that relies on PHP-style key preservation and dot notation. See the [collections parity table](../parity/collections.md) and [helpers parity table](../parity/helpers.md).

## When to prefer LINQ

If you do **not** need PHP key preservation, plain .NET LINQ (`Where`, `Select`, `OrderBy`, `GroupBy`, `Take`, `Skip`, `First`, `Single`, `Sum`) is idiomatic C#, composes lazily without wrapper objects, and allocates less. Use `Collection<TKey, TValue>` when key preservation through `Filter`, `Reject`, `Map`, `Chunk`, `Partition`, `Slice`, `Sort` or `Unique` matters, or when porting Laravel code directly.

## Key preservation model

PHP arrays are ordered maps. LaraNet models them with `Collection<TKey, TValue>` (`where TKey : notnull`), backed by an ordered sequence of `KeyValuePair<TKey, TValue>`. Operations keep keys by default; call `.Values()` to reindex to `0..n-1` (`Collection<int, TValue>`).

```csharp
using LaraNet.Core.Support;

var kept = Collection.Make([
        KeyValuePair.Create(10, "a"),
        KeyValuePair.Create(20, "b"),
        KeyValuePair.Create(30, "c"),
    ])
    .Filter((_, key) => key != 20); // keys: [10, 30]

var reindexed = kept.Values(); // keys: [0, 1]
```

## No reflection: typed selectors and `IDataSource`

C# cannot read arbitrary object properties by string name without reflection, and cannot express Laravel's dynamic higher-order proxies (`$users->each->markAsVip()`). Instead:

- `Collection` methods (`Map`, `Pluck`, `KeyBy`, `GroupBy`, `SortBy`, `Each`, `Sum`) take typed delegates (`Func<TValue, TOut>`, `SortCriterion<TValue>.By(...)`).
- `Arr.Get`/`Set`/`Has`/`Forget`/`Dot`/`Undot` operate on string-keyed dictionaries (`OrderedDictionary<string, object?>` via `Arr.Map(...)`), lists (numeric segments), and types opting into `IDataSource`.
- Dot paths are bounded to `MaxDepth = 256` segments so attacker-shaped input cannot trigger unbounded recursion or allocation.

## `LazyCollection`

`LazyCollection<TKey, TValue>` evaluates one item at a time. Infinite sequences work with `Take`, `TakeWhile` and `Filter`. Call `.Collect()` to materialize into a `Collection<TKey, TValue>`.

## Integration with API resources and pagination

Extension methods in `CollectionInteropExtensions` connect collections to M21 and M23:

- `.ToResourceCollection(item => new PostResource(item))`
- `.Paginate(perPage, page, options)` / `.SimplePaginate(perPage, page, options)`
- `paginator.ToCollection()`

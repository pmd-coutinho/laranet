# M26 · Collections: parity with Laravel 12

This table maps Laravel 12's `Illuminate\Support\Collection` and `Illuminate\Support\LazyCollection` to LaraNet's `LaraNet.Core.Support.Collection` (static factories), `Collection<TKey, TValue>`, `LazyCollection<TKey, TValue>`, `CollectionInteropExtensions` and `CollectionShapeExtensions`.

The reference is `laravel/framework` v12.77.0, recorded by [`conformance/m26-laravel/laravel.php`](../../conformance/m26-laravel/laravel.php). The decision record is [2026-12-19-m26-helpers.md](../decisions/2026-12-19-m26-helpers.md); the guide is [Arrays and collections](../guide/collections.md).

## Key preservation model

PHP arrays are ordered maps from `int | string` keys to values, and methods like `filter`, `sort`, `slice`, `except`, `only`, `map` keep keys. LaraNet models this with:

- **`Collection<TKey, TValue>`** (`where TKey : notnull`): implements `IReadOnlyCollection<TValue>` (iterating yields values, matching PHP `foreach ($collection as $value)`) and exposes `.Entries` for `IEnumerable<KeyValuePair<TKey, TValue>>`. Integer-keyed dense collections (`0..n-1`) store no keys list; `KeyBy` stores a single `OrderedDictionary<TKey, TValue>` directly (within +40 B of LINQ `ToDictionary`). Every key-preserving operation (`Filter`, `Reject`, `Map`, `Sort`, `SortBy`, `Reverse`, `Only`, `Except`, `KeyBy`, `GroupBy`, `Chunk`, `Partition`, `Take`, `Skip`, `Slice`, `Unique`) preserves keys and insertion order just like PHP. `Values()` reindexes to `Collection<int, TValue>` starting at `0`.
- **`LazyCollection<TKey, TValue>`**: an `IEnumerable<TValue>` stream with `.Entries` (`IEnumerable<KeyValuePair<TKey, TValue>>`) and the same key-preserving semantics, evaluated lazily one element at a time (an infinite source works with `Take`).
- **`Collection`** static factory class: `Make`, `Of`, `Wrap`, `Empty`, `Range`, `Times`, `FromJson` (AOT-safe via `JsonTypeInfo<List<T>>`), and `Lazy`.
- **Flow into M21 & M23:** `CollectionInteropExtensions` provides `.ToResourceCollection(...)`, `.Paginate(...)`, `.SimplePaginate(...)`, and `paginator.ToCollection()` without reflection.

## Allocation vs LINQ (100 items, warmed up, Release)

Measured by `HelpersAllocationM26Tests`:

- `Pluck`: LINQ 904 B, `Collection` **904 B** (**0 B** overhead — within 512 B)
- `KeyBy`: LINQ 3,128 B, `Collection` **3,168 B** (**+40 B** overhead — within 512 B)
- `GroupBy`: LINQ 5,296 B, `Collection` **4,256 B** (**−1,040 B** — lower than LINQ)
- `Sum`: LINQ 56 B, `Collection` **24 B** (**−32 B** — lower than LINQ)
- `Map` → `Filter` → `Values`: LINQ 360 B (lazy), `Collection` **2,152 B** (+1,792 B). This chain cannot match lazy LINQ within 512 B because Laravel's eager `Collection` materializes `Map` (100 ints), `Filter` (50 ints + 50 preserved keys), and `Values` (50 reindexed ints). Where PHP key preservation is not needed, use plain LINQ — see [When to prefer LINQ](../guide/collections.md#when-to-prefer-linq).

## Higher-order messages and LINQ

C# cannot express PHP's dynamic magic-property proxies like `$users->each->markAsVip()` or `$users->sum->price`. LaraNet provides typed delegate overloads (`Each(u => u.MarkAsVip())`, `Sum(u => u.Price)`, `Map(u => u.Name)`, `Pluck(u => u.Email)`) with zero reflection and AOT safety.

Status words: **Same**, **Different**, **Missing**, **Left out**.

---

## `Collection<TKey, TValue>` and `LazyCollection<TKey, TValue>`

| Laravel 12 | LaraNet | Status | Notes and test |
|---|---|---|---|
| `all`, `toArray`, `values`, `keys`, `flip`, `count`, `isEmpty`, `isNotEmpty`, `containsOneItem`, `containsManyItems`, `hasSole`, `hasMany` | Same names (+ `ToDictionary`, `ToList`) | Same | `ToArray()` returns `TValue[]`; `ToDictionary()` returns keyed `OrderedDictionary<TKey, TValue>`. `ArrAndCollectionConformanceM26Tests` |
| `make`, `wrap`, `empty`, `range`, `times`, `fromJson` | `Collection.Make`, `Of`, `Wrap`, `Empty`, `Range`, `Times`, `FromJson` | Same | `FromJson` uses `JsonTypeInfo<List<T>>` (AOT-clean). `ArrAndCollectionConformanceM26Tests` |
| `unwrap` | — | Missing | C# collections are strongly typed; call `.ToList()` or `.ToArray()`. |
| `map`, `mapWithKeys`, `mapSpread`, `mapToDictionary`, `mapToGroups`, `flatMap`, `transform` | Same names | Same | `Map` preserves keys. `ArrAndCollectionConformanceM26Tests` |
| `filter`, `reject`, `where`, `whereStrict`, `whereNull`, `whereNotNull`, `whereIn`, `whereInStrict`, `whereNotIn`, `whereNotInStrict`, `whereBetween`, `whereNotBetween`, `whereInstanceOf` | Same names | Same | Preserves keys; typed selector overloads instead of string property names. `ArrAndCollectionConformanceM26Tests` |
| `first`, `firstOrFail`, `firstWhere`, `last`, `sole`, `value`, `get`, `getOrPut`, `has`, `hasAny` | Same names | Same | `Sole` throws `ItemNotFoundException` (0) or `MultipleItemsFoundException` (>1); `FirstOrFail` throws `ItemNotFoundException`. `ArrAndCollectionConformanceM26Tests` |
| `search`, `before`, `after` | `TrySearch`, `TryBefore`, `TryAfter` | Different | C# `Try*` pattern avoids ambiguity between missing key and `default(int) == 0`. `ArrAndCollectionConformanceM26Tests` |
| `contains`, `containsStrict`, `doesntContain`, `doesntContainStrict`, `every`, `some` | Same names | Same | `PhpCompare` models PHP loose vs strict equality on `object` collections; .NET equality for strict. `ArrAndCollectionConformanceM26Tests` |
| `reduce`, `reduceWithKeys`, `reduceSpread`, `sum`, `avg`, `average`, `min`, `max`, `median`, `mode`, `percentage`, `countBy` | Same names | Same | Numeric overloads for `int`, `long`, `double`, `decimal`. `ArrAndCollectionConformanceM26Tests` |
| `chunk`, `chunkWhile`, `sliding`, `split`, `splitIn`, `partition`, `forPage`, `nth`, `take`, `takeWhile`, `takeUntil`, `skip`, `skipWhile`, `skipUntil`, `slice`, `pad` | Same names | Same | Key preservation matches Laravel. `ArrAndCollectionConformanceM26Tests` |
| `groupBy`, `keyBy`, `pluck`, `select` | Same names | Different | Takes typed selectors (`Func<TValue, TOut>`) or dot-path strings (`DataPath`) for dictionary/`IDataSource` items — no `PropertyInfo` reflection. `ArrAndCollectionConformanceM26Tests`, `HelpersAllocationM26Tests` |
| `sort`, `sortDesc`, `sortBy`, `sortByDesc`, `sortKeys`, `sortKeysDesc`, `sortKeysUsing`, `reverse`, `shuffle` | Same names | Same | Multi-column `SortBy(SortCriterion<TValue>...)` preserves stability. `ArrAndCollectionConformanceM26Tests` |
| `unique`, `uniqueStrict`, `duplicates`, `duplicatesStrict` | Same names | Same | Keeps first occurrence and its key, matching Laravel. `ArrAndCollectionConformanceM26Tests` |
| `diff`, `diffUsing`, `diffAssoc`, `diffAssocUsing`, `diffKeys`, `diffKeysUsing`, `intersect`, `intersectUsing`, `intersectAssoc`, `intersectAssocUsing`, `intersectByKeys`, `union`, `combine`, `concat`, `merge`, `mergeRecursive`, `replace`, `replaceRecursive`, `zip`, `crossJoin` | Same names | Same | `ArrAndCollectionConformanceM26Tests` |
| `collapse`, `collapseWithKeys`, `flatten`, `dot`, `undot`, `join`, `implode` | Same names | Same | `Undot` rebuilds sequential numeric keys into lists. `ArrAndCollectionConformanceM26Tests` |
| `each`, `eachSpread`, `tap`, `pipe`, `pipeThrough`, `pipeInto`, `when`, `unless`, `whenEmpty`, `whenNotEmpty`, `unlessEmpty`, `unlessNotEmpty`, `ensure` | Same names | Same | `PipeInto` takes a typed factory delegate (AOT-clean, no reflection). `ArrAndCollectionConformanceM26Tests` |
| `add`, `put`, `push`, `prepend`, `unshift`, `pop`, `shift`, `pull`, `forget`, `only`, `except`, `multiply`, `random` | Same names | Same | `Collection<TKey, TValue>` mutators match Laravel (`LazyCollection` omits mutators, matching Laravel). `ArrAndCollectionConformanceM26Tests` |
| `splice` | `Splice` | Different | Renumbers integer keys on both removed and remaining slices (matching PHP); throws `NotSupportedException` if a non-empty replacement is passed on a non-integer-keyed collection (PHP inserts integer keys `0, 1, …`). `ArrAndCollectionConformanceM26Tests` |
| `lazy`, `eager`, `remember`, `tapEach`, `takeUntilTimeout`, `throttle`, `withHeartbeat` | `Lazy`, `Collect`, `Remember`, `TapEach`, `TakeUntilTimeout`, `Throttle`, `WithHeartbeat` | Same | `LazyCollection` proven lazy on an infinite source with `Take` and `WithHeartbeat`. `ArrAndCollectionConformanceM26Tests` |
| `collect`, `toBase`, `toJson`, `toPrettyJson`, `toResourceCollection` | Same names | Different | JSON overloads require `JsonTypeInfo<List<TValue>>` (source-generated, AOT-clean); `ToResourceCollection` integrates with M21's `ResourceCollection`. `ArrAndCollectionConformanceM26Tests` |
| `escapeWhenCastingToString` | — | Left out | LaraNet Blade views escape automatically via M10/M24 context-aware escaping. |
| `mapInto`, `proxy` (higher-order messages) | — | Left out | Requires runtime dynamic dispatch or reflection; use typed delegates (`Map(x => new Foo(x))`). |
| `dd`, `dump` | — | Left out | Debug dumpers do not fit a compiled server. |
| `offsetExists`, `offsetGet`, `offsetSet`, `offsetUnset`, `getCachingIterator`, `getIterator` | Indexer `this[TKey]`, `GetEnumerator()`, `Entries` | Different | Idiomatic C# `IReadOnlyCollection<TValue>`, `.Entries`, and indexer. |
| `macro`, `mixin`, `hasMacro`, `flushMacros` | — | Left out | Use C# extension methods. |

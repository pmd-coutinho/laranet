using System.Text.Json;
using LaraNet.Core.Cache.Events;
using LaraNet.Core.Events;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Cache;

/// <summary>Lock settings for <c>FlexibleAsync</c>'s refresh (Laravel's <c>$lock</c> array).</summary>
public sealed record FlexibleLock(int Seconds = 0, string? Owner = null);

/// <summary>
/// The cache API (Laravel's <c>Illuminate\Cache\Repository</c>) over one <see cref="ICacheStore"/>. Values are typed
/// and stored as source-generated JSON; a stored JSON <c>null</c> reads as a miss, as Laravel's null does. Every
/// operation that reaches the store is asynchronous. Fires Laravel's cache events through <see cref="Events"/>.
/// See <c>docs/parity/cache.md</c> for the method-by-method mapping.
/// </summary>
public class CacheRepository
{
    /// <summary>The key holding the time a flexible value was computed: <c>{prefix}{key}</c>.</summary>
    public const string FlexibleCreatedPrefix = "laranet:cache:flexible:created:";

    /// <summary>The lock taken while refreshing a flexible value: <c>{prefix}{key}</c>.</summary>
    public const string FlexibleLockPrefix = "laranet:cache:flexible:lock:";

    public CacheRepository(ICacheStore store, string? name = null, CacheContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        Store = store;
        Name = name;
        Context = context ?? new CacheContext();
        Events = Context.Events;
    }

    public ICacheStore Store { get; }

    /// <summary>The configured store name (Laravel's <c>getName()</c>), or null.</summary>
    public string? Name { get; }

    public CacheContext Context { get; }

    /// <summary>Where cache events go; null fires none.</summary>
    public IEventDispatcher? Events { get; set; }

    /// <summary>Laravel's default cache time in seconds (3600). Passed on to tagged caches.</summary>
    public int? DefaultCacheTime { get; set; } = 3600;

    public bool SupportsTags => Store is ITaggableStore;

    public string Prefix => Store.Prefix;

    protected TimeProvider Time => Context.Time;

    protected CacheSerializer Serializer => Context.Serializer;

    /// <summary>The tags put on every event; empty except on a <see cref="TaggedCache"/>.</summary>
    protected virtual IReadOnlyList<string> EventTags => [];

    /// <summary>The store key for <paramref name="key"/> (Laravel's <c>itemKey</c>); the key itself unless tagged.</summary>
    protected virtual ValueTask<string> ItemKeyAsync(string key, CancellationToken ct) => new(key);

    /// <summary>Distinguishes this repository's flexible refreshes from another's on the same store.</summary>
    protected virtual string RefreshScope => string.Empty;

    protected bool Listening<TEvent>() where TEvent : class => Events?.HasListeners<TEvent>() == true;

    // ---- Reading -------------------------------------------------------------------------------------------

    /// <summary>True when the key holds a non-null value.</summary>
    public async ValueTask<bool> HasAsync(string key, CancellationToken ct = default)
        => await GetPayloadAsync(key, ct).ConfigureAwait(false) is not null;

    public async ValueTask<bool> MissingAsync(string key, CancellationToken ct = default)
        => !await HasAsync(key, ct).ConfigureAwait(false);

    /// <summary>The value, or <c>default</c> on a miss. Use a nullable type (<c>int?</c>) to tell a miss from 0.</summary>
    public async ValueTask<T?> GetAsync<T>(string key, CancellationToken ct = default)
    {
        var payload = await GetPayloadAsync(key, ct).ConfigureAwait(false);
        return payload is null ? default : ReadValue<T>(key, payload);
    }

    public async ValueTask<T> GetAsync<T>(string key, T defaultValue, CancellationToken ct = default)
    {
        var payload = await GetPayloadAsync(key, ct).ConfigureAwait(false);
        return payload is null ? defaultValue : ReadValue<T>(key, payload)!;
    }

    /// <summary>The value, or the factory's result on a miss (the factory does not run on a hit).</summary>
    public async ValueTask<T> GetAsync<T>(string key, Func<T> defaultFactory, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(defaultFactory);
        var payload = await GetPayloadAsync(key, ct).ConfigureAwait(false);
        return payload is null ? defaultFactory() : ReadValue<T>(key, payload)!;
    }

    /// <summary>Every key with its value, or <c>default</c> on a miss (Laravel's <c>many</c>).</summary>
    public async ValueTask<IReadOnlyDictionary<string, T?>> ManyAsync<T>(IEnumerable<string> keys, CancellationToken ct = default)
    {
        string[] list = [.. keys];
        var payloads = await ManyPayloadsAsync(list, ct).ConfigureAwait(false);
        var result = new Dictionary<string, T?>(list.Length, StringComparer.Ordinal);
        for (var i = 0; i < list.Length; i++)
            result[list[i]] = payloads[i] is { } payload ? ReadValue<T>(list[i], payload) : default;
        return result;
    }

    /// <summary>Every key with its value, or its given default on a miss.</summary>
    public async ValueTask<IReadOnlyDictionary<string, T>> ManyAsync<T>(IReadOnlyDictionary<string, T> keysWithDefaults, CancellationToken ct = default)
    {
        string[] list = [.. keysWithDefaults.Keys];
        var payloads = await ManyPayloadsAsync(list, ct).ConfigureAwait(false);
        var result = new Dictionary<string, T>(list.Length, StringComparer.Ordinal);
        for (var i = 0; i < list.Length; i++)
            result[list[i]] = payloads[i] is { } payload ? ReadValue<T>(list[i], payload)! : keysWithDefaults[list[i]];
        return result;
    }

    /// <summary>PSR-16 <c>getMultiple</c>: every key, with <paramref name="defaultValue"/> for misses.</summary>
    public ValueTask<IReadOnlyDictionary<string, T>> GetMultipleAsync<T>(IEnumerable<string> keys, T defaultValue, CancellationToken ct = default)
        => ManyAsync<T>(keys.Distinct(StringComparer.Ordinal).ToDictionary(static k => k, _ => defaultValue, StringComparer.Ordinal), ct);

    /// <summary>Reads the value, then forgets the key.</summary>
    public async ValueTask<T?> PullAsync<T>(string key, CancellationToken ct = default)
    {
        var value = await GetAsync<T>(key, ct).ConfigureAwait(false);
        await ForgetAsync(key, ct).ConfigureAwait(false);
        return value;
    }

    public async ValueTask<T> PullAsync<T>(string key, T defaultValue, CancellationToken ct = default)
    {
        var value = await GetAsync(key, defaultValue, ct).ConfigureAwait(false);
        await ForgetAsync(key, ct).ConfigureAwait(false);
        return value;
    }

    /// <summary>Laravel's <c>string()</c>: the value must be a JSON string.</summary>
    public async ValueTask<string> StringAsync(string key, string? defaultValue = null, CancellationToken ct = default)
    {
        var element = await ReadElementAsync(key, ct).ConfigureAwait(false);
        if (element is null)
            return defaultValue ?? throw TypeMismatch(key, "a string", "null");
        return element.Value.ValueKind == JsonValueKind.String ? element.Value.GetString()! : throw TypeMismatch(key, "a string", element.Value.ValueKind);
    }

    /// <summary>Laravel's <c>integer()</c>: a JSON integer, or a string holding one.</summary>
    public async ValueTask<long> IntegerAsync(string key, long? defaultValue = null, CancellationToken ct = default)
    {
        var element = await ReadElementAsync(key, ct).ConfigureAwait(false);
        if (element is null)
            return defaultValue ?? throw TypeMismatch(key, "an integer", "null");
        var value = element.Value;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        throw TypeMismatch(key, "an integer", value.ValueKind);
    }

    /// <summary>Laravel's <c>float()</c>: a JSON number, or a string holding one.</summary>
    public async ValueTask<double> FloatAsync(string key, double? defaultValue = null, CancellationToken ct = default)
    {
        var element = await ReadElementAsync(key, ct).ConfigureAwait(false);
        if (element is null)
            return defaultValue ?? throw TypeMismatch(key, "a float", "null");
        var value = element.Value;
        if (value.ValueKind == JsonValueKind.Number)
            return value.GetDouble();
        if (value.ValueKind == JsonValueKind.String &&
            double.TryParse(value.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        throw TypeMismatch(key, "a float", value.ValueKind);
    }

    /// <summary>Laravel's <c>boolean()</c>: the value must be JSON <c>true</c> or <c>false</c>.</summary>
    public async ValueTask<bool> BooleanAsync(string key, bool? defaultValue = null, CancellationToken ct = default)
    {
        var element = await ReadElementAsync(key, ct).ConfigureAwait(false);
        if (element is null)
            return defaultValue ?? throw TypeMismatch(key, "a boolean", "null");
        return element.Value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            var kind => throw TypeMismatch(key, "a boolean", kind)
        };
    }

    // ---- Writing -------------------------------------------------------------------------------------------

    /// <summary>Stores the value for <paramref name="ttl"/>; null stores it forever, 0 or less forgets the key.</summary>
    public ValueTask<bool> PutAsync<T>(string key, T value, Ttl? ttl = null, CancellationToken ct = default)
        => PutPayloadAsync(key, Serializer.Serialize(value), ttl, ct);

    /// <summary>PSR-16 alias of <see cref="PutAsync{T}"/>.</summary>
    public ValueTask<bool> SetAsync<T>(string key, T value, Ttl? ttl = null, CancellationToken ct = default) => PutAsync(key, value, ttl, ct);

    public ValueTask<bool> PutManyAsync<T>(IEnumerable<KeyValuePair<string, T>> values, Ttl? ttl = null, CancellationToken ct = default)
        => PutManyPayloadsAsync([.. values.Select(pair => new KeyValuePair<string, byte[]>(pair.Key, Serializer.Serialize(pair.Value)))], ttl, ct);

    /// <summary>PSR-16 alias of <see cref="PutManyAsync{T}"/>.</summary>
    public ValueTask<bool> SetMultipleAsync<T>(IEnumerable<KeyValuePair<string, T>> values, Ttl? ttl = null, CancellationToken ct = default)
        => PutManyAsync(values, ttl, ct);

    /// <summary>Stores the value only when the key is missing. True when it was stored.</summary>
    public ValueTask<bool> AddAsync<T>(string key, T value, Ttl? ttl = null, CancellationToken ct = default)
        => AddPayloadAsync(key, Serializer.Serialize(value), ttl, ct);

    public ValueTask<bool> ForeverAsync<T>(string key, T value, CancellationToken ct = default)
        => ForeverPayloadAsync(key, Serializer.Serialize(value), ct);

    /// <summary>The new value, or null where Laravel returns <c>false</c>. Fires no events, as in Laravel.</summary>
    public virtual async ValueTask<long?> IncrementAsync(string key, long value = 1, CancellationToken ct = default)
    {
        try
        {
            return await Store.IncrementAsync(await ItemKeyAsync(key, ct).ConfigureAwait(false), value, ct).ConfigureAwait(false);
        }
        finally
        {
            Context.MarkWritten(key);
        }
    }

    public virtual async ValueTask<long?> DecrementAsync(string key, long value = 1, CancellationToken ct = default)
    {
        try
        {
            return await Store.DecrementAsync(await ItemKeyAsync(key, ct).ConfigureAwait(false), value, ct).ConfigureAwait(false);
        }
        finally
        {
            Context.MarkWritten(key);
        }
    }

    /// <summary>
    /// Adds <paramref name="amount"/> to a live counter, keeping its expiry, or does nothing and returns null when the
    /// key is missing or expired. Atomic on stores that implement <see cref="ICounterStore"/>; elsewhere a read, then
    /// an increment.
    /// </summary>
    public async ValueTask<long?> IncrementIfLiveAsync(string key, long amount, CancellationToken ct = default)
    {
        if (Store is ICounterStore counter)
        {
            try
            {
                return await counter.IncrementIfLiveAsync(await ItemKeyAsync(key, ct).ConfigureAwait(false), amount, ct).ConfigureAwait(false);
            }
            finally
            {
                Context.MarkWritten(key);
            }
        }
        return await HasAsync(key, ct).ConfigureAwait(false) ? await IncrementAsync(key, amount, ct).ConfigureAwait(false) : null;
    }

    /// <summary>
    /// Adds <paramref name="amount"/> to a live counter, keeping its expiry, or starts it at <paramref name="amount"/>
    /// expiring after <paramref name="ttl"/>. Atomic on stores that implement <see cref="ICounterStore"/> (array, file,
    /// database, redis); elsewhere it is Laravel's rate-limiter sequence (add 0, increment, repair), which is not.
    /// </summary>
    public async ValueTask<long> IncrementOrCreateAsync(string key, long amount, Ttl ttl, CancellationToken ct = default)
    {
        var seconds = Math.Max(1, ttl.ToSeconds(Time));
        if (Store is ICounterStore counter)
        {
            try
            {
                return await counter.IncrementOrCreateAsync(await ItemKeyAsync(key, ct).ConfigureAwait(false), amount, seconds, ct).ConfigureAwait(false);
            }
            finally
            {
                Context.MarkWritten(key);
            }
        }
        var added = await AddAsync(key, 0L, seconds, ct).ConfigureAwait(false);
        var hits = await IncrementAsync(key, amount, ct).ConfigureAwait(false) ?? 0;
        if (!added && hits == amount)
            await PutAsync(key, amount, seconds, ct).ConfigureAwait(false);
        return hits;
    }

    // ---- Remember ------------------------------------------------------------------------------------------
    // A hit allocates nothing: the TTL and callback wrappers are built only on a miss. A miss runs the callback once
    // per key per process however many callers miss together (single-flight); see SingleFlightAsync.

    /// <summary>The cached value, or the callback's result, stored for <paramref name="ttl"/>.</summary>
    public async ValueTask<T> RememberAsync<T>(string key, Ttl? ttl, Func<CancellationToken, ValueTask<T>> callback, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var epoch = Context.FlightEpoch(key);
        var payload = await GetPayloadAsync(key, ct).ConfigureAwait(false);
        return payload is not null
            ? ReadValue<T>(key, payload)!
            : await RememberMissAsync(key, epoch, ttl, null, callback, null, ct).ConfigureAwait(false);
    }

    public async ValueTask<T> RememberAsync<T>(string key, Ttl? ttl, Func<T> callback, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var epoch = Context.FlightEpoch(key);
        var payload = await GetPayloadAsync(key, ct).ConfigureAwait(false);
        return payload is not null
            ? ReadValue<T>(key, payload)!
            : await RememberMissAsync(key, epoch, ttl, null, null, callback, ct).ConfigureAwait(false);
    }

    /// <summary><see cref="RememberAsync{T}(string, Ttl?, Func{CancellationToken, ValueTask{T}}, CancellationToken)"/> with a TTL computed from the value.</summary>
    public async ValueTask<T> RememberAsync<T>(string key, Func<T, Ttl?> ttl, Func<CancellationToken, ValueTask<T>> callback, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ttl);
        ArgumentNullException.ThrowIfNull(callback);
        var epoch = Context.FlightEpoch(key);
        var payload = await GetPayloadAsync(key, ct).ConfigureAwait(false);
        return payload is not null
            ? ReadValue<T>(key, payload)!
            : await RememberMissAsync(key, epoch, null, ttl, callback, null, ct).ConfigureAwait(false);
    }

    public ValueTask<T> RememberForeverAsync<T>(string key, Func<CancellationToken, ValueTask<T>> callback, CancellationToken ct = default)
        => RememberAsync(key, (Ttl?)null, callback, ct);

    public ValueTask<T> RememberForeverAsync<T>(string key, Func<T> callback, CancellationToken ct = default)
        => RememberAsync(key, (Ttl?)null, callback, ct);

    /// <summary>Alias of <see cref="RememberForeverAsync{T}(string, Func{CancellationToken, ValueTask{T}}, CancellationToken)"/>.</summary>
    public ValueTask<T> SearAsync<T>(string key, Func<CancellationToken, ValueTask<T>> callback, CancellationToken ct = default)
        => RememberForeverAsync(key, callback, ct);

    private ValueTask<T> RememberMissAsync<T>(
        string key,
        long epoch,
        Ttl? ttl,
        Func<T, Ttl?>? computeTtl,
        Func<CancellationToken, ValueTask<T>>? callback,
        Func<T>? valueFactory,
        CancellationToken ct)
        => SingleFlightAsync(
            flexible: false,
            key,
            epoch,
            async token =>
            {
                var value = callback is not null ? await callback(token).ConfigureAwait(false) : valueFactory!();
                var lifetime = computeTtl is not null ? computeTtl(value) : ttl;
                var serialized = Serializer.Serialize(value);
                if (lifetime is null)
                    await ForeverPayloadAsync(key, serialized, token).ConfigureAwait(false);
                else
                    await PutPayloadAsync(key, serialized, lifetime, token).ConfigureAwait(false);
                return (value, serialized);
            },
            ct);

    /// <summary>
    /// Runs <paramref name="produce"/> for one caller per key in this process; concurrent callers that missed the same
    /// key wait for its result instead of running their own callback. Laravel has no such guard; LaraNet adds it so a
    /// stampede on a missing key runs the callback once per node. A callback exception reaches every waiter and nothing
    /// is cached. When the leader is cancelled, the waiters that were not cancelled themselves try again.
    /// </summary>
    /// <remarks>
    /// A caller can miss, and then a previous leader can store the value and end its flight before this caller looks
    /// for one; it would then lead a second flight and run the callback again. So the leader reads the store again
    /// first (<see cref="RecheckAsync"/>), but only when a write or a flight for a key in the same stripe has ended in
    /// this context since the caller's own read: <paramref name="epoch"/> is <see cref="CacheContext.FlightEpoch"/>
    /// as it was before that read. Each flight bumps the counter after its write and before it leaves
    /// <see cref="CacheContext.Flights"/>, so a caller that finds no flight to join sees the bump if that flight's
    /// write could have come after its read. Every other write through a repository on this context (put, add,
    /// forever, increment, a flexible refresh) bumps it too, so a local write that finished before the leader took
    /// the flight is still found, as the unconditional recheck found it. On the common miss, nothing has been written
    /// since, and the leader goes straight to the callback: the same round trips as a plain read-compute-write. Writes
    /// from other nodes and other contexts land in the store unseen by the counter; for them the window is Laravel's
    /// (read, compute, write), one round trip wider than before.
    /// </remarks>
    private async ValueTask<T> SingleFlightAsync<T>(
        bool flexible,
        string key,
        long epoch,
        Func<CancellationToken, ValueTask<(T Value, byte[] Payload)>> produce,
        CancellationToken ct)
    {
        var id = new FlightKey(flexible, StoreKey, Prefix, RefreshScope, key);
        var flights = Context.Flights;
        while (true)
        {
            var mine = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var flight = flights.GetOrAdd(id, mine.Task);
            if (flight != mine.Task)
            {
                try
                {
                    return ReadValue<T>(key, await flight.WaitAsync(ct).ConfigureAwait(false))!;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && flight.IsCanceled)
                {
                    continue;
                }
            }

            try
            {
                if (Context.FlightEpoch(key) != epoch
                    && await RecheckAsync(flexible, key, ct).ConfigureAwait(false) is { } existing)
                {
                    mine.SetResult(existing);
                    return ReadValue<T>(key, existing)!;
                }
                var (value, payload) = await produce(ct).ConfigureAwait(false);
                mine.SetResult(payload);
                return value;
            }
            catch (OperationCanceledException)
            {
                mine.TrySetCanceled();
                throw;
            }
            catch (Exception error)
            {
                mine.TrySetException(error);
                _ = mine.Task.Exception; // observed here; waiters rethrow it
                throw;
            }
            finally
            {
                Context.MarkWritten(key); // before leaving Flights: see the remarks
                flights.TryRemove(new KeyValuePair<FlightKey, Task<byte[]>>(id, mine.Task));
            }
        }
    }

    /// <summary>
    /// The leader's second read: the stored payload, or null when it is still missing (for <c>flexible</c>, also when
    /// its created time is missing). No events, as before the flight.
    /// </summary>
    private async ValueTask<byte[]?> RecheckAsync(bool flexible, string key, CancellationToken ct)
    {
        if (!flexible)
        {
            var payload = await Store.GetAsync(await ItemKeyAsync(key, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            return CacheSerializer.IsMissing(payload) ? null : payload;
        }
        var current = await Store.ManyAsync(
            [await ItemKeyAsync(key, ct).ConfigureAwait(false), await ItemKeyAsync(FlexibleCreatedPrefix + key, ct).ConfigureAwait(false)],
            ct).ConfigureAwait(false);
        return CacheSerializer.IsMissing(current[0]) || CacheSerializer.ReadInteger(current[1]) is null ? null : current[0];
    }

    /// <summary>This store's process-unique id (<see cref="CacheContext.StoreId"/>), looked up once.</summary>
    private string StoreKey => _storeKey ??= CacheContext.StoreId(Store);

    private string? _storeKey;

    /// <summary>Deserializes a stored value, naming the key when it is not a <typeparamref name="T"/>.</summary>
    protected T? ReadValue<T>(string key, byte[] payload)
    {
        try
        {
            return Serializer.Deserialize<T>(payload);
        }
        catch (JsonException error)
        {
            throw new InvalidOperationException(
                $"Cache value for key [{key}] cannot be read as {typeof(T)}: {error.Message}", error);
        }
    }

    /// <summary>
    /// Stale-while-revalidate (Laravel's <c>flexible</c>). Within <paramref name="fresh"/> the cached value is returned;
    /// after it and until <paramref name="stale"/> the cached value is still returned and one background refresh runs,
    /// under the lock <c>laranet:cache:flexible:lock:{key}</c>; after <paramref name="stale"/> the callback runs inline.
    /// The background refresh runs after the request: its callback must not use request-scoped services (use the
    /// overload that receives a new <see cref="IServiceProvider"/> scope).
    /// </summary>
    public async ValueTask<T> FlexibleAsync<T>(
        string key,
        Ttl fresh,
        Ttl stale,
        Func<CancellationToken, ValueTask<T>> callback,
        FlexibleLock? lockOptions = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var createdKey = FlexibleCreatedPrefix + key;
        var epoch = Context.FlightEpoch(key);
        var payloads = await ManyPayloadsAsync([key, createdKey], ct).ConfigureAwait(false);
        var created = CacheSerializer.ReadInteger(payloads[1]);
        if (payloads[0] is null || created is null)
        {
            // Cold or past the stale time: one caller per key per process computes the value (single-flight).
            return await SingleFlightAsync(
                flexible: true,
                key,
                epoch,
                async token =>
                {
                    var value = await callback(token).ConfigureAwait(false);
                    var serialized = Serializer.Serialize(value);
                    await StoreFlexibleAsync(key, serialized, stale, token).ConfigureAwait(false);
                    return (value, serialized);
                },
                ct).ConfigureAwait(false);
        }

        var cached = ReadValue<T>(key, payloads[0]!)!;
        if (created.Value + fresh.ToSeconds(Time) > Time.GetUtcNow().ToUnixTimeSeconds())
            return cached;

        var refreshId = $"{StoreKey}\u001f{Prefix}\u001f{RefreshScope}\u001f{key}";
        Context.Refreshes.TrySchedule(refreshId, async () =>
        {
            var gate = Lock(FlexibleLockPrefix + key, lockOptions?.Seconds ?? 0, lockOptions?.Owner);
            try
            {
                await gate.GetAsync(async token =>
                {
                    // Someone else refreshed since this caller read the value: nothing to do.
                    var current = CacheSerializer.ReadInteger(await GetPayloadAsync(createdKey, token).ConfigureAwait(false));
                    if (current != created)
                        return;
                    var value = await callback(token).ConfigureAwait(false);
                    await StoreFlexibleAsync(key, value, stale, token).ConfigureAwait(false);
                }, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                Context.MarkWritten(key); // a cold caller that read before this write rechecks (see SingleFlightAsync)
            }
        });
        return cached;
    }

    /// <summary>
    /// <see cref="FlexibleAsync{T}(string, Ttl, Ttl, Func{CancellationToken, ValueTask{T}}, FlexibleLock?, CancellationToken)"/>
    /// whose callback runs in a new DI scope each time, so it can use scoped services such as a <c>DbContext</c>
    /// even when it refreshes after the request has ended.
    /// </summary>
    public ValueTask<T> FlexibleAsync<T>(
        string key,
        Ttl fresh,
        Ttl stale,
        Func<IServiceProvider, CancellationToken, ValueTask<T>> callback,
        FlexibleLock? lockOptions = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var scopes = Context.Scopes ?? throw new InvalidOperationException(
            "This flexible overload needs the cache to be registered with services.AddCache(...), which provides the scope factory.");
        return FlexibleAsync(key, fresh, stale, async token =>
        {
            await using var scope = scopes.CreateAsyncScope();
            return await callback(scope.ServiceProvider, token).ConfigureAwait(false);
        }, lockOptions, ct);
    }

    private ValueTask<bool> StoreFlexibleAsync<T>(string key, T value, Ttl stale, CancellationToken ct)
        => StoreFlexibleAsync(key, Serializer.Serialize(value), stale, ct);

    private ValueTask<bool> StoreFlexibleAsync(string key, byte[] serialized, Ttl stale, CancellationToken ct)
        => PutManyPayloadsAsync(
            [
                new(key, serialized),
                new(FlexibleCreatedPrefix + key, CacheSerializer.Integer(Time.GetUtcNow().ToUnixTimeSeconds()))
            ], stale, ct);

    // ---- Locks ---------------------------------------------------------------------------------------------

    /// <summary>Runs the callback while holding the lock <paramref name="key"/>, waiting up to <paramref name="waitFor"/> seconds for it.</summary>
    public ValueTask<T> WithoutOverlappingAsync<T>(
        string key,
        Func<CancellationToken, ValueTask<T>> callback,
        int lockFor = 0,
        int waitFor = 10,
        string? owner = null,
        CancellationToken ct = default)
        => Lock(key, lockFor, owner).BlockAsync(waitFor, callback, ct);

    public ValueTask WithoutOverlappingAsync(
        string key,
        Func<CancellationToken, ValueTask> callback,
        int lockFor = 0,
        int waitFor = 10,
        string? owner = null,
        CancellationToken ct = default)
        => Lock(key, lockFor, owner).BlockAsync(waitFor, callback, ct);

    /// <summary>Limits how many callers run a callback at once (Laravel's <c>funnel</c>).</summary>
    public ConcurrencyLimiterBuilder Funnel(string name)
    {
        if (Store is not ILockProvider)
            throw new NotSupportedException("This cache store does not support locks.");
        return new ConcurrencyLimiterBuilder(this, name);
    }

    public AtomicLock Lock(string name, int seconds = 0, string? owner = null)
        => Store is ILockProvider locks
            ? locks.Lock(name, seconds, owner)
            : throw new NotSupportedException("This cache store does not support locks.");

    public AtomicLock RestoreLock(string name, string owner)
        => Store is ILockProvider locks
            ? locks.RestoreLock(name, owner)
            : throw new NotSupportedException("This cache store does not support locks.");

    // ---- Forgetting ----------------------------------------------------------------------------------------

    public async ValueTask<bool> ForgetAsync(string key, CancellationToken ct = default)
    {
        if (Listening<ForgettingKey>())
            Events!.Dispatch(new ForgettingKey(Name, key) { Tags = EventTags });
        var result = await Store.ForgetAsync(await ItemKeyAsync(key, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        if (result)
        {
            if (Listening<KeyForgotten>())
                Events!.Dispatch(new KeyForgotten(Name, key) { Tags = EventTags });
        }
        else if (Listening<KeyForgetFailed>())
        {
            Events!.Dispatch(new KeyForgetFailed(Name, key) { Tags = EventTags });
        }
        return result;
    }

    /// <summary>PSR-16 alias of <see cref="ForgetAsync"/>.</summary>
    public ValueTask<bool> DeleteAsync(string key, CancellationToken ct = default) => ForgetAsync(key, ct);

    /// <summary>Forgets every key; false when any forget failed.</summary>
    public async ValueTask<bool> DeleteMultipleAsync(IEnumerable<string> keys, CancellationToken ct = default)
    {
        var result = true;
        foreach (var key in keys)
        {
            if (!await ForgetAsync(key, ct).ConfigureAwait(false))
                result = false;
        }
        return result;
    }

    /// <summary>Removes everything from the store (only the tags' entries on a <see cref="TaggedCache"/>).</summary>
    public virtual async ValueTask<bool> FlushAsync(CancellationToken ct = default)
    {
        if (Listening<CacheFlushing>())
            Events!.Dispatch(new CacheFlushing(Name) { Tags = EventTags });
        var result = await Store.FlushAsync(ct).ConfigureAwait(false);
        if (result)
        {
            if (Listening<CacheFlushed>())
                Events!.Dispatch(new CacheFlushed(Name) { Tags = EventTags });
        }
        else if (Listening<CacheFlushFailed>())
        {
            Events!.Dispatch(new CacheFlushFailed(Name) { Tags = EventTags });
        }
        return result;
    }

    /// <summary>PSR-16 alias of <see cref="FlushAsync"/>.</summary>
    public ValueTask<bool> ClearAsync(CancellationToken ct = default) => FlushAsync(ct);

    /// <summary>A cache scoped to the tags. Throws on stores without tags (file, database).</summary>
    public TaggedCache Tags(params string[] names)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (Store is not ITaggableStore taggable)
            throw new NotSupportedException("This cache store does not support tagging.");
        return taggable.CreateTaggedCache(this, names);
    }

    // ---- Payload operations (events included); typed methods and decorating stores build on these. ---------

    /// <summary>The stored payload, or null on a miss or a stored null. Fires the retrieving and hit or missed events.</summary>
    protected internal async ValueTask<byte[]?> GetPayloadAsync(string key, CancellationToken ct)
    {
        if (Listening<RetrievingKey>())
            Events!.Dispatch(new RetrievingKey(Name, key) { Tags = EventTags });
        var payload = await Store.GetAsync(await ItemKeyAsync(key, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        if (CacheSerializer.IsMissing(payload))
        {
            if (Listening<CacheMissed>())
                Events!.Dispatch(new CacheMissed(Name, key) { Tags = EventTags });
            return null;
        }
        if (Listening<CacheHit>())
            Events!.Dispatch(new CacheHit(Name, key, CacheSerializer.Text(payload!)) { Tags = EventTags });
        return payload;
    }

    protected internal async ValueTask<byte[]?[]> ManyPayloadsAsync(IReadOnlyList<string> keys, CancellationToken ct)
    {
        if (keys.Count == 0)
            return [];
        if (Listening<RetrievingManyKeys>())
            Events!.Dispatch(new RetrievingManyKeys(Name, keys) { Tags = EventTags });
        var itemKeys = new string[keys.Count];
        for (var i = 0; i < itemKeys.Length; i++)
            itemKeys[i] = await ItemKeyAsync(keys[i], ct).ConfigureAwait(false);
        var payloads = await Store.ManyAsync(itemKeys, ct).ConfigureAwait(false);
        for (var i = 0; i < payloads.Length; i++)
        {
            if (CacheSerializer.IsMissing(payloads[i]))
            {
                payloads[i] = null;
                if (Listening<CacheMissed>())
                    Events!.Dispatch(new CacheMissed(Name, keys[i]) { Tags = EventTags });
            }
            else if (Listening<CacheHit>())
            {
                Events!.Dispatch(new CacheHit(Name, keys[i], CacheSerializer.Text(payloads[i]!)) { Tags = EventTags });
            }
        }
        return payloads;
    }

    protected internal virtual async ValueTask<bool> PutPayloadAsync(string key, byte[] payload, Ttl? ttl, CancellationToken ct)
    {
        if (ttl is null)
            return await ForeverPayloadAsync(key, payload, ct).ConfigureAwait(false);
        var seconds = ttl.Value.ToSeconds(Time);
        if (seconds <= 0)
            return await ForgetAsync(key, ct).ConfigureAwait(false);

        if (Listening<WritingKey>())
            Events!.Dispatch(new WritingKey(Name, key, CacheSerializer.Text(payload), seconds) { Tags = EventTags });
        bool result;
        try
        {
            result = await Store.PutAsync(await ItemKeyAsync(key, ct).ConfigureAwait(false), payload, seconds, ct).ConfigureAwait(false);
        }
        finally
        {
            Context.MarkWritten(key);
        }
        Written(key, payload, seconds, result);
        return result;
    }

    protected internal virtual async ValueTask<bool> PutManyPayloadsAsync(IReadOnlyList<KeyValuePair<string, byte[]>> values, Ttl? ttl, CancellationToken ct)
    {
        if (ttl is null)
        {
            var all = true;
            foreach (var (key, payload) in values)
            {
                if (!await ForeverPayloadAsync(key, payload, ct).ConfigureAwait(false))
                    all = false;
            }
            return all;
        }

        var seconds = ttl.Value.ToSeconds(Time);
        if (seconds <= 0)
            return await DeleteMultipleAsync(values.Select(static pair => pair.Key), ct).ConfigureAwait(false);

        if (Listening<WritingManyKeys>())
        {
            Events!.Dispatch(new WritingManyKeys(
                Name,
                [.. values.Select(static pair => pair.Key)],
                [.. values.Select(static pair => CacheSerializer.Text(pair.Value))],
                seconds) { Tags = EventTags });
        }
        var itemValues = new KeyValuePair<string, byte[]>[values.Count];
        for (var i = 0; i < itemValues.Length; i++)
            itemValues[i] = new(await ItemKeyAsync(values[i].Key, ct).ConfigureAwait(false), values[i].Value);
        bool result;
        try
        {
            result = await Store.PutManyAsync(itemValues, seconds, ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (var pair in values)
                Context.MarkWritten(pair.Key);
        }
        foreach (var (key, payload) in values)
            Written(key, payload, seconds, result);
        return result;
    }

    protected internal virtual async ValueTask<bool> AddPayloadAsync(string key, byte[] payload, Ttl? ttl, CancellationToken ct)
    {
        int? seconds = null;
        if (ttl is not null)
        {
            seconds = ttl.Value.ToSeconds(Time);
            if (seconds <= 0)
                return false;
            // An atomic add, when the store has one. Laravel fires no events on this path either.
            if (Store is ICacheStoreWithAdd atomic)
            {
                try
                {
                    return await atomic.AddAsync(await ItemKeyAsync(key, ct).ConfigureAwait(false), payload, seconds.Value, ct).ConfigureAwait(false);
                }
                finally
                {
                    Context.MarkWritten(key);
                }
            }
        }

        if (await GetPayloadAsync(key, ct).ConfigureAwait(false) is not null)
            return false;
        return seconds is null
            ? await ForeverPayloadAsync(key, payload, ct).ConfigureAwait(false)
            : await PutPayloadAsync(key, payload, seconds.Value, ct).ConfigureAwait(false);
    }

    protected internal virtual async ValueTask<bool> ForeverPayloadAsync(string key, byte[] payload, CancellationToken ct)
    {
        if (Listening<WritingKey>())
            Events!.Dispatch(new WritingKey(Name, key, CacheSerializer.Text(payload), null) { Tags = EventTags });
        bool result;
        try
        {
            result = await Store.ForeverAsync(await ItemKeyAsync(key, ct).ConfigureAwait(false), payload, ct).ConfigureAwait(false);
        }
        finally
        {
            Context.MarkWritten(key);
        }
        Written(key, payload, null, result);
        return result;
    }

    private void Written(string key, byte[] payload, int? seconds, bool result)
    {
        if (result)
        {
            if (Listening<KeyWritten>())
                Events!.Dispatch(new KeyWritten(Name, key, CacheSerializer.Text(payload), seconds) { Tags = EventTags });
        }
        else if (Listening<KeyWriteFailed>())
        {
            Events!.Dispatch(new KeyWriteFailed(Name, key, CacheSerializer.Text(payload), seconds) { Tags = EventTags });
        }
    }

    private async ValueTask<JsonElement?> ReadElementAsync(string key, CancellationToken ct)
    {
        var payload = await GetPayloadAsync(key, ct).ConfigureAwait(false);
        if (payload is null)
            return null;
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.Clone();
    }

    private static InvalidOperationException TypeMismatch(string key, string expected, object actual)
        => new($"Cache value for key [{key}] must be {expected}, {actual.ToString()!.ToLowerInvariant()} given.");
}

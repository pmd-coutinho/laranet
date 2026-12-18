using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LaraNet.Core.Logging;

/// <summary>
/// M25: Laravel's <c>Context</c> (<c>Illuminate\Log\Context\Repository</c>): values that describe the work in progress
/// (a request, a job), shared with every log record (<see cref="All"/>, as the record's <c>extra</c>) and carried into
/// the queued jobs it dispatches. Hidden values (<see cref="AddHidden(string, object?)"/>) travel to jobs too but never
/// reach a log.
/// </summary>
/// <remarks>
/// <para>Values are a safe subset, as JSON can hold them: null, strings, booleans, integers, numbers, and lists or
/// string-keyed maps of those. Anything else is refused when it is added, so a job payload never carries a type name
/// and restoring one never creates an arbitrary type (Laravel serializes PHP objects).</para>
/// <para>Each request and each job gets its own context: the HTTP kernel starts an empty one per request once an
/// application has used <c>Context</c>, and the queue worker restores the job's own before it runs, so nothing set in
/// one request reaches another request or job.</para>
/// </remarks>
public sealed class ContextRepository
{
    private Dictionary<string, object?> _data = new(StringComparer.Ordinal);
    private Dictionary<string, object?> _hidden = new(StringComparer.Ordinal);

    /// <summary>The request's or job's <c>Log::withContext</c> and <c>Log::shareContext</c> values (never dehydrated).</summary>
    internal LogContextState? LogState { get; set; }

    /// <summary>True when there is no value, hidden or not (<c>isEmpty()</c>).</summary>
    public bool IsEmpty => _data.Count == 0 && _hidden.Count == 0;

    /// <summary><c>has()</c>: the key exists (even with a null value).</summary>
    public bool Has(string key) => _data.ContainsKey(key);

    /// <summary><c>missing()</c>.</summary>
    public bool Missing(string key) => !_data.ContainsKey(key);

    /// <summary><c>hasHidden()</c>.</summary>
    public bool HasHidden(string key) => _hidden.ContainsKey(key);

    /// <summary><c>missingHidden()</c>.</summary>
    public bool MissingHidden(string key) => !_hidden.ContainsKey(key);

    /// <summary><c>all()</c>: the values that reach logs, in the order they were added.</summary>
    public IReadOnlyDictionary<string, object?> All() => _data;

    /// <summary><c>allHidden()</c>.</summary>
    public IReadOnlyDictionary<string, object?> AllHidden() => _hidden;

    /// <summary><c>get()</c>.</summary>
    public object? Get(string key, object? defaultValue = null) => _data.TryGetValue(key, out var value) ? value : defaultValue;

    /// <summary><c>getHidden()</c>.</summary>
    public object? GetHidden(string key, object? defaultValue = null) => _hidden.TryGetValue(key, out var value) ? value : defaultValue;

    /// <summary><c>pull()</c>: reads and removes.</summary>
    public object? Pull(string key, object? defaultValue = null) => _data.Remove(key, out var value) ? value : defaultValue;

    /// <summary><c>pullHidden()</c>.</summary>
    public object? PullHidden(string key, object? defaultValue = null) => _hidden.Remove(key, out var value) ? value : defaultValue;

    /// <summary><c>only()</c>.</summary>
    public IReadOnlyDictionary<string, object?> Only(params string[] keys) => Select(_data, keys, keep: true);

    /// <summary><c>onlyHidden()</c>.</summary>
    public IReadOnlyDictionary<string, object?> OnlyHidden(params string[] keys) => Select(_hidden, keys, keep: true);

    /// <summary><c>except()</c>.</summary>
    public IReadOnlyDictionary<string, object?> Except(params string[] keys) => Select(_data, keys, keep: false);

    /// <summary><c>exceptHidden()</c>.</summary>
    public IReadOnlyDictionary<string, object?> ExceptHidden(params string[] keys) => Select(_hidden, keys, keep: false);

    private static Dictionary<string, object?> Select(Dictionary<string, object?> source, string[] keys, bool keep)
    {
        var set = new HashSet<string>(keys, StringComparer.Ordinal);
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in source)
        {
            if (set.Contains(key) == keep)
                result[key] = value;
        }
        return result;
    }

    /// <summary><c>add()</c>: sets a value (replacing one with the same key).</summary>
    public ContextRepository Add(string key, object? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        _data[key] = ContextValue.Normalize(value, key);
        return this;
    }

    /// <summary><c>add([...])</c>.</summary>
    public ContextRepository Add(IEnumerable<KeyValuePair<string, object?>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (var (key, value) in values)
            Add(key, value);
        return this;
    }

    /// <summary><c>addHidden()</c>: a value for jobs and code, never for logs.</summary>
    public ContextRepository AddHidden(string key, object? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        _hidden[key] = ContextValue.Normalize(value, key);
        return this;
    }

    /// <summary><c>addHidden([...])</c>.</summary>
    public ContextRepository AddHidden(IEnumerable<KeyValuePair<string, object?>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (var (key, value) in values)
            AddHidden(key, value);
        return this;
    }

    /// <summary><c>addIf()</c>: only when the key does not exist.</summary>
    public ContextRepository AddIf(string key, object? value)
    {
        if (!Has(key))
            Add(key, value);
        return this;
    }

    /// <summary><c>addHiddenIf()</c>.</summary>
    public ContextRepository AddHiddenIf(string key, object? value)
    {
        if (!HasHidden(key))
            AddHidden(key, value);
        return this;
    }

    /// <summary><c>remember()</c>: the value, or the callback's, added first.</summary>
    public object? Remember(string key, Func<object?> value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (_data.TryGetValue(key, out var existing))
            return existing;
        Add(key, value());
        return _data[key];
    }

    /// <summary><c>rememberHidden()</c>.</summary>
    public object? RememberHidden(string key, Func<object?> value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (_hidden.TryGetValue(key, out var existing))
            return existing;
        AddHidden(key, value());
        return _hidden[key];
    }

    /// <summary><c>forget()</c>.</summary>
    public ContextRepository Forget(params string[] keys)
    {
        foreach (var key in keys)
            _data.Remove(key);
        return this;
    }

    /// <summary><c>forgetHidden()</c>.</summary>
    public ContextRepository ForgetHidden(params string[] keys)
    {
        foreach (var key in keys)
            _hidden.Remove(key);
        return this;
    }

    /// <summary><c>push()</c>: appends to the list at <paramref name="key"/>, creating it.</summary>
    public ContextRepository Push(string key, params object?[] values)
    {
        if (!IsStackable(_data, key))
            throw new InvalidOperationException($"Unable to push value onto context stack for key [{key}].");
        PushTo(_data, key, values);
        return this;
    }

    /// <summary><c>pushHidden()</c>.</summary>
    public ContextRepository PushHidden(string key, params object?[] values)
    {
        if (!IsStackable(_hidden, key))
            throw new InvalidOperationException($"Unable to push value onto hidden context stack for key [{key}].");
        PushTo(_hidden, key, values);
        return this;
    }

    /// <summary><c>pop()</c>: removes and returns the last value of the list at <paramref name="key"/>.</summary>
    public object? Pop(string key)
    {
        if (!IsStackable(_data, key) || _data.GetValueOrDefault(key) is not List<object?> { Count: > 0 } list)
            throw new InvalidOperationException($"Unable to pop value from context stack for key [{key}].");
        var value = list[^1];
        list.RemoveAt(list.Count - 1);
        return value;
    }

    /// <summary><c>popHidden()</c>.</summary>
    public object? PopHidden(string key)
    {
        if (!IsStackable(_hidden, key) || _hidden.GetValueOrDefault(key) is not List<object?> { Count: > 0 } list)
            throw new InvalidOperationException($"Unable to pop value from hidden context stack for key [{key}].");
        var value = list[^1];
        list.RemoveAt(list.Count - 1);
        return value;
    }

    /// <summary><c>stackContains()</c>: loose comparison by default, as PHP's <c>in_array</c>.</summary>
    public bool StackContains(string key, object? value, bool strict = false) => Contains(_data, key, value, strict);

    /// <summary><c>stackContains()</c> with a predicate.</summary>
    public bool StackContains(string key, Func<object?, bool> predicate)
    {
        if (!IsStackable(_data, key))
            throw new InvalidOperationException($"Given key [{key}] is not a stack.");
        return _data.GetValueOrDefault(key) is List<object?> list && list.Any(predicate);
    }

    /// <summary><c>hiddenStackContains()</c>.</summary>
    public bool HiddenStackContains(string key, object? value, bool strict = false) => Contains(_hidden, key, value, strict);

    private static bool Contains(Dictionary<string, object?> source, string key, object? value, bool strict)
    {
        if (!IsStackable(source, key))
            throw new InvalidOperationException($"Given key [{key}] is not a stack.");
        if (source.GetValueOrDefault(key) is not List<object?> list)
            return false;
        var needle = ContextValue.Normalize(value, key);
        return list.Any(item => strict ? ContextValue.StrictEquals(item, needle) : ContextValue.LooseEquals(item, needle));
    }

    private static bool IsStackable(Dictionary<string, object?> source, string key)
        => !source.TryGetValue(key, out var value) || value is List<object?>;

    private static void PushTo(Dictionary<string, object?> source, string key, object?[] values)
    {
        var list = source.GetValueOrDefault(key) as List<object?> ?? [];
        foreach (var value in values)
            list.Add(ContextValue.Normalize(value, key));
        source[key] = list;
    }

    /// <summary><c>increment()</c>: <c>(int) get($key, 0) + $amount</c>.</summary>
    public ContextRepository Increment(string key, long amount = 1)
    {
        _data[key] = ContextValue.ToInteger(Get(key, 0L)) + amount;
        return this;
    }

    /// <summary><c>decrement()</c>.</summary>
    public ContextRepository Decrement(string key, long amount = 1) => Increment(key, -amount);

    /// <summary><c>when()</c> (Conditionable): runs <paramref name="callback"/> when true, else <paramref name="otherwise"/>.</summary>
    public ContextRepository When(bool condition, Action<ContextRepository> callback, Action<ContextRepository>? otherwise = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (condition)
            callback(this);
        else
            otherwise?.Invoke(this);
        return this;
    }

    /// <summary><c>scope()</c>: runs <paramref name="callback"/> with more values, then restores the context as it was.</summary>
    public T Scope<T>(Func<T> callback, IEnumerable<KeyValuePair<string, object?>>? data = null, IEnumerable<KeyValuePair<string, object?>>? hidden = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var dataBefore = Copy(_data);
        var hiddenBefore = Copy(_hidden);
        try
        {
            if (data is not null)
                Add(data);
            if (hidden is not null)
                AddHidden(hidden);
            return callback();
        }
        finally
        {
            _data = dataBefore;
            _hidden = hiddenBefore;
        }
    }

    /// <summary><c>scope()</c> for an asynchronous callback.</summary>
    public async Task<T> ScopeAsync<T>(Func<Task<T>> callback, IEnumerable<KeyValuePair<string, object?>>? data = null, IEnumerable<KeyValuePair<string, object?>>? hidden = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var dataBefore = Copy(_data);
        var hiddenBefore = Copy(_hidden);
        try
        {
            if (data is not null)
                Add(data);
            if (hidden is not null)
                AddHidden(hidden);
            return await callback().ConfigureAwait(false);
        }
        finally
        {
            _data = dataBefore;
            _hidden = hiddenBefore;
        }
    }

    /// <summary><c>flush()</c>.</summary>
    public ContextRepository Flush()
    {
        _data.Clear();
        _hidden.Clear();
        return this;
    }

    /// <summary>A deep copy (lists and maps are copied, so changing one never changes the other).</summary>
    public ContextRepository Clone()
    {
        var copy = new ContextRepository { _data = Copy(_data), _hidden = Copy(_hidden) };
        return copy;
    }

    private static Dictionary<string, object?> Copy(Dictionary<string, object?> source)
    {
        var copy = new Dictionary<string, object?>(source.Count, StringComparer.Ordinal);
        foreach (var (key, value) in source)
            copy[key] = ContextValue.DeepCopy(value);
        return copy;
    }

    /// <summary>
    /// <c>dehydrate()</c>: what a job payload carries under <c>illuminate:log:context</c>, after the
    /// <see cref="Context.Dehydrating"/> callbacks ran on a copy; null when that copy is empty. JSON
    /// <c>{"data":{...},"hidden":{...}}</c> (Laravel stores each value PHP-serialized).
    /// </summary>
    public string? Dehydrate()
    {
        var instance = Clone();
        foreach (var callback in Context.DehydratingCallbacks)
            callback(instance);
        if (instance.IsEmpty)
            return null;
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
            instance.WriteTo(writer);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("data");
        ContextValue.Write(writer, _data);
        writer.WritePropertyName("hidden");
        ContextValue.Write(writer, _hidden);
        writer.WriteEndObject();
    }

    /// <summary>
    /// <c>hydrate()</c>: replaces this context with a dehydrated one (null or an empty object leaves it empty), then runs
    /// the <see cref="Context.Hydrated"/> callbacks. Only the safe subset is read; anything else in the JSON throws.
    /// </summary>
    public ContextRepository Hydrate(JsonElement? context)
    {
        Flush();
        if (context is { ValueKind: JsonValueKind.Object } root)
        {
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in data.EnumerateObject())
                    _data[property.Name] = ContextValue.Read(property.Value, 0);
            }
            if (root.TryGetProperty("hidden", out var hidden) && hidden.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in hidden.EnumerateObject())
                    _hidden[property.Name] = ContextValue.Read(property.Value, 0);
            }
        }
        foreach (var callback in Context.HydratedCallbacks)
            callback(this);
        return this;
    }

    /// <summary><c>hydrate()</c> from the text <see cref="Dehydrate"/> returned.</summary>
    public ContextRepository Hydrate(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return Hydrate((JsonElement?)null);
        using var document = JsonDocument.Parse(json);
        return Hydrate(document.RootElement);
    }
}

/// <summary>
/// M25: Laravel's <c>Context</c> facade: the current request's or job's <see cref="ContextRepository"/>.
/// </summary>
public static class Context
{
    private static readonly AsyncLocal<ContextRepository?> Ambient = new();
    private static int s_used;
    private static readonly List<Action<ContextRepository>> Dehydrating_ = [];
    private static readonly List<Action<ContextRepository>> Hydrated_ = [];

    /// <summary>
    /// The context of the work in progress. The kernel and the queue worker start a new one for each request and job;
    /// outside them (a console command, a test) one is made for the current flow on first use.
    /// </summary>
    public static ContextRepository Current
    {
        get
        {
            if (Ambient.Value is { } current)
                return current;
            Volatile.Write(ref s_used, 1);
            var created = new ContextRepository();
            Ambient.Value = created;
            return created;
        }
    }

    /// <summary>True once any code asked for a context, so the kernel starts an empty one per request from then on.</summary>
    internal static bool Used => Volatile.Read(ref s_used) != 0 && !s_ignoreUsed.Value;

    private static readonly AsyncLocal<bool> s_ignoreUsed = new();

    /// <summary>
    /// For allocation tests: until the returned scope is disposed, this async flow sees neither the process-wide
    /// "used" flag nor a context that an earlier read left in it, so what a request allocates does not depend on
    /// which test read <see cref="Current"/> first. Production code never calls it.
    /// </summary>
    internal static IDisposable IsolateForTests() => new TestIsolation();

    private sealed class TestIsolation : IDisposable
    {
        private readonly ContextRepository? _previous = Ambient.Value;
        private readonly bool _ignored = s_ignoreUsed.Value;

        public TestIsolation()
        {
            Ambient.Value = null;
            s_ignoreUsed.Value = true;
        }

        public void Dispose()
        {
            Ambient.Value = _previous;
            s_ignoreUsed.Value = _ignored;
        }
    }

    /// <summary>The context of this flow, without creating one.</summary>
    internal static ContextRepository? Peek => Ambient.Value;

    /// <summary>
    /// Starts <paramref name="repository"/> (a new, empty one when null) as the context of this async flow, until the
    /// returned scope is disposed. Used per request and per job, so their contexts never mix.
    /// </summary>
    public static ContextScope BeginScope(ContextRepository? repository = null)
    {
        var previous = Ambient.Value;
        Ambient.Value = repository ?? new ContextRepository();
        return new ContextScope(previous);
    }

    /// <summary>For the kernel: a fresh context per request once Context is in use, or when one flowed in from outside.</summary>
    internal static ContextRepository? EnterRequest()
    {
        var previous = Ambient.Value;
        if (previous is not null || Used)
            Ambient.Value = new ContextRepository();
        return previous;
    }

    /// <summary>For the queue: the job's own context, restored from its payload, for the rest of this async flow.</summary>
    internal static ContextRepository EnterJob(System.Text.Json.JsonElement payload)
    {
        // The job gets its own context whatever the flag says, so a job alone does not make every later request
        // start one: requests pay for a context only once code has asked for one.
        var repository = new ContextRepository();
        Ambient.Value = repository;
        repository.Hydrate(payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(ContextPayload.Key, out var context) ? context : null);
        return repository;
    }

    /// <summary>For a job payload: the dehydrated context, or null when there is none and no callback could add any.</summary>
    internal static string? DehydrateForPayload()
    {
        var current = Ambient.Value;
        if (current is null or { IsEmpty: true })
        {
            lock (Dehydrating_)
            {
                if (Dehydrating_.Count == 0)
                    return null;
            }
            current ??= new ContextRepository();
        }
        return current.Dehydrate();
    }

    internal static void Restore(ContextRepository? previous)
    {
        if (!ReferenceEquals(Ambient.Value, previous))
            Ambient.Value = previous;
    }

    internal static IReadOnlyList<Action<ContextRepository>> DehydratingCallbacks
    {
        get
        {
            lock (Dehydrating_)
                return [.. Dehydrating_];
        }
    }

    internal static IReadOnlyList<Action<ContextRepository>> HydratedCallbacks
    {
        get
        {
            lock (Hydrated_)
                return [.. Hydrated_];
        }
    }

    /// <summary><c>Context::dehydrating()</c>: changes a copy of the context before a job payload carries it.</summary>
    public static void Dehydrating(Action<ContextRepository> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (Dehydrating_)
            Dehydrating_.Add(callback);
    }

    /// <summary><c>Context::hydrated()</c>: runs after a job's context is restored.</summary>
    public static void Hydrated(Action<ContextRepository> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (Hydrated_)
            Hydrated_.Add(callback);
    }

    /// <summary>Removes every <see cref="Dehydrating"/> and <see cref="Hydrated"/> callback (for tests).</summary>
    public static void ClearCallbacks()
    {
        lock (Dehydrating_)
            Dehydrating_.Clear();
        lock (Hydrated_)
            Hydrated_.Clear();
    }

    /// <inheritdoc cref="ContextRepository.Add(string, object?)"/>
    public static ContextRepository Add(string key, object? value) => Current.Add(key, value);

    /// <inheritdoc cref="ContextRepository.Add(IEnumerable{KeyValuePair{string, object?}})"/>
    public static ContextRepository Add(IEnumerable<KeyValuePair<string, object?>> values) => Current.Add(values);

    /// <inheritdoc cref="ContextRepository.AddHidden(string, object?)"/>
    public static ContextRepository AddHidden(string key, object? value) => Current.AddHidden(key, value);

    /// <inheritdoc cref="ContextRepository.AddIf"/>
    public static ContextRepository AddIf(string key, object? value) => Current.AddIf(key, value);

    /// <inheritdoc cref="ContextRepository.AddHiddenIf"/>
    public static ContextRepository AddHiddenIf(string key, object? value) => Current.AddHiddenIf(key, value);

    /// <inheritdoc cref="ContextRepository.Get"/>
    public static object? Get(string key, object? defaultValue = null) => Current.Get(key, defaultValue);

    /// <inheritdoc cref="ContextRepository.GetHidden"/>
    public static object? GetHidden(string key, object? defaultValue = null) => Current.GetHidden(key, defaultValue);

    /// <inheritdoc cref="ContextRepository.Has"/>
    public static bool Has(string key) => Current.Has(key);

    /// <inheritdoc cref="ContextRepository.HasHidden"/>
    public static bool HasHidden(string key) => Current.HasHidden(key);

    /// <inheritdoc cref="ContextRepository.All"/>
    public static IReadOnlyDictionary<string, object?> All() => Current.All();

    /// <inheritdoc cref="ContextRepository.AllHidden"/>
    public static IReadOnlyDictionary<string, object?> AllHidden() => Current.AllHidden();

    /// <inheritdoc cref="ContextRepository.Pull"/>
    public static object? Pull(string key, object? defaultValue = null) => Current.Pull(key, defaultValue);

    /// <inheritdoc cref="ContextRepository.Forget"/>
    public static ContextRepository Forget(params string[] keys) => Current.Forget(keys);

    /// <inheritdoc cref="ContextRepository.Push"/>
    public static ContextRepository Push(string key, params object?[] values) => Current.Push(key, values);

    /// <inheritdoc cref="ContextRepository.PushHidden"/>
    public static ContextRepository PushHidden(string key, params object?[] values) => Current.PushHidden(key, values);

    /// <inheritdoc cref="ContextRepository.Pop"/>
    public static object? Pop(string key) => Current.Pop(key);

    /// <inheritdoc cref="ContextRepository.Increment"/>
    public static ContextRepository Increment(string key, long amount = 1) => Current.Increment(key, amount);

    /// <inheritdoc cref="ContextRepository.Decrement"/>
    public static ContextRepository Decrement(string key, long amount = 1) => Current.Decrement(key, amount);

    /// <inheritdoc cref="ContextRepository.Remember"/>
    public static object? Remember(string key, Func<object?> value) => Current.Remember(key, value);

    /// <inheritdoc cref="ContextRepository.When"/>
    public static ContextRepository When(bool condition, Action<ContextRepository> callback, Action<ContextRepository>? otherwise = null)
        => Current.When(condition, callback, otherwise);

    /// <inheritdoc cref="ContextRepository.Scope{T}"/>
    public static T Scope<T>(Func<T> callback, IEnumerable<KeyValuePair<string, object?>>? data = null, IEnumerable<KeyValuePair<string, object?>>? hidden = null)
        => Current.Scope(callback, data, hidden);

    /// <inheritdoc cref="ContextRepository.Flush"/>
    public static ContextRepository Flush() => Current.Flush();

    /// <inheritdoc cref="ContextRepository.Dehydrate"/>
    public static string? Dehydrate() => Peek?.Dehydrate();
}

/// <summary>Where a job payload carries its context: Laravel's key.</summary>
public static class ContextPayload
{
    /// <summary><c>illuminate:log:context</c>.</summary>
    public const string Key = "illuminate:log:context";
}

/// <summary>Restores the previous context when disposed (<see cref="Context.BeginScope"/>).</summary>
public readonly struct ContextScope : IDisposable
{
    private readonly ContextRepository? _previous;

    internal ContextScope(ContextRepository? previous) => _previous = previous;

    public void Dispose() => Context.Restore(_previous);
}

/// <summary>The safe subset of values a context holds, and its JSON form.</summary>
internal static class ContextValue
{
    private const int MaxDepth = 32;

    /// <summary>The value in the safe subset: copies lists and maps, refuses any other type.</summary>
    public static object? Normalize(object? value, string key, int depth = 0)
    {
        if (depth > MaxDepth)
            throw new ArgumentException($"The context value for [{key}] is nested more than {MaxDepth} levels deep.", nameof(value));
        return value switch
        {
            null or string or bool or long or double => value,
            int i => (long)i,
            short s => (long)s,
            byte b => (long)b,
            sbyte sb => (long)sb,
            ushort us => (long)us,
            uint ui => (long)ui,
            ulong ul when ul <= long.MaxValue => (long)ul,
            float f => (double)f,
            decimal m => (double)m,
            char c => c.ToString(),
            IEnumerable<KeyValuePair<string, object?>> map => NormalizeMap(map, key, depth),
            IDictionary dictionary => NormalizeDictionary(dictionary, key, depth),
            IEnumerable sequence => sequence.Cast<object?>().Select(item => Normalize(item, key, depth + 1)).ToList(),
            _ => throw new ArgumentException(
                $"The context value for [{key}] is a {value.GetType().Name}. Context holds strings, numbers, booleans, null, and lists or string-keyed maps of them, so a job payload never names a type.",
                nameof(value)),
        };
    }

    private static Dictionary<string, object?> NormalizeMap(IEnumerable<KeyValuePair<string, object?>> map, string key, int depth)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, v) in map)
            result[k] = Normalize(v, key, depth + 1);
        return result;
    }

    private static Dictionary<string, object?> NormalizeDictionary(IDictionary dictionary, string key, int depth)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in dictionary)
        {
            if (entry.Key is not string k)
                throw new ArgumentException($"The context value for [{key}] is a map with a key that is not a string.", nameof(dictionary));
            result[k] = Normalize(entry.Value, key, depth + 1);
        }
        return result;
    }

    public static object? DeepCopy(object? value) => value switch
    {
        List<object?> list => list.Select(DeepCopy).ToList(),
        Dictionary<string, object?> map => map.ToDictionary(static p => p.Key, static p => DeepCopy(p.Value), StringComparer.Ordinal),
        _ => value,
    };

    public static long ToInteger(object? value) => value switch
    {
        null => 0,
        long l => l,
        double d => double.IsFinite(d) ? (long)d : 0,
        bool b => b ? 1 : 0,
        string s => long.TryParse(LeadingInteger(s), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : 0,
        List<object?> list => list.Count > 0 ? 1 : 0,
        Dictionary<string, object?> map => map.Count > 0 ? 1 : 0,
        _ => 0,
    };

    // PHP's (int) "12abc" is 12: the leading integer.
    private static string LeadingInteger(string s)
    {
        var t = s.TrimStart(' ', '\t', '\n', '\r', '\v', '\f');
        var end = 0;
        if (end < t.Length && t[end] is '+' or '-')
            end++;
        while (end < t.Length && char.IsAsciiDigit(t[end]))
            end++;
        return t[..end];
    }

    public static bool StrictEquals(object? a, object? b) => (a, b) switch
    {
        (null, null) => true,
        (List<object?> x, List<object?> y) => x.Count == y.Count && x.Zip(y).All(static p => StrictEquals(p.First, p.Second)),
        (Dictionary<string, object?> x, Dictionary<string, object?> y) => x.Count == y.Count && x.All(p => y.TryGetValue(p.Key, out var v) && StrictEquals(p.Value, v)),
        _ => a is not null && b is not null && a.GetType() == b.GetType() && a.Equals(b),
    };

    /// <summary>PHP 8's loose <c>==</c> for the subset (numeric strings compare as numbers).</summary>
    public static bool LooseEquals(object? a, object? b)
    {
        if (StrictEquals(a, b))
            return true;
        switch (a, b)
        {
            case (null, _): return !Truthy(b);
            case (_, null): return !Truthy(a);
            case (bool x, _): return x == Truthy(b);
            case (_, bool y): return Truthy(a) == y;
            case (long or double, long or double): return Convert.ToDouble(a, CultureInfo.InvariantCulture) == Convert.ToDouble(b, CultureInfo.InvariantCulture);
            case (string s, long or double): return IsNumeric(s, out var n) && n == Convert.ToDouble(b, CultureInfo.InvariantCulture);
            case (long or double, string s): return IsNumeric(s, out var m) && m == Convert.ToDouble(a, CultureInfo.InvariantCulture);
            case (string s1, string s2): return IsNumeric(s1, out var p) && IsNumeric(s2, out var q) && p == q;
            default: return false;
        }
    }

    private static bool Truthy(object? value) => value switch
    {
        null => false,
        bool b => b,
        long l => l != 0,
        double d => d != 0,
        string s => s.Length > 0 && s != "0",
        List<object?> list => list.Count > 0,
        Dictionary<string, object?> map => map.Count > 0,
        _ => true,
    };

    private static bool IsNumeric(string s, out double value)
        => double.TryParse(s.Trim(' ', '\t', '\n', '\r', '\v', '\f'), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    public static void Write(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null: writer.WriteNullValue(); break;
            case string s: writer.WriteStringValue(s); break;
            case bool b: writer.WriteBooleanValue(b); break;
            case long l: writer.WriteNumberValue(l); break;
            case double d when double.IsFinite(d): writer.WriteNumberValue(d); break;
            case double: writer.WriteNullValue(); break;
            case List<object?> list:
                writer.WriteStartArray();
                foreach (var item in list)
                    Write(writer, item);
                writer.WriteEndArray();
                break;
            case Dictionary<string, object?> map:
                writer.WriteStartObject();
                foreach (var (key, item) in map)
                {
                    writer.WritePropertyName(key);
                    Write(writer, item);
                }
                writer.WriteEndObject();
                break;
            default:
                throw new InvalidOperationException($"A context value of type {value.GetType().Name} cannot be written.");
        }
    }

    /// <summary>Reads JSON into the subset: never a type the JSON names.</summary>
    public static object? Read(JsonElement element, int depth)
    {
        if (depth > MaxDepth)
            throw new JsonException($"A context value is nested more than {MaxDepth} levels deep.");
        return element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => element.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => element.TryGetInt64(out var l) ? (object)l : element.GetDouble(),
            JsonValueKind.Array => element.EnumerateArray().Select(item => Read(item, depth + 1)).ToList(),
            JsonValueKind.Object => element.EnumerateObject().ToDictionary(static p => p.Name, p => Read(p.Value, depth + 1), StringComparer.Ordinal),
            _ => null,
        };
    }
}

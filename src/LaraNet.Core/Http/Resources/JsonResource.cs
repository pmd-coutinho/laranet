using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LaraNet.Core.Http.Resources;

/// <summary>
/// A bounded cache of encoded property names, so the same key is not escaped and transcoded again for every item.
/// </summary>
/// <remarks>
/// Slots are found by the key's identity hash, so a hit costs one reference comparison. That suits literal keys, which
/// are the same instance on every request. A key is encoded and cached only when the same instance is seen a second
/// time: keys built per request (from a dictionary or a database row) are new instances each time, so they are written
/// as plain strings, allocate nothing and do not push out the hot keys. Each slot holds either a candidate key (seen
/// once) or an immutable <see cref="Entry"/>, published whole, so a reader never sees one key with another's encoding.
/// Long keys and keys with surrogates are never cached. The table is fixed: at most 1,024 short keys are kept.
/// </remarks>
internal static class PropertyNameCache
{
    private sealed class Entry(string key, JsonEncodedText encoded)
    {
        public readonly string Key = key;
        public readonly JsonEncodedText Encoded = encoded;
        // Set on a hit, cleared by a miss that wanted the slot: a hot key survives, a cold one is replaced.
        public bool Hot;
    }

    internal const int MaxKeyLength = 64;
    private const int Size = 1024;
    private const int Mask = Size - 1;
    private static readonly object?[] Table = new object?[Size];

    // Not ContainsAnyInRange: on .NET 10.0.16 its precompiled char code allocates 96 B a call until the JIT tiers it
    // up, which put 96 B on every uncached key of a warming application. SearchValues allocates nothing.
    private static readonly SearchValues<char> Surrogates = SearchValues.Create(
        string.Create(0xE000 - 0xD800, 0, static (chars, _) =>
        {
            for (var i = 0; i < chars.Length; i++)
                chars[i] = (char)(0xD800 + i);
        }));

    public static readonly JsonEncodedText DataKey = JsonEncodedText.Encode("data");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGet(string key, out JsonEncodedText encoded)
    {
        var slot = RuntimeHelpers.GetHashCode(key) & Mask;
        if (Volatile.Read(ref Table[slot]) is Entry entry && ReferenceEquals(entry.Key, key))
        {
            if (!entry.Hot)
                entry.Hot = true;
            encoded = entry.Encoded;
            return true;
        }
        return TryGetSlow(key, slot, out encoded);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryGetSlow(string key, int slot, out JsonEncodedText encoded)
    {
        var other = (slot + 1) & Mask;
        var first = Volatile.Read(ref Table[slot]);
        var second = Volatile.Read(ref Table[other]);
        if (second is Entry hit && ReferenceEquals(hit.Key, key))
        {
            if (!hit.Hot)
                hit.Hot = true;
            encoded = hit.Encoded;
            return true;
        }

        encoded = default;
        // JsonEncodedText.Encode rejects lone surrogates, so the writer escapes those keys itself, as before.
        if (key.Length > MaxKeyLength || key.AsSpan().ContainsAny(Surrogates))
            return false;

        // Second sighting of this instance: encode it once and keep it.
        if (ReferenceEquals(first, key) || ReferenceEquals(second, key))
        {
            encoded = JsonEncodedText.Encode(key);
            Volatile.Write(ref Table[ReferenceEquals(first, key) ? slot : other], new Entry(key, encoded));
            return true;
        }

        // First sighting: remember the instance in a free, candidate or cold slot. A hot entry gets a second chance.
        if (first is not Entry || !((Entry)first).Hot)
            Volatile.Write(ref Table[slot], key);
        else if (second is not Entry || !((Entry)second).Hot)
            Volatile.Write(ref Table[other], key);
        else
        {
            ((Entry)first).Hot = false;
            ((Entry)second).Hot = false;
        }
        return false;
    }
}

/// <summary>
/// One field or list entry: a 16-byte tagged value. Primitives keep their bits, so no JsonNode is built for them.
/// A JsonNode is a private copy taken when it was added. A nested ResourceObject or ResourceArray is kept by reference.
/// </summary>
internal readonly struct ResourceValue
{
    private static readonly object BoolMarker = new();
    private static readonly object Int32Marker = new();
    private static readonly object Int64Marker = new();
    private static readonly object UInt64Marker = new();
    private static readonly object FloatMarker = new();
    private static readonly object DoubleMarker = new();

    private readonly object? _ref;
    private readonly long _bits;

    private ResourceValue(object? reference, long bits = 0)
    {
        _ref = reference;
        _bits = bits;
    }

    public static ResourceValue Null => default;
    public static ResourceValue From(string? value) => new(value);
    // A char is a one-character JSON string, as JsonValue.Create(char) writes it.
    public static ResourceValue From(char value) => new(value.ToString());
    public static ResourceValue From(bool value) => new(BoolMarker, value ? 1L : 0L);
    public static ResourceValue From(int value) => new(Int32Marker, value);
    public static ResourceValue From(long value) => new(Int64Marker, value);
    public static ResourceValue From(ulong value) => new(UInt64Marker, unchecked((long)value));
    public static ResourceValue From(float value) => new(FloatMarker, BitConverter.SingleToInt32Bits(value));
    public static ResourceValue From(double value) => new(DoubleMarker, BitConverter.DoubleToInt64Bits(value));
    public static ResourceValue From(decimal value) => new(value);
    public static ResourceValue From(ResourceObject? value) => new(value);
    public static ResourceValue From(ResourceArray? value) => new(value);
    public static ResourceValue From(ResourceItems value) => new(value);

    /// <summary>Copies the node, so changing it after Add does not change the resource (the original M21 behaviour).</summary>
    public static ResourceValue Copy(JsonNode? value) => new(value?.DeepClone());

    /// <summary>Takes a node the resource owns, such as the result of Resolve or a merged tree.</summary>
    public static ResourceValue Own(JsonNode? value) => new(value);

    public bool ContainsKey(string key) => _ref switch
    {
        ResourceObject obj => obj.ContainsKey(key),
        JsonObject obj => obj.ContainsKey(key),
        _ => false
    };

    /// <summary>Writes the properties of an object value without its braces.</summary>
    public void WriteProperties(Utf8JsonWriter writer)
    {
        if (_ref is ResourceObject obj)
        {
            obj.WriteEntriesTo(writer);
            return;
        }
        foreach (var (key, value) in (JsonObject)_ref!)
        {
            writer.WritePropertyName(key);
            WriteNode(writer, value);
        }
    }

    internal static void WriteNode(Utf8JsonWriter writer, JsonNode? node)
    {
        if (node is null) writer.WriteNullValue();
        else node.WriteTo(writer);
    }

    public void WriteProperty(Utf8JsonWriter writer, string key)
    {
        if (!PropertyNameCache.TryGet(key, out var name))
        {
            writer.WritePropertyName(key);
            WriteValue(writer);
            return;
        }

        var r = _ref;
        if (r is string s)
        {
            writer.WriteString(name, s);
            return;
        }
        if (r is null)
        {
            writer.WriteNull(name);
            return;
        }
        if (ReferenceEquals(r, Int32Marker))
        {
            writer.WriteNumber(name, (int)_bits);
            return;
        }
        if (ReferenceEquals(r, BoolMarker))
        {
            writer.WriteBoolean(name, _bits != 0);
            return;
        }
        if (ReferenceEquals(r, Int64Marker))
        {
            writer.WriteNumber(name, _bits);
            return;
        }
        if (ReferenceEquals(r, DoubleMarker))
        {
            writer.WriteNumber(name, BitConverter.Int64BitsToDouble(_bits));
            return;
        }
        if (ReferenceEquals(r, UInt64Marker))
        {
            writer.WriteNumber(name, unchecked((ulong)_bits));
            return;
        }
        if (ReferenceEquals(r, FloatMarker))
        {
            writer.WriteNumber(name, BitConverter.Int32BitsToSingle((int)_bits));
            return;
        }
        if (r is decimal d)
        {
            writer.WriteNumber(name, d);
            return;
        }

        writer.WritePropertyName(name);
        WriteComplex(writer, r);
    }

    public void WriteValue(Utf8JsonWriter writer)
    {
        var r = _ref;
        if (r is null)
        {
            writer.WriteNullValue();
            return;
        }
        if (r is string s)
        {
            writer.WriteStringValue(s);
            return;
        }
        if (ReferenceEquals(r, Int32Marker))
        {
            writer.WriteNumberValue((int)_bits);
            return;
        }
        if (ReferenceEquals(r, Int64Marker))
        {
            writer.WriteNumberValue(_bits);
            return;
        }
        if (ReferenceEquals(r, BoolMarker))
        {
            writer.WriteBooleanValue(_bits != 0);
            return;
        }
        if (ReferenceEquals(r, DoubleMarker))
        {
            writer.WriteNumberValue(BitConverter.Int64BitsToDouble(_bits));
            return;
        }
        if (ReferenceEquals(r, UInt64Marker))
        {
            writer.WriteNumberValue(unchecked((ulong)_bits));
            return;
        }
        if (ReferenceEquals(r, FloatMarker))
        {
            writer.WriteNumberValue(BitConverter.Int32BitsToSingle((int)_bits));
            return;
        }
        if (r is decimal d)
        {
            writer.WriteNumberValue(d);
            return;
        }

        WriteComplex(writer, r);
    }

    private static void WriteComplex(Utf8JsonWriter writer, object reference)
    {
        if (reference is ResourceObject obj)
            obj.WriteTo(writer);
        else if (reference is ResourceItems items)
            items.WriteTo(writer);
        else if (reference is ResourceArray arr)
            arr.WriteTo(writer);
        else
            ((JsonNode)reference).WriteTo(writer);
    }

    public JsonNode? ToJsonNode()
    {
        var r = _ref;
        if (r is null) return null;
        if (r is string s) return JsonValue.Create(s);
        if (ReferenceEquals(r, Int32Marker)) return JsonValue.Create((int)_bits);
        if (ReferenceEquals(r, Int64Marker)) return JsonValue.Create(_bits);
        if (ReferenceEquals(r, BoolMarker)) return JsonValue.Create(_bits != 0);
        if (ReferenceEquals(r, DoubleMarker)) return JsonValue.Create(BitConverter.Int64BitsToDouble(_bits));
        if (ReferenceEquals(r, UInt64Marker)) return JsonValue.Create(unchecked((ulong)_bits));
        if (ReferenceEquals(r, FloatMarker)) return JsonValue.Create(BitConverter.Int32BitsToSingle((int)_bits));
        if (r is decimal d) return JsonValue.Create(d);
        if (r is ResourceObject obj) return obj.ToJson();
        if (r is ResourceItems items) return items.ToJson();
        if (r is ResourceArray arr) return arr.ToJson();
        return ((JsonNode)r).DeepClone();
    }
}

/// <summary>Conditional fields distinguish an omitted value from a JSON null.</summary>
/// <remarks>
/// A JsonNode value is copied when it is added, so later changes to it do not show. A nested ResourceObject or
/// ResourceArray is kept by reference: finish it before the response is returned.
/// </remarks>
public sealed class ResourceObject
{
    private const int InlineCapacity = 5;

    internal struct Entry(string key, ResourceValue value)
    {
        public string Key = key;
        public ResourceValue Value = value;
    }

    [InlineArray(InlineCapacity)]
    private struct InlineEntries
    {
        private Entry _first;
    }

    private sealed class IndexedOverflow(Entry[] entries, Dictionary<string, int> index)
    {
        public Entry[] Entries = entries;
        public readonly Dictionary<string, int> Index = index;
    }

    private InlineEntries _inline;
    // Null for <= InlineCapacity entries, Entry[] for InlineCapacity+1..16, or IndexedOverflow for > 16.
    private object? _overflow;
    private int _count;

    internal JsonObject Fields => ToJson();

    private Entry[]? GetOverflowEntries()
        => _overflow is Entry[] arr ? arr : (_overflow as IndexedOverflow)?.Entries;

    /// <summary>A detached snapshot suitable for nesting in any JSON object or array.</summary>
    public JsonObject ToJson()
    {
        var obj = new JsonObject();
        var count = _count;
        var inlineCount = Math.Min(count, InlineCapacity);
        for (var i = 0; i < inlineCount; i++)
        {
            ref var entry = ref _inline[i];
            obj[entry.Key] = entry.Value.ToJsonNode();
        }
        if (count > InlineCapacity)
        {
            var overflow = GetOverflowEntries()!;
            var extra = count - InlineCapacity;
            for (var i = 0; i < extra; i++)
                obj[overflow[i].Key] = overflow[i].Value.ToJsonNode();
        }
        return obj;
    }

    internal bool ContainsKey(string key)
    {
        if (_overflow is IndexedOverflow indexed)
            return indexed.Index.ContainsKey(key);
        var count = _count;
        var inlineCount = Math.Min(count, InlineCapacity);
        for (var i = 0; i < inlineCount; i++)
            if (string.Equals(_inline[i].Key, key, StringComparison.Ordinal))
                return true;
        if (count > InlineCapacity)
        {
            var overflow = (Entry[])_overflow!;
            var extra = count - InlineCapacity;
            for (var i = 0; i < extra; i++)
                if (string.Equals(overflow[i].Key, key, StringComparison.Ordinal))
                    return true;
        }
        return false;
    }

    internal void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        WriteEntriesTo(writer);
        writer.WriteEndObject();
    }

    internal void WriteEntriesTo(Utf8JsonWriter writer)
    {
        var count = _count;
        var inlineCount = Math.Min(count, InlineCapacity);
        for (var i = 0; i < inlineCount; i++)
        {
            ref var entry = ref _inline[i];
            entry.Value.WriteProperty(writer, entry.Key);
        }
        if (count > InlineCapacity)
        {
            var overflow = GetOverflowEntries()!;
            var extra = count - InlineCapacity;
            for (var i = 0; i < extra; i++)
                overflow[i].Value.WriteProperty(writer, overflow[i].Key);
        }
    }

    private ResourceObject SetEntry(string key, ResourceValue value)
    {
        var count = _count;
        if (_overflow is IndexedOverflow indexed)
        {
            if (indexed.Index.TryGetValue(key, out var existing))
            {
                if (existing < InlineCapacity)
                    _inline[existing].Value = value;
                else
                    indexed.Entries[existing - InlineCapacity].Value = value;
                return this;
            }
        }
        else
        {
            var inlineCount = Math.Min(count, InlineCapacity);
            for (var i = 0; i < inlineCount; i++)
            {
                ref var entry = ref _inline[i];
                if (string.Equals(entry.Key, key, StringComparison.Ordinal))
                {
                    entry.Value = value;
                    return this;
                }
            }
            if (count > InlineCapacity)
            {
                var overflow = (Entry[])_overflow!;
                var extra = count - InlineCapacity;
                for (var i = 0; i < extra; i++)
                {
                    if (string.Equals(overflow[i].Key, key, StringComparison.Ordinal))
                    {
                        overflow[i].Value = value;
                        return this;
                    }
                }
            }
        }

        if (count < InlineCapacity)
        {
            _inline[count] = new Entry(key, value);
            _count = count + 1;
            return this;
        }

        AddOverflowEntry(key, value, count);
        return this;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AddOverflowEntry(string key, ResourceValue value, int count)
    {
        var extraIndex = count - InlineCapacity;
        if (_overflow is IndexedOverflow indexed)
        {
            if (extraIndex == indexed.Entries.Length)
                Array.Resize(ref indexed.Entries, indexed.Entries.Length * 2);
            indexed.Entries[extraIndex] = new Entry(key, value);
            indexed.Index[key] = count;
            _count = count + 1;
            return;
        }

        var entries = (Entry[]?)_overflow;
        if (entries is null)
        {
            entries = new Entry[4];
            _overflow = entries;
        }
        else if (extraIndex == entries.Length)
        {
            Array.Resize(ref entries, entries.Length * 2);
            _overflow = entries;
        }

        entries[extraIndex] = new Entry(key, value);
        _count = count + 1;

        if (_count > 16)
        {
            var index = new Dictionary<string, int>(_count * 2, StringComparer.Ordinal);
            for (var i = 0; i < InlineCapacity; i++)
                index[_inline[i].Key] = i;
            var extraCount = _count - InlineCapacity;
            for (var i = 0; i < extraCount; i++)
                index[entries[i].Key] = InlineCapacity + i;
            _overflow = new IndexedOverflow(entries, index);
        }
    }

    // string? wins over the other reference and nullable overloads, so Add("key", null) still compiles.
    [OverloadResolutionPriority(1)]
    public ResourceObject Add(string key, string? value) => SetEntry(key, ResourceValue.From(value));
    public ResourceObject Add(string key, char value) => SetEntry(key, ResourceValue.From(value));
    public ResourceObject Add(string key, char? value) => SetEntry(key, value.HasValue ? ResourceValue.From(value.Value) : ResourceValue.Null);
    public ResourceObject Add(string key, bool value) => SetEntry(key, ResourceValue.From(value));
    public ResourceObject Add(string key, bool? value) => SetEntry(key, value.HasValue ? ResourceValue.From(value.Value) : ResourceValue.Null);
    public ResourceObject Add(string key, int value) => SetEntry(key, ResourceValue.From(value));
    public ResourceObject Add(string key, int? value) => SetEntry(key, value.HasValue ? ResourceValue.From(value.Value) : ResourceValue.Null);
    public ResourceObject Add(string key, long value) => SetEntry(key, ResourceValue.From(value));
    public ResourceObject Add(string key, long? value) => SetEntry(key, value.HasValue ? ResourceValue.From(value.Value) : ResourceValue.Null);
    public ResourceObject Add(string key, ulong value) => SetEntry(key, ResourceValue.From(value));
    public ResourceObject Add(string key, ulong? value) => SetEntry(key, value.HasValue ? ResourceValue.From(value.Value) : ResourceValue.Null);
    public ResourceObject Add(string key, float value) => SetEntry(key, ResourceValue.From(value));
    public ResourceObject Add(string key, float? value) => SetEntry(key, value.HasValue ? ResourceValue.From(value.Value) : ResourceValue.Null);
    public ResourceObject Add(string key, double value) => SetEntry(key, ResourceValue.From(value));
    public ResourceObject Add(string key, double? value) => SetEntry(key, value.HasValue ? ResourceValue.From(value.Value) : ResourceValue.Null);
    public ResourceObject Add(string key, decimal value) => SetEntry(key, ResourceValue.From(value));
    public ResourceObject Add(string key, decimal? value) => SetEntry(key, value.HasValue ? ResourceValue.From(value.Value) : ResourceValue.Null);
    public ResourceObject Add(string key, ResourceObject? value) => SetEntry(key, ResourceValue.From(value));
    public ResourceObject Add(string key, ResourceArray? value) => SetEntry(key, ResourceValue.From(value));
    public ResourceObject Add(string key, JsonNode? value) => SetEntry(key, ResourceValue.Copy(value));

    [OverloadResolutionPriority(1)]
    public ResourceObject When(string key, bool condition, Func<string?> value, Func<string?>? otherwise = null)
        => condition ? Add(key, value()) : otherwise == null ? this : Add(key, otherwise());
    public ResourceObject When(string key, bool condition, Func<char> value, Func<char>? otherwise = null)
        => condition ? Add(key, value()) : otherwise == null ? this : Add(key, otherwise());
    public ResourceObject When(string key, bool condition, Func<bool> value, Func<bool>? otherwise = null)
        => condition ? Add(key, value()) : otherwise == null ? this : Add(key, otherwise());
    public ResourceObject When(string key, bool condition, Func<int> value, Func<int>? otherwise = null)
        => condition ? Add(key, value()) : otherwise == null ? this : Add(key, otherwise());
    public ResourceObject When(string key, bool condition, Func<long> value, Func<long>? otherwise = null)
        => condition ? Add(key, value()) : otherwise == null ? this : Add(key, otherwise());
    public ResourceObject When(string key, bool condition, Func<ulong> value, Func<ulong>? otherwise = null)
        => condition ? Add(key, value()) : otherwise == null ? this : Add(key, otherwise());
    public ResourceObject When(string key, bool condition, Func<float> value, Func<float>? otherwise = null)
        => condition ? Add(key, value()) : otherwise == null ? this : Add(key, otherwise());
    public ResourceObject When(string key, bool condition, Func<double> value, Func<double>? otherwise = null)
        => condition ? Add(key, value()) : otherwise == null ? this : Add(key, otherwise());
    public ResourceObject When(string key, bool condition, Func<decimal> value, Func<decimal>? otherwise = null)
        => condition ? Add(key, value()) : otherwise == null ? this : Add(key, otherwise());
    public ResourceObject When(string key, bool condition, Func<ResourceObject?> value, Func<ResourceObject?>? otherwise = null)
        => condition ? Add(key, value()) : otherwise == null ? this : Add(key, otherwise());
    public ResourceObject When(string key, bool condition, Func<ResourceArray?> value, Func<ResourceArray?>? otherwise = null)
        => condition ? Add(key, value()) : otherwise == null ? this : Add(key, otherwise());
    public ResourceObject When(string key, bool condition, Func<JsonNode?> value, Func<JsonNode?>? otherwise = null)
        => condition ? Add(key, value()) : otherwise == null ? this : Add(key, otherwise());

    [OverloadResolutionPriority(1)]
    public ResourceObject When(string key, bool condition, string? value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, char value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, char? value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, bool value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, bool? value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, int value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, int? value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, long value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, long? value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, ulong value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, ulong? value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, float value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, float? value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, double value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, double? value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, decimal value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, decimal? value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, ResourceObject? value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, ResourceArray? value)
        => condition ? Add(key, value) : this;
    public ResourceObject When(string key, bool condition, JsonNode? value)
        => condition ? Add(key, value) : this;

    [OverloadResolutionPriority(1)]
    public ResourceObject WhenLoaded(string key, bool loaded, Func<string?> value)
        => When(key, loaded, value);
    public ResourceObject WhenLoaded(string key, bool loaded, Func<ResourceObject?> value)
        => When(key, loaded, value);
    public ResourceObject WhenLoaded(string key, bool loaded, Func<ResourceArray?> value)
        => When(key, loaded, value);
    public ResourceObject WhenLoaded(string key, bool loaded, Func<JsonNode?> value)
        => When(key, loaded, value);

    public ResourceObject WhenCounted(string key, int? count)
        => count.HasValue ? Add(key, count.Value) : this;

    [OverloadResolutionPriority(1)]
    public ResourceObject WhenNotNull(string key, string? value)
        => value != null ? Add(key, value) : this;
    public ResourceObject WhenNotNull(string key, char? value)
        => value.HasValue ? Add(key, value.Value) : this;
    public ResourceObject WhenNotNull(string key, bool? value)
        => value.HasValue ? Add(key, value.Value) : this;
    public ResourceObject WhenNotNull(string key, int? value)
        => value.HasValue ? Add(key, value.Value) : this;
    public ResourceObject WhenNotNull(string key, long? value)
        => value.HasValue ? Add(key, value.Value) : this;
    public ResourceObject WhenNotNull(string key, ulong? value)
        => value.HasValue ? Add(key, value.Value) : this;
    public ResourceObject WhenNotNull(string key, float? value)
        => value.HasValue ? Add(key, value.Value) : this;
    public ResourceObject WhenNotNull(string key, double? value)
        => value.HasValue ? Add(key, value.Value) : this;
    public ResourceObject WhenNotNull(string key, decimal? value)
        => value.HasValue ? Add(key, value.Value) : this;
    public ResourceObject WhenNotNull(string key, ResourceObject? value)
        => value != null ? Add(key, value) : this;
    public ResourceObject WhenNotNull(string key, ResourceArray? value)
        => value != null ? Add(key, value) : this;
    public ResourceObject WhenNotNull(string key, JsonNode? value)
        => value != null ? Add(key, value) : this;

    public ResourceObject MergeWhen(bool condition, Func<ResourceObject> fields)
    {
        if (condition)
        {
            var merged = fields();
            var count = merged._count;
            var inlineCount = Math.Min(count, InlineCapacity);
            for (var i = 0; i < inlineCount; i++)
            {
                ref var entry = ref merged._inline[i];
                SetEntry(entry.Key, entry.Value);
            }
            if (count > InlineCapacity)
            {
                var overflow = merged.GetOverflowEntries()!;
                var extra = count - InlineCapacity;
                for (var i = 0; i < extra; i++)
                    SetEntry(overflow[i].Key, overflow[i].Value);
            }
        }
        return this;
    }
}

/// <summary>Missing entries are omitted before indexing, so a list always has contiguous indices.</summary>
/// <remarks>As in <see cref="ResourceObject"/>, a JsonNode is copied when added and a nested resource object or array is kept.</remarks>
public sealed class ResourceArray
{
    private ResourceValue[]? _items;
    private int _count;

    public ResourceArray() { }

    internal ResourceArray(int capacity)
    {
        if (capacity > 0)
            _items = new ResourceValue[capacity];
    }

    internal void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartArray();
        var items = _items;
        var count = _count;
        for (var i = 0; i < count; i++)
            items![i].WriteValue(writer);
        writer.WriteEndArray();
    }

    internal ResourceArray AddValue(ResourceValue value)
    {
        if (_items is null || _count == _items.Length)
            Array.Resize(ref _items, _items is null ? 8 : _items.Length * 2);
        _items[_count++] = value;
        return this;
    }

    [OverloadResolutionPriority(1)]
    public ResourceArray Add(string? value) => AddValue(ResourceValue.From(value));
    public ResourceArray Add(char value) => AddValue(ResourceValue.From(value));
    public ResourceArray Add(char? value) => AddValue(value.HasValue ? ResourceValue.From(value.Value) : ResourceValue.Null);
    public ResourceArray Add(bool value) => AddValue(ResourceValue.From(value));
    public ResourceArray Add(bool? value) => AddValue(value.HasValue ? ResourceValue.From(value.Value) : ResourceValue.Null);
    public ResourceArray Add(int value) => AddValue(ResourceValue.From(value));
    public ResourceArray Add(int? value) => AddValue(value.HasValue ? ResourceValue.From(value.Value) : ResourceValue.Null);
    public ResourceArray Add(long value) => AddValue(ResourceValue.From(value));
    public ResourceArray Add(long? value) => AddValue(value.HasValue ? ResourceValue.From(value.Value) : ResourceValue.Null);
    public ResourceArray Add(ulong value) => AddValue(ResourceValue.From(value));
    public ResourceArray Add(ulong? value) => AddValue(value.HasValue ? ResourceValue.From(value.Value) : ResourceValue.Null);
    public ResourceArray Add(float value) => AddValue(ResourceValue.From(value));
    public ResourceArray Add(float? value) => AddValue(value.HasValue ? ResourceValue.From(value.Value) : ResourceValue.Null);
    public ResourceArray Add(double value) => AddValue(ResourceValue.From(value));
    public ResourceArray Add(double? value) => AddValue(value.HasValue ? ResourceValue.From(value.Value) : ResourceValue.Null);
    public ResourceArray Add(decimal value) => AddValue(ResourceValue.From(value));
    public ResourceArray Add(decimal? value) => AddValue(value.HasValue ? ResourceValue.From(value.Value) : ResourceValue.Null);
    public ResourceArray Add(ResourceObject? value) => AddValue(ResourceValue.From(value));
    public ResourceArray Add(ResourceArray? value) => AddValue(ResourceValue.From(value));
    public ResourceArray Add(JsonNode? value) => AddValue(ResourceValue.Copy(value));

    [OverloadResolutionPriority(1)]
    public ResourceArray When(bool condition, Func<string?> value, Func<string?>? otherwise = null)
        => condition ? Add(value()) : otherwise == null ? this : Add(otherwise());
    public ResourceArray When(bool condition, Func<char> value, Func<char>? otherwise = null)
        => condition ? Add(value()) : otherwise == null ? this : Add(otherwise());
    public ResourceArray When(bool condition, Func<bool> value, Func<bool>? otherwise = null)
        => condition ? Add(value()) : otherwise == null ? this : Add(otherwise());
    public ResourceArray When(bool condition, Func<int> value, Func<int>? otherwise = null)
        => condition ? Add(value()) : otherwise == null ? this : Add(otherwise());
    public ResourceArray When(bool condition, Func<long> value, Func<long>? otherwise = null)
        => condition ? Add(value()) : otherwise == null ? this : Add(otherwise());
    public ResourceArray When(bool condition, Func<ulong> value, Func<ulong>? otherwise = null)
        => condition ? Add(value()) : otherwise == null ? this : Add(otherwise());
    public ResourceArray When(bool condition, Func<float> value, Func<float>? otherwise = null)
        => condition ? Add(value()) : otherwise == null ? this : Add(otherwise());
    public ResourceArray When(bool condition, Func<double> value, Func<double>? otherwise = null)
        => condition ? Add(value()) : otherwise == null ? this : Add(otherwise());
    public ResourceArray When(bool condition, Func<decimal> value, Func<decimal>? otherwise = null)
        => condition ? Add(value()) : otherwise == null ? this : Add(otherwise());
    public ResourceArray When(bool condition, Func<ResourceObject?> value, Func<ResourceObject?>? otherwise = null)
        => condition ? Add(value()) : otherwise == null ? this : Add(otherwise());
    public ResourceArray When(bool condition, Func<ResourceArray?> value, Func<ResourceArray?>? otherwise = null)
        => condition ? Add(value()) : otherwise == null ? this : Add(otherwise());
    public ResourceArray When(bool condition, Func<JsonNode?> value, Func<JsonNode?>? otherwise = null)
        => condition ? Add(value()) : otherwise == null ? this : Add(otherwise());

    public ResourceArray MergeWhen(bool condition, Func<ResourceArray> values)
    {
        if (condition)
        {
            var merged = values();
            var items = merged._items;
            var count = merged._count;
            for (var i = 0; i < count; i++)
                AddValue(items![i]);
        }
        return this;
    }

    public JsonArray ToJson()
    {
        var arr = new JsonArray();
        var items = _items;
        var count = _count;
        for (var i = 0; i < count; i++)
            arr.Add(items![i].ToJsonNode());
        return arr;
    }
}

/// <summary>
/// A resource shaped when <see cref="JsonResource.ToResponse"/> ran: the data, the wrapping key and the merged
/// top-level metadata. Writing it runs no application code, so it can be written later, more than once, on any thread.
/// </summary>
internal sealed class ResourcePayload
{
    private sealed class NullBufferWriter : IBufferWriter<byte>
    {
        public static readonly NullBufferWriter Instance = new();
        public void Advance(int count) { }
        public Memory<byte> GetMemory(int sizeHint = 0) => Memory<byte>.Empty;
        public Span<byte> GetSpan(int sizeHint = 0) => Span<byte>.Empty;
    }

    // Writing is synchronous, so a thread's writer is never shared. A nested write on the same thread takes a new one.
    [ThreadStatic] private static Utf8JsonWriter? t_writer;

    private readonly ResourceValue _data;
    private readonly string? _wrapKey;
    private readonly JsonObject? _extras;
    private JsonNode? _node;

    internal ResourcePayload(ResourceValue data, string? wrapKey, JsonObject? extras)
    {
        _data = data;
        _wrapKey = wrapKey;
        _extras = extras;
    }

    public void WriteTo(IBufferWriter<byte> output)
    {
        var writer = t_writer;
        if (writer is null)
            writer = new Utf8JsonWriter(output);
        else
        {
            t_writer = null;
            writer.Reset(output);
        }

        try
        {
            WriteTo(writer);
            writer.Flush();
        }
        finally
        {
            // Point the cached writer at a sink, so it does not keep the response's pipe alive.
            writer.Reset(NullBufferWriter.Instance);
            t_writer = writer;
        }
    }

    internal void WriteTo(Utf8JsonWriter writer)
    {
        if (_wrapKey is null && _extras is null)
        {
            _data.WriteValue(writer);
            return;
        }

        writer.WriteStartObject();
        if (_wrapKey is not null)
        {
            if (ReferenceEquals(_wrapKey, "data"))
                writer.WritePropertyName(PropertyNameCache.DataKey);
            else if (PropertyNameCache.TryGet(_wrapKey, out var encodedWrap))
                writer.WritePropertyName(encodedWrap);
            else
                writer.WritePropertyName(_wrapKey);
            _data.WriteValue(writer);
        }
        else
            _data.WriteProperties(writer);

        if (_extras is not null)
        {
            foreach (var (key, value) in _extras)
            {
                if (PropertyNameCache.TryGet(key, out var encodedKey))
                    writer.WritePropertyName(encodedKey);
                else
                    writer.WritePropertyName(key);
                ResourceValue.WriteNode(writer, value);
            }
        }
        writer.WriteEndObject();
    }

    /// <summary>The body as a JsonNode, built on first use, for <see cref="Response.JsonPayload"/>.</summary>
    public JsonNode? ToJsonNode() => _node ??= BuildNode();

    private JsonNode? BuildNode()
    {
        var data = _data.ToJsonNode();
        if (_wrapKey is null && _extras is null)
            return data;
        var result = _wrapKey is null ? (JsonObject)data! : new JsonObject { [_wrapKey] = data };
        if (_extras is not null)
            foreach (var (key, value) in _extras)
                result[key] = value?.DeepClone();
        return result;
    }
}

/// <summary>
/// Backing storage for a shaped <see cref="ResourceCollection"/>: holds 8-byte item references
/// (<see cref="ResourceObject"/>, <see cref="ResourceItems"/>, <see cref="ResourceArray"/>, <see cref="JsonNode"/>, or null)
/// instead of 16-byte <see cref="ResourceValue"/> entries.
/// </summary>
internal sealed class ResourceItems(object?[] items, int count)
{
    public void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartArray();
        var arr = items;
        var n = count;
        for (var i = 0; i < n; i++)
        {
            var item = arr[i];
            if (item is ResourceObject obj)
                obj.WriteTo(writer);
            else if (item is null)
                writer.WriteNullValue();
            else if (item is ResourceItems nested)
                nested.WriteTo(writer);
            else if (item is ResourceArray list)
                list.WriteTo(writer);
            else
                ((JsonNode)item).WriteTo(writer);
        }
        writer.WriteEndArray();
    }

    public JsonArray ToJson()
    {
        var result = new JsonArray();
        var arr = items;
        var n = count;
        for (var i = 0; i < n; i++)
        {
            var item = arr[i];
            result.Add(item switch
            {
                ResourceObject obj => obj.ToJson(),
                null => null,
                ResourceItems nested => nested.ToJson(),
                ResourceArray list => list.ToJson(),
                _ => ((JsonNode)item).DeepClone()
            });
        }
        return result;
    }
}

public abstract class JsonResource
{
    private sealed class CustomOptions(string? wrap, JsonObject? additional)
    {
        public string? Wrap = wrap;
        public JsonObject? Additional = additional;
    }

    private static readonly object NoWrapSentinel = new();

    // Null means default wrap ("data") and no additional fields, keeping JsonResource<T> at 32 bytes.
    private object? _options;

    public JsonResource Wrap(string key)
    {
        var wrap = key is null ? NoWrapSentinel : (object)key;
        if (_options is null or string || ReferenceEquals(_options, NoWrapSentinel))
            _options = wrap;
        else if (_options is JsonObject additional)
            _options = new CustomOptions(key, additional);
        else
            ((CustomOptions)_options).Wrap = key;
        return this;
    }

    public JsonResource WithoutWrapping()
    {
        if (_options is null or string || ReferenceEquals(_options, NoWrapSentinel))
            _options = NoWrapSentinel;
        else if (_options is JsonObject additional)
            _options = new CustomOptions(null, additional);
        else
            ((CustomOptions)_options).Wrap = null;
        return this;
    }

    public JsonResource Additional(JsonObject fields)
    {
        if (_options is null or JsonObject)
            _options = fields;
        else if (_options is string wrap)
            _options = new CustomOptions(wrap, fields);
        else if (ReferenceEquals(_options, NoWrapSentinel))
            _options = new CustomOptions(null, fields);
        else
            ((CustomOptions)_options).Additional = fields;
        return this;
    }

    protected virtual JsonObject? With(Request request) => null;

    // M23: the links and meta of a paginated collection; null for everything else.
    private protected virtual JsonObject? PaginationInformationFor(Request request) => null;
    protected virtual Response WithResponse(Request request, Response response) => response;
    public abstract JsonNode Resolve(Request request);

    /// <summary>
    /// Shapes the resource now, as Laravel does when a controller returns it: ToArray, With and every lazy value run
    /// here, inside the request's middleware and error handling. The response only writes the result.
    /// </summary>
    public Response ToResponse(Request request)
        => WithResponse(request, Response.JsonResource(Shape(request)));

    /// <summary>The resolved data as a reference object, without a JsonNode tree when the resource can give one.</summary>
    internal virtual object? ResolveObject(Request request) => Resolve(request);

    /// <summary>The resolved data, without a JsonNode tree when the resource can give one.</summary>
    internal virtual ResourceValue ResolveValue(Request request) => ResourceValue.Own(Resolve(request));

    private ResourcePayload Shape(Request request)
    {
        string? wrap;
        JsonObject? additional;
        var opts = _options;
        if (opts is null)
        {
            wrap = "data";
            additional = null;
        }
        else if (opts is string w)
        {
            wrap = w;
            additional = null;
        }
        else if (ReferenceEquals(opts, NoWrapSentinel))
        {
            wrap = null;
            additional = null;
        }
        else if (opts is JsonObject a)
        {
            wrap = "data";
            additional = a;
        }
        else
        {
            var custom = (CustomOptions)opts;
            wrap = custom.Wrap;
            additional = custom.Additional;
        }

        var data = ResolveValue(request);
        var with = With(request);
        // M23: a paginated collection's links and meta come first, then With, then Additional (array_merge_recursive).
        if (PaginationInformationFor(request) is { } pagination)
        {
            Merge(pagination, with);
            with = pagination;
        }
        var hasExtra = with is { Count: > 0 } || additional is { Count: > 0 };
        var shouldWrap = (wrap != null && !data.ContainsKey(wrap)) || (wrap == null && hasExtra);
        var wrapKey = shouldWrap ? wrap ?? "data" : null;
        if (!hasExtra)
            return new ResourcePayload(data, wrapKey, null);

        // Metadata goes into an outer object: the wrapper, or the data object that already holds the wrap key.
        if (!Collides(with, data, wrapKey) && !Collides(additional, data, wrapKey))
        {
            // No metadata key is in the outer object, so merging into an empty object and writing it after the data
            // gives the same keys, order and values as merging into the outer object.
            var extras = new JsonObject();
            Merge(extras, with);
            Merge(extras, additional);
            return new ResourcePayload(data, wrapKey, extras);
        }

        var result = data.ToJsonNode();
        if (wrapKey is not null)
            result = new JsonObject { [wrapKey] = result };
        var target = (JsonObject)result!;
        Merge(target, with);
        Merge(target, additional);
        return new ResourcePayload(ResourceValue.Own(target), null, null);
    }

    private static bool Collides(JsonObject? extra, ResourceValue data, string? wrapKey)
    {
        if (extra is null or { Count: 0 }) return false;
        foreach (var (key, _) in extra)
            if (wrapKey is not null ? string.Equals(key, wrapKey, StringComparison.Ordinal) : data.ContainsKey(key))
                return true;
        return false;
    }

    // The original M21 merge, kept as it was: objects merge key by key, any other clash makes a list.
    private static void Merge(JsonObject target, JsonObject? extra)
    {
        if (extra == null) return;
        foreach (var (key, value) in extra)
        {
            if (!target.TryGetPropertyValue(key, out var current)) target[key] = value?.DeepClone();
            else if (current is JsonObject nested && value is JsonObject more) Merge(nested, more);
            else
            {
                var array = current is JsonArray items ? (JsonArray)items.DeepClone() : new JsonArray(current?.DeepClone());
                if (value is JsonArray list)
                    foreach (var item in list) array.Add(item?.DeepClone());
                else array.Add(value?.DeepClone());
                target[key] = array;
            }
        }
    }
}

/// <summary>Override ToArray to shape the model. Resolve is sealed: the response writes ToArray's fields directly.</summary>
public abstract class JsonResource<T>(T model) : JsonResource
{
    protected T Model => model;
    protected abstract ResourceObject ToArray(Request request);
    public sealed override JsonNode Resolve(Request request) => ToArray(request).ToJson();
    internal sealed override object? ResolveObject(Request request) => ToArray(request);
    internal sealed override ResourceValue ResolveValue(Request request) => ResourceValue.From(ToArray(request));
}

/// <summary>
/// Override With to attach collection metadata, including pagination links when available. Resolve is sealed: to
/// shape the list some other way, derive from <see cref="JsonResource"/>.
/// </summary>
public class ResourceCollection(IEnumerable<JsonResource> items) : JsonResource
{
    private readonly Pagination.PaginatorBase? _paginator;
    private bool _preserveQuery;
    private IEnumerable<KeyValuePair<string, object?>>? _queryParameters;

    /// <summary>
    /// M23: a collection of one page of a paginator (Laravel's <c>PostResource::collection($posts-&gt;paginate())</c>):
    /// the response adds Laravel's <c>links</c> (<c>first</c>, <c>last</c>, <c>prev</c>, <c>next</c>) and <c>meta</c>
    /// (the paginator's other fields) after <c>data</c>.
    /// </summary>
    public ResourceCollection(Pagination.PaginatorBase paginator, IEnumerable<JsonResource> items) : this(items)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
    }

    /// <summary>A paginated collection with each item of <paramref name="paginator"/> made a resource by <paramref name="resource"/>.</summary>
    public static ResourceCollection For<T, TPaginator>(Pagination.AbstractPaginator<T, TPaginator> paginator, Func<T, JsonResource> resource)
        where TPaginator : Pagination.AbstractPaginator<T, TPaginator>
    {
        ArgumentNullException.ThrowIfNull(paginator);
        ArgumentNullException.ThrowIfNull(resource);
        var items = new JsonResource[paginator.Count];
        for (var i = 0; i < items.Length; i++)
            items[i] = resource(paginator[i]);
        return new ResourceCollection(paginator, items);
    }

    /// <summary>The paginator of a paginated collection, or null.</summary>
    public Pagination.IPaginator? Paginator => _paginator;

    /// <summary>Adds the request's whole query string to the pagination links (<c>preserveQuery()</c>).</summary>
    public ResourceCollection PreserveQuery()
    {
        _preserveQuery = true;
        return this;
    }

    /// <summary>Adds <paramref name="query"/> to the pagination links (<c>withQuery()</c>).</summary>
    public ResourceCollection WithQuery(IEnumerable<KeyValuePair<string, object?>> query)
    {
        _preserveQuery = false;
        _queryParameters = query ?? throw new ArgumentNullException(nameof(query));
        return this;
    }

    /// <summary>
    /// Customizes the <c>links</c> and <c>meta</c> of a paginated collection (Laravel's
    /// <c>paginationInformation($request, $paginated, $default)</c>). <paramref name="paginated"/> is the paginator's
    /// JSON without <c>data</c>; return <paramref name="default"/>, changed or not, or a new object.
    /// </summary>
    protected virtual JsonObject PaginationInformation(Request request, JsonObject paginated, JsonObject @default) => @default;

    private protected sealed override JsonObject? PaginationInformationFor(Request request)
    {
        if (_paginator is null)
            return null;
        // Laravel appends the query to the paginator itself; here a resolve leaves the paginator as it was, so
        // resolving the collection twice (or for two requests) does not add the query twice.
        var paginated = _preserveQuery
            ? _paginator.ToPaginationArrayWithQuery(Pagination.Paginator.ResolveQueryString(request))
            : _queryParameters is not null
                ? _paginator.ToPaginationArrayWithQuery(_queryParameters)
                : _paginator.ToPaginationArray();
        var links = new JsonObject
        {
            ["first"] = paginated["first_page_url"]?.DeepClone(),
            ["last"] = paginated["last_page_url"]?.DeepClone(),
            ["prev"] = paginated["prev_page_url"]?.DeepClone(),
            ["next"] = paginated["next_page_url"]?.DeepClone(),
        };
        var meta = new JsonObject();
        foreach (var (key, value) in paginated)
        {
            if (key is not ("first_page_url" or "last_page_url" or "prev_page_url" or "next_page_url"))
                meta[key] = value?.DeepClone();
        }
        return PaginationInformation(request, paginated, new JsonObject { ["links"] = links, ["meta"] = meta });
    }

    public sealed override JsonNode Resolve(Request request)
        => new JsonArray(items.Select(item => item.Resolve(request)).ToArray());

    internal sealed override object? ResolveObject(Request request) => ResolveItems(request);

    internal sealed override ResourceValue ResolveValue(Request request) => ResourceValue.From(ResolveItems(request));

    private ResourceItems ResolveItems(Request request)
    {
        object?[]? buffer = null;
        var count = 0;
        if (items.TryGetNonEnumeratedCount(out var known) && known > 0)
            buffer = new object?[known];

        foreach (var item in items)
        {
            if (buffer is null)
                buffer = new object?[4];
            else if (count == buffer.Length)
                Array.Resize(ref buffer, buffer.Length < 64 ? buffer.Length * 4 : buffer.Length * 2);
            buffer[count++] = item.ResolveObject(request);
        }
        return new ResourceItems(buffer ?? [], count);
    }
}

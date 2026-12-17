using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LaraNet.Core.Http.Resources;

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
        var r = _ref;
        if (r is null)
        {
            writer.WriteNull(key);
            return;
        }
        if (r is string s)
        {
            writer.WriteString(key, s);
            return;
        }
        if (ReferenceEquals(r, Int32Marker))
        {
            writer.WriteNumber(key, (int)_bits);
            return;
        }
        if (ReferenceEquals(r, Int64Marker))
        {
            writer.WriteNumber(key, _bits);
            return;
        }
        if (ReferenceEquals(r, BoolMarker))
        {
            writer.WriteBoolean(key, _bits != 0);
            return;
        }
        if (ReferenceEquals(r, DoubleMarker))
        {
            writer.WriteNumber(key, BitConverter.Int64BitsToDouble(_bits));
            return;
        }
        if (ReferenceEquals(r, UInt64Marker))
        {
            writer.WriteNumber(key, unchecked((ulong)_bits));
            return;
        }
        if (ReferenceEquals(r, FloatMarker))
        {
            writer.WriteNumber(key, BitConverter.Int32BitsToSingle((int)_bits));
            return;
        }
        if (r is decimal d)
        {
            writer.WriteNumber(key, d);
            return;
        }

        writer.WritePropertyName(key);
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
    internal struct Entry(string key, ResourceValue value)
    {
        public string Key = key;
        public ResourceValue Value = value;
    }

    private Entry[]? _entries;
    private Dictionary<string, int>? _index;
    private int _count;

    internal JsonObject Fields => ToJson();

    /// <summary>A detached snapshot suitable for nesting in any JSON object or array.</summary>
    public JsonObject ToJson()
    {
        var obj = new JsonObject();
        var entries = _entries;
        var count = _count;
        for (var i = 0; i < count; i++)
            obj[entries![i].Key] = entries[i].Value.ToJsonNode();
        return obj;
    }

    internal bool ContainsKey(string key)
    {
        if (_index is not null)
            return _index.ContainsKey(key);
        var entries = _entries;
        var count = _count;
        for (var i = 0; i < count; i++)
            if (string.Equals(entries![i].Key, key, StringComparison.Ordinal))
                return true;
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
        var entries = _entries;
        var count = _count;
        for (var i = 0; i < count; i++)
            entries![i].Value.WriteProperty(writer, entries[i].Key);
    }

    private ResourceObject SetEntry(string key, ResourceValue value)
    {
        if (_index is not null)
        {
            if (_index.TryGetValue(key, out var existing))
            {
                _entries![existing].Value = value;
                return this;
            }
        }
        else
        {
            var entries = _entries;
            var count = _count;
            for (var i = 0; i < count; i++)
            {
                if (string.Equals(entries![i].Key, key, StringComparison.Ordinal))
                {
                    entries[i].Value = value;
                    return this;
                }
            }
        }

        if (_entries is null || _count == _entries.Length)
            Array.Resize(ref _entries, _entries is null ? 8 : _entries.Length * 2);

        var slot = _count++;
        _entries[slot] = new Entry(key, value);
        if (_index is not null)
            _index[key] = slot;
        else if (_count > 16)
        {
            var index = new Dictionary<string, int>(_count * 2, StringComparer.Ordinal);
            for (var i = 0; i < _count; i++)
                index[_entries[i].Key] = i;
            _index = index;
        }
        return this;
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
            var entries = merged._entries;
            var count = merged._count;
            for (var i = 0; i < count; i++)
                SetEntry(entries![i].Key, entries[i].Value);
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
            writer.WritePropertyName(_wrapKey);
            _data.WriteValue(writer);
        }
        else
            _data.WriteProperties(writer);

        if (_extras is not null)
        {
            foreach (var (key, value) in _extras)
            {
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

public abstract class JsonResource
{
    private string? _wrap = "data";
    private JsonObject? _additional;

    public JsonResource Wrap(string key) { _wrap = key; return this; }
    public JsonResource WithoutWrapping() { _wrap = null; return this; }
    public JsonResource Additional(JsonObject fields) { _additional = fields; return this; }
    protected virtual JsonObject? With(Request request) => null;
    protected virtual Response WithResponse(Request request, Response response) => response;
    public abstract JsonNode Resolve(Request request);

    /// <summary>
    /// Shapes the resource now, as Laravel does when a controller returns it: ToArray, With and every lazy value run
    /// here, inside the request's middleware and error handling. The response only writes the result.
    /// </summary>
    public Response ToResponse(Request request)
        => WithResponse(request, Response.JsonResource(Shape(request)));

    /// <summary>The resolved data, without a JsonNode tree when the resource can give one.</summary>
    internal virtual ResourceValue ResolveValue(Request request) => ResourceValue.Own(Resolve(request));

    private ResourcePayload Shape(Request request)
    {
        var data = ResolveValue(request);
        var with = With(request);
        var additional = _additional;
        var hasExtra = with is { Count: > 0 } || additional is { Count: > 0 };
        var shouldWrap = (_wrap != null && !data.ContainsKey(_wrap)) || (_wrap == null && hasExtra);
        var wrapKey = shouldWrap ? _wrap ?? "data" : null;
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
    internal sealed override ResourceValue ResolveValue(Request request) => ResourceValue.From(ToArray(request));
}

/// <summary>
/// Override With to attach collection metadata, including pagination links when available. Resolve is sealed: to
/// shape the list some other way, derive from <see cref="JsonResource"/>.
/// </summary>
public class ResourceCollection(IEnumerable<JsonResource> items) : JsonResource
{
    public sealed override JsonNode Resolve(Request request)
        => new JsonArray(items.Select(item => item.Resolve(request)).ToArray());

    internal sealed override ResourceValue ResolveValue(Request request)
    {
        var list = new ResourceArray(items.TryGetNonEnumeratedCount(out var count) ? count : 0);
        foreach (var item in items)
            list.AddValue(item.ResolveValue(request));
        return ResourceValue.From(list);
    }
}

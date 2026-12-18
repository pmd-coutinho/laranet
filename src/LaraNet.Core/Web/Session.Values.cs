using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace LaraNet.Core.Web;

/// <summary>
/// M25: Laravel's session API beyond strings. A value that is not a string is stored as JSON text through the
/// <see cref="JsonTypeInfo{T}"/> the caller passes (a source-generated context), never with a type-named or
/// polymorphic serializer: reading it back creates only the type the caller asks for. Existing sessions, whose
/// values are strings, read as before.
/// </summary>
public sealed partial class Session
{
    /// <summary>Every value, by key, as stored (typed values as their JSON text).</summary>
    public IReadOnlyDictionary<string, string> All() => _data;

    /// <summary>The values of <paramref name="keys"/> that exist (<c>session()-&gt;only([...])</c>).</summary>
    public IReadOnlyDictionary<string, string> Only(params string[] keys)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (_data.TryGetValue(key, out var value))
                result[key] = value;
        }
        return result;
    }

    /// <summary>Every value except those of <paramref name="keys"/> (<c>session()-&gt;except([...])</c>).</summary>
    public IReadOnlyDictionary<string, string> Except(params string[] keys)
    {
        var skip = new HashSet<string>(keys, StringComparer.Ordinal);
        return _data.Where(pair => !skip.Contains(pair.Key)).ToDictionary(static p => p.Key, static p => p.Value, StringComparer.Ordinal);
    }

    /// <summary>True when every key exists (<c>session()-&gt;exists([...])</c>).</summary>
    public bool Exists(params string[] keys) => keys.All(_data.ContainsKey);

    /// <summary>True when the key does not exist (<c>session()-&gt;missing()</c>).</summary>
    public bool Missing(string key) => !_data.ContainsKey(key);

    /// <summary>The value, or <paramref name="defaultValue"/> when there is none.</summary>
    public string? Get(string key, string? defaultValue) => _data.TryGetValue(key, out var value) ? value : defaultValue;

    /// <summary>Reads and removes a value, or returns <paramref name="defaultValue"/> (<c>session()-&gt;pull($key, $default)</c>).</summary>
    public string? Pull(string key, string? defaultValue) => Pull(key) ?? defaultValue;

    /// <summary>Removes the values (<c>session()-&gt;forget([...])</c>). The CSRF token cannot be forgotten this way.</summary>
    public void Forget(params string[] keys)
    {
        foreach (var key in keys)
            Remove(key);
    }

    /// <summary>
    /// Removes every value (<c>session()-&gt;flush()</c>), keeping the session ID. Laravel's next <c>token()</c> makes a
    /// new CSRF token; here one is made at once.
    /// </summary>
    public void Flush()
    {
        _data.Clear();
        _flashNew.Clear();
        _flashOld.Clear();
        _errors = null;
        _oldInput = null;
        RegenerateToken();
    }

    /// <summary>Stores <paramref name="value"/> as JSON (<c>session()-&gt;put($key, $value)</c> for a non-string value).</summary>
    public void Put<T>(string key, T value, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        Put(key, JsonSerializer.Serialize(value, typeInfo));
    }

    /// <summary>Stores an integer.</summary>
    public void Put(string key, long value) => Put(key, value.ToString(CultureInfo.InvariantCulture));

    /// <summary>Stores a boolean (as JSON <c>true</c> or <c>false</c>).</summary>
    public void Put(string key, bool value) => Put(key, value ? "true" : "false");

    /// <summary>Stores a number.</summary>
    public void Put(string key, double value) => Put(key, JsonSerializer.Serialize(value, SessionJsonContext.Default.Double));

    /// <summary>
    /// The value stored as JSON, as <typeparamref name="T"/>, or <paramref name="defaultValue"/> when there is none or
    /// it is not valid JSON for <typeparamref name="T"/>.
    /// </summary>
    public T? Get<T>(string key, JsonTypeInfo<T> typeInfo, T? defaultValue = default)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        if (!_data.TryGetValue(key, out var json))
            return defaultValue;
        try
        {
            return JsonSerializer.Deserialize(json, typeInfo);
        }
        catch (JsonException)
        {
            return defaultValue;
        }
    }

    /// <summary>The value as an integer, or null when there is none or it is not one.</summary>
    public long? GetInteger(string key)
        => _data.TryGetValue(key, out var value) && long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : null;

    /// <summary>The value as a boolean (<c>true</c>, <c>false</c>, <c>1</c>, <c>0</c>), or null.</summary>
    public bool? GetBoolean(string key) => _data.TryGetValue(key, out var value)
        ? value switch { "true" or "1" => true, "false" or "0" or "" => false, _ => null }
        : null;

    /// <summary>The value as a number, or null.</summary>
    public double? GetNumber(string key)
        => _data.TryGetValue(key, out var value) && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;

    /// <summary>Flashes a value stored as JSON for this request and the next.</summary>
    public void Flash<T>(string key, T value, JsonTypeInfo<T> typeInfo)
    {
        Put(key, value, typeInfo);
        MarkFlash(key);
    }

    /// <summary><c>session()-&gt;flash($key)</c>: flashes <c>true</c>.</summary>
    public void Flash(string key) => Flash(key, "true");

    /// <summary>Stores a value as JSON for this request only.</summary>
    public void Now<T>(string key, T value, JsonTypeInfo<T> typeInfo)
    {
        Put(key, value, typeInfo);
        _flashOld.Add(key);
    }

    private void MarkFlash(string key)
    {
        _flashNew.Add(key);
        _flashOld.Remove(key);
    }

    /// <summary>
    /// Keeps the flashed <paramref name="keys"/> for one more request (<c>session()-&gt;keep([...])</c>). With no keys it
    /// does nothing, as in Laravel; <see cref="Reflash"/> keeps them all.
    /// </summary>
    public void Keep(params string[] keys)
    {
        foreach (var key in keys)
        {
            _flashNew.Add(key);
            _flashOld.Remove(key);
        }
    }

    /// <summary>
    /// Appends a string to the array stored at <paramref name="key"/> (<c>session()-&gt;push()</c>), creating it.
    /// Throws when the key holds something other than a JSON array.
    /// </summary>
    public void Push(string key, string value) => Push(key, JsonValue.Create(value));

    /// <summary>Appends a value, as JSON, to the array stored at <paramref name="key"/>.</summary>
    public void Push<T>(string key, T value, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        Push(key, JsonSerializer.SerializeToNode(value, typeInfo));
    }

    private void Push(string key, JsonNode? item)
    {
        JsonArray array;
        if (_data.TryGetValue(key, out var json))
        {
            JsonNode? existing;
            try
            {
                existing = JsonNode.Parse(json);
            }
            catch (JsonException)
            {
                existing = null;
            }
            array = existing as JsonArray
                ?? throw new InvalidOperationException($"The session value [{key}] is not an array; Push needs one.");
        }
        else
        {
            array = [];
        }
        array.Add(item);
        Put(key, array.ToJsonString());
    }

    /// <summary>Adds to the integer at <paramref name="key"/> (0 when missing) and returns it (<c>session()-&gt;increment()</c>).</summary>
    public long Increment(string key, long amount = 1)
    {
        var current = 0L;
        if (_data.TryGetValue(key, out var value) &&
            !long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out current))
            throw new InvalidOperationException($"The session value [{key}] is not an integer.");
        var next = checked(current + amount);
        Put(key, next);
        return next;
    }

    /// <summary>Subtracts from the integer at <paramref name="key"/> and returns it (<c>session()-&gt;decrement()</c>).</summary>
    public long Decrement(string key, long amount = 1) => Increment(key, checked(-amount));

    /// <summary>The value, or the callback's, which is stored first (<c>session()-&gt;remember()</c>).</summary>
    public string Remember(string key, Func<string> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (_data.TryGetValue(key, out var value))
            return value;
        value = callback();
        Put(key, value);
        return value;
    }

    /// <summary>The value as <typeparamref name="T"/>, or the callback's, which is stored as JSON first.</summary>
    public T Remember<T>(string key, Func<T> callback, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (_data.ContainsKey(key) && Get(key, typeInfo) is { } existing)
            return existing;
        var value = callback();
        Put(key, value, typeInfo);
        return value;
    }

    /// <summary>
    /// A new session ID with the same values and CSRF token (<c>session()-&gt;migrate()</c>). The old ID is deleted
    /// from the store. <see cref="Regenerate"/> also replaces the CSRF token and is what login should call.
    /// </summary>
    public void Migrate()
    {
        if (!IsNew && RetiredIds is null)
            RetiredIds = [Id];
        Id = NewId();
    }

    /// <summary>The last page the browser displayed (<c>session()-&gt;previousUrl()</c>), or null.</summary>
    public string? PreviousUrl() => Get(PreviousUrlKey);

    /// <summary>Remembers the previous URL (<c>session()-&gt;setPreviousUrl()</c>).</summary>
    public void SetPreviousUrl(string url) => Put(PreviousUrlKey, url);

    /// <summary>True when the last failed form flashed input (for <paramref name="field"/>, when given).</summary>
    public bool HasOldInput(string? field = null) => field is null ? Has(OldInputKey) : Old(field) is not null;

    /// <summary>The keys flashed for the next request (<c>_flash.new</c>), for tests and diagnostics.</summary>
    public IReadOnlyCollection<string> NewFlashKeys => _flashNew;

    /// <summary>The keys that go at the end of this request (<c>_flash.old</c>).</summary>
    public IReadOnlyCollection<string> OldFlashKeys => _flashOld;
}

[JsonSerializable(typeof(double))]
internal sealed partial class SessionJsonContext : JsonSerializerContext;

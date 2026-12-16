using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace LaraNet.Core.Cache;

/// <summary>
/// Turns typed cache values into UTF-8 JSON and back with source-generated metadata only, so the cache never uses
/// reflection and works under Native AOT. Register the application's <see cref="JsonSerializerContext"/> with
/// <c>AddCache(cache => cache.AddJsonContext(AppJsonContext.Default))</c>; <see cref="CacheJsonContext"/> covers
/// the primitive types.
/// </summary>
public sealed class CacheSerializer
{
    private static readonly byte[] NullPayload = "null"u8.ToArray();
    private readonly JsonSerializerOptions _options;

    public CacheSerializer(IEnumerable<IJsonTypeInfoResolver>? resolvers = null)
    {
        IJsonTypeInfoResolver[] chain = [.. resolvers ?? [], CacheJsonContext.Default];
        // NaN and infinities are written as the JSON strings "NaN" and "Infinity", so they round-trip as PHP floats do.
        _options = new JsonSerializerOptions
        {
            TypeInfoResolver = JsonTypeInfoResolver.Combine(chain),
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };
        _options.MakeReadOnly();
    }

    /// <summary>The shared serializer with only the built-in primitive types.</summary>
    public static CacheSerializer Default { get; } = new();

    /// <summary>The metadata for <typeparamref name="T"/>. Throws a <see cref="NotSupportedException"/> naming the fix when none is registered.</summary>
    public JsonTypeInfo<T> TypeInfo<T>()
    {
        try
        {
            return (JsonTypeInfo<T>)_options.GetTypeInfo(typeof(T));
        }
        catch (NotSupportedException error)
        {
            throw new NotSupportedException(
                $"The cache has no JSON metadata for {typeof(T)}. Add [JsonSerializable(typeof({typeof(T).Name}))] to a JsonSerializerContext " +
                "and register it with services.AddCache(cache => cache.AddJsonContext(MyJsonContext.Default)).", error);
        }
    }

    public byte[] Serialize<T>(T value)
        => value is null ? NullPayload : JsonSerializer.SerializeToUtf8Bytes(value, TypeInfo<T>());

    public T? Deserialize<T>(byte[] payload) => JsonSerializer.Deserialize(payload, TypeInfo<T>());

    /// <summary>True for a missing payload or a stored JSON <c>null</c>: Laravel treats a null value as a miss.</summary>
    public static bool IsMissing(byte[]? payload)
        => payload is null || payload.AsSpan().Trim(" \t\r\n"u8).SequenceEqual("null"u8);

    /// <summary>The payload of an integer, as stored by increment: plain digits, like Laravel's unserialized integers.</summary>
    public static byte[] Integer(long value)
    {
        Span<byte> buffer = stackalloc byte[20];
        Utf8Formatter.TryFormat(value, buffer, out var written);
        return buffer[..written].ToArray();
    }

    /// <summary>Reads a payload written by <see cref="Integer"/> (or any JSON integer), or null.</summary>
    public static long? ReadInteger(byte[]? payload)
        => payload is not null && Utf8Parser.TryParse(payload.AsSpan().Trim(" \t\r\n"u8), out long value, out var consumed)
           && consumed == payload.AsSpan().Trim(" \t\r\n"u8).Length ? value : null;

    /// <summary>
    /// PHP's <c>(int)</c> cast of a stored value, used by the array and file stores' increment: a number truncates,
    /// a numeric string parses its leading integer, <c>true</c> is 1 and anything else is 0.
    /// </summary>
    public static long PhpIntegerCast(byte[] payload)
    {
        try
        {
            var reader = new Utf8JsonReader(payload);
            if (!reader.Read())
                return 0;
            switch (reader.TokenType)
            {
                case JsonTokenType.Number:
                    if (reader.TryGetInt64(out var whole))
                        return whole;
                    var real = reader.GetDouble();
                    return double.IsFinite(real) ? (long)Math.Truncate(real) : 0;
                case JsonTokenType.String:
                    return LeadingInteger(reader.GetString()!);
                case JsonTokenType.True:
                    return 1;
                default:
                    return 0;
            }
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    private static long LeadingInteger(string text)
    {
        var span = text.AsSpan().TrimStart(" \t\n\r\v\f");
        var end = 0;
        if (end < span.Length && span[end] is '+' or '-')
            end++;
        while (end < span.Length && char.IsAsciiDigit(span[end]))
            end++;
        return long.TryParse(span[..end], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    /// <summary>The payload as text, for events and logs.</summary>
    public static string Text(byte[] payload) => Encoding.UTF8.GetString(payload);
}

/// <summary>The types every cache can store without an application context.</summary>
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(int?))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(long?))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(double?))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(decimal?))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(bool?))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(DateTimeOffset?))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(List<int>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, int>))]
[JsonSerializable(typeof(JsonElement))]
public sealed partial class CacheJsonContext : JsonSerializerContext;

using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LaraNet.Core.Configuration;

/// <summary>
/// The file <c>config:cache</c> writes and the application loads instead of <c>.env</c> and the configuration files.
/// Laravel caches a PHP array; LaraNet writes JSON, read and written without reflection, so it works under Native AOT:
/// <c>{"format":"laranet-config","version":1,"hash":"sha256:…","items":{…}}</c>. The hash covers the items' bytes and
/// catches a truncated or hand-edited file, which then fails startup with a message instead of running half configured;
/// it is an integrity check, not a signature. Integers and floats keep their type (a float always has a fraction or
/// exponent in the file).
/// </summary>
internal static class ConfigCache
{
    /// <summary>The format version this build reads and writes.</summary>
    public const int Version = 1;

    private const string Format = "laranet-config";

    /// <summary>Serializes <paramref name="items"/>. Throws <see cref="InvalidOperationException"/> for a value JSON cannot hold (Laravel's "not serializable").</summary>
    public static byte[] Serialize(ConfigTree items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var payload = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(payload, new JsonWriterOptions { Indented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            WriteValue(writer, items, "");
        var hash = Convert.ToHexStringLower(SHA256.HashData(payload.WrittenSpan));

        var file = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(file))
        {
            writer.WriteStartObject();
            writer.WriteString("format", Format);
            writer.WriteNumber("version", Version);
            writer.WriteString("hash", "sha256:" + hash);
            writer.WritePropertyName("items");
            writer.WriteRawValue(payload.WrittenSpan, skipInputValidation: true);
            writer.WriteEndObject();
        }
        return file.WrittenSpan.ToArray();
    }

    /// <summary>Writes the cache file atomically (a temporary file renamed over it).</summary>
    public static void Write(string path, ConfigTree items)
    {
        var bytes = Serialize(items);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp";
        File.WriteAllBytes(temporary, bytes);
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Reads a cache file. Throws <see cref="InvalidOperationException"/> when it is not a valid cache of this version.</summary>
    public static ConfigTree Read(string path)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (IOException error)
        {
            throw Invalid(path, error.Message);
        }
        return Deserialize(bytes, path);
    }

    /// <summary>Parses cache bytes; <paramref name="path"/> only names the file in errors.</summary>
    public static ConfigTree Deserialize(ReadOnlySpan<byte> bytes, string path = "the configuration cache")
    {
        var reader = new Utf8JsonReader(bytes);
        string? format = null, hash = null;
        long? version = null;
        ReadOnlySpan<byte> items = default;
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                throw Invalid(path, "it is not a JSON object");
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString();
                reader.Read();
                switch (name)
                {
                    case "format":
                        format = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                        break;
                    case "version":
                        version = reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var v) ? v : null;
                        break;
                    case "hash":
                        hash = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                        break;
                    case "items":
                        var start = (int)reader.TokenStartIndex;
                        reader.Skip();
                        items = bytes[start..(int)reader.BytesConsumed];
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }
        }
        catch (JsonException error)
        {
            throw Invalid(path, error.Message);
        }
        if (format != Format)
            throw Invalid(path, "it is not a LaraNet configuration cache");
        if (version != Version)
            throw Invalid(path, $"it has format version {version?.ToString(CultureInfo.InvariantCulture) ?? "?"}, and this build reads version {Version}");
        if (items.IsEmpty)
            throw Invalid(path, "it has no items");
        if (hash != "sha256:" + Convert.ToHexStringLower(SHA256.HashData(items)))
            throw Invalid(path, "its hash does not match its contents");

        try
        {
            using var document = JsonDocument.Parse(items.ToArray());
            return ToValue(document.RootElement) as ConfigTree ?? throw Invalid(path, "its items are not an object");
        }
        catch (JsonException error)
        {
            throw Invalid(path, error.Message);
        }
    }

    private static InvalidOperationException Invalid(string path, string reason)
        => new($"The configuration cache [{path}] cannot be used: {reason}. Run config:clear to remove it, or config:cache to rebuild it.");

    private static object? ToValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => IsInteger(element.GetRawText()) && element.TryGetInt64(out var l) ? (object)l : element.GetDouble(),
        JsonValueKind.Array => element.EnumerateArray().Select(ToValue).ToList(),
        JsonValueKind.Object => ToTree(element),
        _ => null,
    };

    private static bool IsInteger(string raw) => raw.AsSpan().IndexOfAny('.', 'e', 'E') < 0;

    private static ConfigTree ToTree(JsonElement element)
    {
        var tree = new ConfigTree();
        foreach (var property in element.EnumerateObject())
            tree[property.Name] = ToValue(property.Value);
        return tree;
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value, string path)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case long l:
                writer.WriteNumberValue(l);
                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case double d:
                if (!double.IsFinite(d))
                    throw NotSerializable(path, "a non-finite float");
                var text = d.ToString("R", CultureInfo.InvariantCulture);
                if (IsInteger(text))
                    text += ".0";
                writer.WriteRawValue(text);
                break;
            case ConfigTree tree:
                writer.WriteStartObject();
                foreach (var (key, child) in tree)
                {
                    writer.WritePropertyName(key);
                    WriteValue(writer, child, path.Length == 0 ? key : path + "." + key);
                }
                writer.WriteEndObject();
                break;
            case List<object?> list:
                writer.WriteStartArray();
                for (var i = 0; i < list.Count; i++)
                    WriteValue(writer, list[i], path + "." + i.ToString(CultureInfo.InvariantCulture));
                writer.WriteEndArray();
                break;
            default:
                throw NotSerializable(path, "a " + value.GetType().Name);
        }
    }

    private static InvalidOperationException NotSerializable(string path, string what)
        => new($"Your configuration files are not serializable: [{path}] holds {what}, and the cache can hold only strings, numbers, booleans, null, lists and nested arrays.");

    /// <summary>The UTF-8 text of a value, for <c>config:show</c>.</summary>
    internal static string ToJson(object? value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            WriteValue(writer, ConfigRepository.Normalize(value), "");
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}

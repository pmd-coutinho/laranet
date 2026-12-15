using System.Text.Json;

namespace LaraNet.Core.Localization;

/// <summary>
/// Reads a translation file: Laravel's PHP array, written as JSON. An object is a group of lines, a string is a line,
/// and an array is a group whose keys are the indexes ("0", "1", ...), as a PHP list is. A number, boolean or null is
/// not a line (Laravel's <c>getLine</c> keeps only strings and arrays), so it is skipped.
/// </summary>
/// <remarks>
/// Parsed with <see cref="Utf8JsonReader"/> into dictionaries: no reflection and no serializer metadata, so it is
/// clean under trimming and Native AOT. A group keeps its keys in file order. A repeated key keeps the last value, as
/// PHP and <c>json_decode</c> do.
/// </remarks>
public static class TranslationJson
{
    /// <summary>
    /// Parses a file whose root is an object. Values are <see cref="string"/> or nested
    /// <see cref="Dictionary{TKey, TValue}"/> of the same shape.
    /// </summary>
    /// <exception cref="InvalidDataException">The file is not JSON or its root is not an object.</exception>
    public static Dictionary<string, object> Parse(ReadOnlySpan<byte> utf8, string path)
    {
        if (utf8.StartsWith("﻿"u8))
            utf8 = utf8[3..];
        try
        {
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 64 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                throw Invalid(path, "the root must be an object");
            var result = ReadObject(ref reader);
            if (reader.Read())
                throw Invalid(path, "there is content after the root object");
            return result;
        }
        catch (JsonException ex)
        {
            throw Invalid(path, ex.Message, ex);
        }
    }

    // Laravel's message for a bad JSON file: "Translation file [path] contains an invalid JSON structure."
    private static InvalidDataException Invalid(string path, string detail, Exception? inner = null)
        => new($"Translation file [{path}] contains an invalid JSON structure: {detail}", inner);

    private static Dictionary<string, object> ReadObject(ref Utf8JsonReader reader)
    {
        var lines = new Dictionary<string, object>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var key = reader.GetString()!;
            reader.Read();
            if (ReadValue(ref reader) is { } value)
                lines[key] = value;
            else
                lines.Remove(key);
        }
        return lines;
    }

    private static object? ReadValue(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                return reader.GetString()!;
            case JsonTokenType.StartObject:
                return ReadObject(ref reader);
            case JsonTokenType.StartArray:
            {
                var list = new Dictionary<string, object>(StringComparer.Ordinal);
                var index = 0;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    var value = ReadValue(ref reader);
                    if (value is not null)
                        list[index.ToString(System.Globalization.CultureInfo.InvariantCulture)] = value;
                    index++;
                }
                return list;
            }
            default:
                return null;
        }
    }
}

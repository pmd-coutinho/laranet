using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LaraNet.Core.Diagnostics;

namespace LaraNet.Telescope.Recording;

public sealed partial class TelescopeScrubber
{
    private const string MaxDepthRedactedPlaceholder = "[Payload exceeded maximum JSON depth and was redacted.]";
    private static readonly string s_hostname = Environment.MachineName;

    [ThreadStatic] private static ArrayBufferWriter<byte>? t_entryBuffer;
    [ThreadStatic] private static Utf8JsonWriter? t_entryWriter;
    [ThreadStatic] private static ArrayBufferWriter<byte>? t_payloadScratch;
    [ThreadStatic] private static List<string>? t_seenKeys;

    private sealed class DuplicateJsonKeyException : Exception;

    [GeneratedRegex(@"""(?<key>[^""\\]{1,128})""\s*:\s*(?<val>""(?:[^""\\]|\\[\s\S])*(?:""|\\?\z)|[^,}\]\s]+)", RegexOptions.CultureInvariant)]
    private static partial Regex UnparseableJsonKeyValueRegex();

    internal IncomingEntry BuildRequestEntry(RawRequestSnapshot snap)
    {
        var buffer = t_entryBuffer ??= new ArrayBufferWriter<byte>(4096);
        buffer.Clear();
        try
        {
            var writer = t_entryWriter;
            if (writer is null)
            {
                writer = new Utf8JsonWriter(buffer);
                t_entryWriter = writer;
            }
            else
            {
                writer.Reset(buffer);
            }

            writer.WriteStartObject();
            writer.WriteString("ip_address", ScrubString(snap.IpAddress));
            writer.WriteString("uri", ScrubUri(snap.RawUri));
            writer.WriteString("method", ScrubString(snap.Method));
            writer.WriteString("controller_action", ScrubString(snap.ControllerAction));

            writer.WritePropertyName("headers");
            WriteScrubbedHeaders(writer, snap.RequestHeaders);

            writer.WritePropertyName("payload");
            WriteRequestPayload(writer, snap);

            writer.WritePropertyName("session");
            writer.WriteStartObject();
            if (snap.SessionKeys is { Length: > 0 } sessionKeys)
            {
                for (var i = 0; i < sessionKeys.Length; i++)
                    writer.WriteString(sessionKeys[i], Mask);
            }
            writer.WriteEndObject();

            writer.WritePropertyName("response_headers");
            WriteScrubbedHeaders(writer, snap.ResponseHeaders);

            writer.WriteNumber("response_status", snap.ResponseStatus);

            writer.WritePropertyName("response");
            WriteResponseBody(writer, snap);

            writer.WriteNumber("duration", snap.DurationMs);
            writer.WriteNumber("memory", snap.MemoryMb);
            writer.WriteString("hostname", ScrubString(s_hostname));

            string? authTag = null;
            if (!string.IsNullOrEmpty(snap.UserId))
            {
                var scrubbedUserId = ScrubString(snap.UserId);
                authTag = ScrubString($"Auth:{snap.UserId}");
                writer.WritePropertyName("user");
                writer.WriteStartObject();
                writer.WriteString("id", scrubbedUserId);
                if (!string.IsNullOrEmpty(snap.UserAvatar))
                    writer.WriteString("avatar", ScrubString(snap.UserAvatar));
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.Flush();

            var json = Encoding.UTF8.GetString(buffer.WrittenSpan);
            var entry = IncomingEntry.FromPreSerialized(
                snap.Uuid,
                snap.BatchId,
                EntryType.Request,
                json,
                snap.CreatedAt);
            if (authTag is not null)
                entry.WithTag(authTag);
            return entry;
        }
        finally
        {
            buffer.Clear();
            if (snap.RequestJsonBytes is { Length: > 0 } reqBytes)
                Array.Clear(reqBytes);
        }
    }

    internal IncomingEntry BuildQueryEntry(RawQuerySnapshot snap)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(snap.Sql)))[..16];

        var buffer = t_entryBuffer ??= new ArrayBufferWriter<byte>(1024);
        buffer.Clear();
        var writer = t_entryWriter;
        if (writer is null)
        {
            writer = new Utf8JsonWriter(buffer);
            t_entryWriter = writer;
        }
        else
        {
            writer.Reset(buffer);
        }

        writer.WriteStartObject();
        writer.WriteString("connection", ScrubString(snap.ConnectionName));
        writer.WritePropertyName("bindings");
        WriteScrubbedQueryBindings(writer, snap.Sql, snap.Parameters);
        writer.WriteString("sql", ScrubString(snap.Sql));
        writer.WriteNumber("time", snap.DurationMs);
        writer.WriteBoolean("slow", snap.Slow);
        writer.WriteString("hash", hash);
        writer.WriteString("hostname", ScrubString(s_hostname));
        if (snap.Error is not null)
            writer.WriteString("error", ScrubString(snap.Error));
        writer.WriteEndObject();
        writer.Flush();

        var json = Encoding.UTF8.GetString(buffer.WrittenSpan);
        var entry = IncomingEntry.FromPreSerialized(
            snap.Uuid,
            snap.BatchId,
            EntryType.Query,
            json,
            snap.CreatedAt,
            familyHash: hash);
        if (snap.Slow)
            entry.WithTag("slow");
        return entry;
    }

    private void WriteScrubbedHeaders(Utf8JsonWriter writer, KeyValuePair<string, string>[] headers)
    {
        writer.WriteStartObject();
        for (var i = 0; i < headers.Length; i++)
        {
            var key = headers[i].Key;
            // Match JsonObject last-write-wins semantics when duplicate header names appear (e.g. Set-Cookie).
            var hasLaterDuplicate = false;
            for (var j = i + 1; j < headers.Length; j++)
            {
                if (string.Equals(headers[j].Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    hasLaterDuplicate = true;
                    break;
                }
            }
            if (hasLaterDuplicate)
                continue;

            var lower = key.ToLowerInvariant();
            if (_options.HiddenRequestHeaders.Contains(lower))
                writer.WriteString(lower, Mask);
            else
                writer.WriteString(lower, ScrubString(headers[i].Value));
        }
        writer.WriteEndObject();
    }

    private void WriteRequestPayload(Utf8JsonWriter writer, RawRequestSnapshot snap)
    {
        var hasQuery = snap.QueryParams is { Length: > 0 };
        var hasForm = snap.FormParams is { Length: > 0 };
        var hasJson = snap.RequestBodyExceededLimit || snap.RequestJsonBytes is { Length: > 0 };

        if (!hasQuery && !hasForm)
        {
            if (snap.RequestBodyExceededLimit)
            {
                writer.WriteStringValue($"Payload exceeded size limit ({snap.MaxBytes / 1024} KB).");
                return;
            }
            if (snap.RequestJsonBytes is { Length: > 0 } rawJsonBytes)
            {
                WriteScrubbedJsonUtf8(writer, rawJsonBytes, snap.MaxBytes, isResponse: false);
                return;
            }
            writer.WriteStartObject();
            writer.WriteEndObject();
            return;
        }

        // Fast path: query-only or form-only without JSON merge.
        if (!hasJson && !(hasQuery && hasForm))
        {
            var pairs = hasQuery ? snap.QueryParams! : snap.FormParams!;
            writer.WriteStartObject();
            for (var i = 0; i < pairs.Length; i++)
            {
                var k = pairs[i].Key;
                writer.WriteString(k, IsHiddenParameter(k) ? Mask : ScrubString(pairs[i].Value));
            }
            writer.WriteEndObject();
            return;
        }

        // Rare combined case (query + form or query + JSON): use JsonObject merge to match exact override order.
        var merged = new System.Text.Json.Nodes.JsonObject();
        if (hasQuery)
        {
            foreach (var kv in snap.QueryParams!)
                merged[kv.Key] = IsHiddenParameter(kv.Key) ? Mask : ScrubString(kv.Value);
        }
        if (hasForm)
        {
            foreach (var kv in snap.FormParams!)
                merged[kv.Key] = IsHiddenParameter(kv.Key) ? Mask : ScrubString(kv.Value);
        }
        else if (hasJson)
        {
            var rawBody = snap.RequestBodyExceededLimit
                ? $"Payload exceeded size limit ({snap.MaxBytes / 1024} KB)."
                : Encoding.UTF8.GetString(snap.RequestJsonBytes!);
            var scrubbedJson = ScrubJsonPayload(rawBody, snap.MaxBytes, isResponse: false);
            if (scrubbedJson is System.Text.Json.Nodes.JsonObject jsonObj)
            {
                foreach (var kv in jsonObj)
                    merged[kv.Key] = kv.Value?.DeepClone();
            }
            else if (scrubbedJson is not null)
            {
                scrubbedJson.WriteTo(writer);
                return;
            }
        }
        merged.WriteTo(writer);
    }

    private void WriteResponseBody(Utf8JsonWriter writer, RawRequestSnapshot snap)
    {
        if (snap.ResponseBodyPreview is null)
        {
            writer.WriteNullValue();
            return;
        }

        if (snap.ResponseContentType.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            if (snap.ResponseBodyPreview.Length == 0)
            {
                writer.WriteNullValue();
                return;
            }

            var byteCount = Encoding.UTF8.GetByteCount(snap.ResponseBodyPreview);
            if (byteCount > snap.MaxBytes)
            {
                writer.WriteStringValue($"Payload exceeded size limit ({snap.MaxBytes / 1024} KB).");
                return;
            }

            var rented = ArrayPool<byte>.Shared.Rent(byteCount);
            var written = 0;
            try
            {
                written = Encoding.UTF8.GetBytes(snap.ResponseBodyPreview, rented);
                WriteScrubbedJsonUtf8(writer, rented.AsSpan(0, written), snap.MaxBytes, isResponse: true);
            }
            finally
            {
                if (written > 0)
                    rented.AsSpan(0, written).Clear();
                ArrayPool<byte>.Shared.Return(rented);
            }
            return;
        }

        writer.WriteStringValue(TruncateString(ScrubString(snap.ResponseBodyPreview), snap.MaxBytes));
    }

    private void WriteScrubbedJsonUtf8(Utf8JsonWriter outerWriter, ReadOnlySpan<byte> utf8Json, int maxBytes, bool isResponse)
    {
        if (utf8Json.Length == 0)
        {
            outerWriter.WriteNullValue();
            return;
        }

        if (utf8Json.Length > maxBytes)
        {
            outerWriter.WriteStringValue($"Payload exceeded size limit ({maxBytes / 1024} KB).");
            return;
        }

        var scratch = t_payloadScratch ??= new ArrayBufferWriter<byte>(Math.Min(maxBytes, 4096));
        var seenKeys = t_seenKeys ??= new List<string>(16);
        scratch.Clear();
        seenKeys.Clear();

        try
        {
            // Reserve 2 levels for Telescope's outer entry envelope so stored entries always stay within System.Text.Json's default MaxDepth (64).
            var reader = new Utf8JsonReader(utf8Json, isFinalBlock: true, state: new JsonReaderState(new JsonReaderOptions { MaxDepth = 62 }));
            if (!reader.Read())
            {
                outerWriter.WriteNullValue();
                return;
            }

            using var inner = new Utf8JsonWriter(scratch);
            WriteScrubbedToken(ref reader, inner, isResponse, seenKeys);
            if (reader.Read())
                throw new JsonException("Unexpected trailing JSON tokens.");
            inner.Flush();
            outerWriter.WriteRawValue(scratch.WrittenSpan, skipInputValidation: true);
        }
        catch (DuplicateJsonKeyException)
        {
            scratch.Clear();
            try
            {
                var reader = new Utf8JsonReader(utf8Json, isFinalBlock: true, state: new JsonReaderState(new JsonReaderOptions { MaxDepth = 62 }));
                if (!reader.Read())
                {
                    outerWriter.WriteNullValue();
                    return;
                }

                using var inner = new Utf8JsonWriter(scratch);
                WriteScrubbedTokenLastWins(ref reader, inner, isResponse);
                if (reader.Read())
                    throw new JsonException("Unexpected trailing JSON tokens.");
                inner.Flush();
                outerWriter.WriteRawValue(scratch.WrittenSpan, skipInputValidation: true);
            }
            catch (JsonException ex) when (IsMaxDepthException(ex))
            {
                outerWriter.WriteStringValue(MaxDepthRedactedPlaceholder);
            }
            catch (Exception)
            {
                var rawText = Encoding.UTF8.GetString(utf8Json);
                outerWriter.WriteStringValue(ScrubUnparseableJsonText(rawText, maxBytes, isResponse));
            }
        }
        catch (JsonException ex) when (IsMaxDepthException(ex))
        {
            outerWriter.WriteStringValue(MaxDepthRedactedPlaceholder);
        }
        catch (Exception)
        {
            var rawText = Encoding.UTF8.GetString(utf8Json);
            outerWriter.WriteStringValue(ScrubUnparseableJsonText(rawText, maxBytes, isResponse));
        }
        finally
        {
            scratch.Clear();
            seenKeys.Clear();
        }
    }

    private static bool IsMaxDepthException(JsonException ex)
        => ex.Message.Contains("depth", StringComparison.OrdinalIgnoreCase);

    private string ScrubUnparseableJsonText(string rawText, int maxBytes, bool isResponse)
    {
        var scrubbed = UnparseableJsonKeyValueRegex().Replace(rawText, m =>
        {
            var key = m.Groups["key"].Value;
            if (isResponse ? IsHiddenResponseParameter(key) : IsHiddenParameter(key))
                return $"\"{key}\":\"{Mask}\"";
            return m.Value;
        });
        return TruncateString(ScrubString(scrubbed), maxBytes);
    }

    private void WriteScrubbedToken(ref Utf8JsonReader reader, Utf8JsonWriter writer, bool isResponse, List<string> seenKeys)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                var keyStart = seenKeys.Count;
                try
                {
                    writer.WriteStartObject();
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        if (reader.TokenType != JsonTokenType.PropertyName)
                            throw new JsonException("Expected property name.");
                        var propName = reader.GetString()!;

                        for (var i = keyStart; i < seenKeys.Count; i++)
                        {
                            if (string.Equals(seenKeys[i], propName, StringComparison.Ordinal))
                                throw new DuplicateJsonKeyException();
                        }
                        seenKeys.Add(propName);

                        writer.WritePropertyName(propName);

                        if (!reader.Read())
                            throw new JsonException("Unexpected end of JSON.");

                        if (isResponse ? IsHiddenResponseParameter(propName) : IsHiddenParameter(propName))
                        {
                            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                                reader.Skip();
                            writer.WriteStringValue(Mask);
                        }
                        else
                        {
                            WriteScrubbedToken(ref reader, writer, isResponse, seenKeys);
                        }
                    }
                    writer.WriteEndObject();
                }
                finally
                {
                    if (seenKeys.Count > keyStart)
                        seenKeys.RemoveRange(keyStart, seenKeys.Count - keyStart);
                }
                break;

            case JsonTokenType.StartArray:
                writer.WriteStartArray();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    WriteScrubbedToken(ref reader, writer, isResponse, seenKeys);
                writer.WriteEndArray();
                break;

            case JsonTokenType.String:
                var str = reader.GetString() ?? string.Empty;
                writer.WriteStringValue(ScrubString(str));
                break;

            case JsonTokenType.Number:
                writer.WriteRawValue(reader.ValueSpan, skipInputValidation: true);
                break;

            case JsonTokenType.True:
                writer.WriteBooleanValue(true);
                break;

            case JsonTokenType.False:
                writer.WriteBooleanValue(false);
                break;

            case JsonTokenType.Null:
                writer.WriteNullValue();
                break;

            default:
                throw new JsonException($"Unexpected JSON token: {reader.TokenType}");
        }
    }

    private void WriteScrubbedTokenLastWins(ref Utf8JsonReader reader, Utf8JsonWriter writer, bool isResponse)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                var order = new List<string>();
                var values = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName)
                        throw new JsonException("Expected property name.");
                    var propName = reader.GetString()!;

                    if (!reader.Read())
                        throw new JsonException("Unexpected end of JSON.");

                    var valBuf = new ArrayBufferWriter<byte>(64);
                    using (var valWriter = new Utf8JsonWriter(valBuf))
                    {
                        if (isResponse ? IsHiddenResponseParameter(propName) : IsHiddenParameter(propName))
                        {
                            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                                reader.Skip();
                            valWriter.WriteStringValue(Mask);
                        }
                        else
                        {
                            WriteScrubbedTokenLastWins(ref reader, valWriter, isResponse);
                        }
                        valWriter.Flush();
                    }

                    if (!values.ContainsKey(propName))
                        order.Add(propName);
                    values[propName] = valBuf.WrittenSpan.ToArray();
                }

                writer.WriteStartObject();
                for (var i = 0; i < order.Count; i++)
                {
                    var key = order[i];
                    writer.WritePropertyName(key);
                    writer.WriteRawValue(values[key], skipInputValidation: true);
                }
                writer.WriteEndObject();
                break;

            case JsonTokenType.StartArray:
                writer.WriteStartArray();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    WriteScrubbedTokenLastWins(ref reader, writer, isResponse);
                writer.WriteEndArray();
                break;

            case JsonTokenType.String:
                var str = reader.GetString() ?? string.Empty;
                writer.WriteStringValue(ScrubString(str));
                break;

            case JsonTokenType.Number:
                writer.WriteRawValue(reader.ValueSpan, skipInputValidation: true);
                break;

            case JsonTokenType.True:
                writer.WriteBooleanValue(true);
                break;

            case JsonTokenType.False:
                writer.WriteBooleanValue(false);
                break;

            case JsonTokenType.Null:
                writer.WriteNullValue();
                break;

            default:
                throw new JsonException($"Unexpected JSON token: {reader.TokenType}");
        }
    }

    private void WriteScrubbedQueryBindings(Utf8JsonWriter writer, string sql, IReadOnlyList<QueryParameter> parameters)
    {
        writer.WriteStartObject();
        if (parameters.Count == 0)
        {
            writer.WriteEndObject();
            return;
        }

        var secretParams = FindSecretParametersInSql(sql);
        for (var i = 0; i < parameters.Count; i++)
        {
            var param = parameters[i];
            var cleanName = param.Name.TrimStart('@', '$', ':', '?');
            if (_options.HideQueryBindings ||
                IsHiddenParameter(cleanName) ||
                LooksLikeSecretName(cleanName) ||
                secretParams.Contains(param.Name) ||
                secretParams.Contains(cleanName))
            {
                writer.WriteString(param.Name, Mask);
                continue;
            }

            if (param.Value is null)
            {
                writer.WriteNull(param.Name);
                continue;
            }

            var str = param.Value.ToString() ?? string.Empty;
            if (LooksLikeSecretValue(str))
                writer.WriteString(param.Name, Mask);
            else
                writer.WriteString(param.Name, ScrubString(str));
        }

        writer.WriteEndObject();
    }
}

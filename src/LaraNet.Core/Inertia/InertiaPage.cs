using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LaraNet.Core.Inertia;

/// <summary>
/// A resolved page object: what the client receives as JSON, and what the root view embeds on a first visit. Both
/// responses serialize this one object, so the first visit and later visits cannot differ.
/// </summary>
public sealed class InertiaPage
{
    private byte[]? _json;

    internal InertiaPage(
        string component,
        ResolvedProps props,
        string url,
        string version,
        PageMetadata metadata,
        bool encryptHistory,
        bool clearHistory,
        bool preserveFragment,
        bool preserveBigIntegers,
        string? flashJson,
        JsonSerializerOptions jsonOptions)
    {
        Component = component;
        Props = props;
        Url = url;
        Version = version;
        Metadata = metadata;
        EncryptHistory = encryptHistory;
        ClearHistory = clearHistory;
        PreserveFragment = preserveFragment;
        PreserveBigIntegers = preserveBigIntegers;
        FlashJson = flashJson;
        JsonOptions = jsonOptions;
    }

    /// <summary>The page component, for example <c>Posts/Index</c>.</summary>
    public string Component { get; }

    /// <summary>The page URL: the request's path and query string, as Laravel computes it.</summary>
    public string Url { get; }

    /// <summary>The asset version.</summary>
    public string Version { get; }

    public bool EncryptHistory { get; }

    public bool ClearHistory { get; }

    public bool PreserveFragment { get; }

    public bool PreserveBigIntegers { get; }

    internal ResolvedProps Props { get; }

    internal PageMetadata Metadata { get; }

    internal string? FlashJson { get; }

    private JsonSerializerOptions JsonOptions { get; }

    /// <summary>The page object as UTF-8 JSON, serialized once.</summary>
    public ReadOnlyMemory<byte> Utf8Json => _json ??= Serialize();

    /// <summary>The page object as JSON text.</summary>
    public string ToJson() => Encoding.UTF8.GetString(Utf8Json.Span);

    /// <summary>
    /// The page object for a <c>&lt;script type="application/json"&gt;</c> element: <c>&lt;</c>, <c>&gt;</c> and
    /// <c>&amp;</c> are already escaped as JSON unicode escapes, and every <c>/</c> becomes <c>\/</c> (it only occurs
    /// inside strings), so no <c>&lt;/script&gt;</c> can end the element. No HTML entities: the browser does not
    /// decode them there.
    /// </summary>
    public string ToScriptJson() => ToJson().Replace("/", "\\/", StringComparison.Ordinal);

    /// <summary>The prop values as a JSON object, for tests.</summary>
    public JsonObject PropsAsJson() => (JsonObject)JsonNode.Parse(Utf8Json.Span)!["props"]!;

    private byte[] Serialize()
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JsonOptions.Encoder, SkipValidation = false }))
        {
            writer.WriteStartObject();
            writer.WriteString("component", Component);
            writer.WritePropertyName("props");
            WriteProps(writer, Props);
            writer.WriteString("url", Url);
            writer.WriteString("version", Version);
            Metadata.Write(writer);
            if (PreserveBigIntegers)
                writer.WriteBoolean("preserveBigIntegers", true);
            if (ClearHistory)
                writer.WriteBoolean("clearHistory", true);
            if (EncryptHistory)
                writer.WriteBoolean("encryptHistory", true);
            if (FlashJson is not null)
            {
                writer.WritePropertyName("flash");
                WriteRawOrBig(writer, FlashJson);
            }
            if (PreserveFragment)
                writer.WriteBoolean("preserveFragment", true);
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private void WriteProps(Utf8JsonWriter writer, ResolvedProps props)
    {
        writer.WriteStartObject();
        foreach (var (key, value) in props.Items)
        {
            writer.WritePropertyName(key);
            switch (value)
            {
                case ResolvedProps nested:
                    WriteProps(writer, nested);
                    break;
                case ResolvedLeaf leaf:
                    WriteLeaf(writer, leaf);
                    break;
                default:
                    writer.WriteNullValue();
                    break;
            }
        }
        writer.WriteEndObject();
    }

    private void WriteLeaf(Utf8JsonWriter writer, ResolvedLeaf leaf)
    {
        if (leaf.Value is null)
        {
            writer.WriteNullValue();
            return;
        }
        var type = leaf.Type == typeof(object) ? leaf.Value.GetType() : leaf.Type;
        System.Text.Json.Serialization.Metadata.JsonTypeInfo info;
        try
        {
            info = JsonOptions.GetTypeInfo(type);
        }
        catch (NotSupportedException error)
        {
            throw new InvalidOperationException(
                $"Inertia cannot serialize a prop of type {type.FullName}: register it in your JsonSerializerContext ([JsonSerializable(typeof(...))]) and pass the context to services.AddInertia(o => o.JsonTypeInfoResolver = AppJsonContext.Default).",
                error);
        }
        if (!PreserveBigIntegers)
        {
            JsonSerializer.Serialize(writer, leaf.Value, info);
            return;
        }
        var node = JsonSerializer.SerializeToNode(leaf.Value, info);
        BigIntegers.Encode(node)?.WriteTo(writer, JsonOptions);
        if (node is null)
            writer.WriteNullValue();
    }

    private void WriteRawOrBig(Utf8JsonWriter writer, string json)
    {
        if (!PreserveBigIntegers)
        {
            writer.WriteRawValue(json);
            return;
        }
        var node = JsonNode.Parse(json);
        if (BigIntegers.Encode(node) is { } encoded)
            encoded.WriteTo(writer, JsonOptions);
        else
            writer.WriteNullValue();
    }
}

/// <summary>The resolved props: an ordered object whose values are leaves or nested objects.</summary>
internal sealed class ResolvedProps
{
    public List<(string Key, object Value)> Items { get; } = [];

    public void Set(string key, object value)
    {
        for (var i = 0; i < Items.Count; i++)
        {
            if (Items[i].Key == key)
            {
                Items[i] = (key, value);
                return;
            }
        }
        Items.Add((key, value));
    }
}

/// <summary>A resolved value and the type its JSON metadata is found under.</summary>
internal sealed record ResolvedLeaf(object? Value, Type Type);

/// <summary>The metadata fields of the page object, in the Laravel adapter's order.</summary>
internal sealed class PageMetadata
{
    public List<string> SharedProps { get; } = [];
    public List<string> MergeProps { get; } = [];
    public List<string> PrependProps { get; } = [];
    public List<string> DeepMergeProps { get; } = [];
    public List<string> MatchPropsOn { get; } = [];
    public List<(string Group, List<string> Paths)> DeferredProps { get; } = [];
    public List<string> RescuedProps { get; } = [];
    public List<(string Path, ScrollMetadata Metadata, bool Reset)> ScrollProps { get; } = [];
    public List<(string Key, string Prop, long? ExpiresAt)> OnceProps { get; } = [];
    public List<(string Path, IReadOnlyList<LiveListener> Listeners, int? Throttle)> LiveProps { get; } = [];

    public void SetLive(string path, IReadOnlyList<LiveListener> listeners, int? throttle)
    {
        for (var i = 0; i < LiveProps.Count; i++)
        {
            if (LiveProps[i].Path == path)
            {
                LiveProps[i] = (path, listeners, throttle);
                return;
            }
        }
        LiveProps.Add((path, listeners, throttle));
    }

    public void AddDeferred(string group, string path)
    {
        foreach (var (name, paths) in DeferredProps)
        {
            if (name == group)
            {
                paths.Add(path);
                return;
            }
        }
        DeferredProps.Add((group, [path]));
    }

    public void SetScroll(string path, ScrollMetadata metadata, bool reset)
    {
        for (var i = 0; i < ScrollProps.Count; i++)
        {
            if (ScrollProps[i].Path == path)
            {
                ScrollProps[i] = (path, metadata, reset);
                return;
            }
        }
        ScrollProps.Add((path, metadata, reset));
    }

    public void SetOnce(string key, string prop, long? expiresAt)
    {
        for (var i = 0; i < OnceProps.Count; i++)
        {
            if (OnceProps[i].Key == key)
            {
                OnceProps[i] = (key, prop, expiresAt);
                return;
            }
        }
        OnceProps.Add((key, prop, expiresAt));
    }

    public void Write(Utf8JsonWriter writer)
    {
        WriteList(writer, "sharedProps", SharedProps);
        WriteList(writer, "mergeProps", MergeProps);
        WriteList(writer, "prependProps", PrependProps);
        WriteList(writer, "deepMergeProps", DeepMergeProps);
        WriteList(writer, "matchPropsOn", MatchPropsOn);
        if (DeferredProps.Count > 0)
        {
            writer.WriteStartObject("deferredProps");
            foreach (var (group, paths) in DeferredProps)
            {
                writer.WriteStartArray(group);
                foreach (var path in paths)
                    writer.WriteStringValue(path);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        WriteList(writer, "rescuedProps", RescuedProps);
        if (ScrollProps.Count > 0)
        {
            writer.WriteStartObject("scrollProps");
            foreach (var (path, metadata, reset) in ScrollProps)
            {
                writer.WriteStartObject(path);
                writer.WriteString("pageName", metadata.PageName);
                WritePage(writer, "previousPage", metadata.PreviousPage);
                WritePage(writer, "nextPage", metadata.NextPage);
                WritePage(writer, "currentPage", metadata.CurrentPage);
                writer.WriteBoolean("reset", reset);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        if (OnceProps.Count > 0)
        {
            writer.WriteStartObject("onceProps");
            foreach (var (key, prop, expiresAt) in OnceProps)
            {
                writer.WriteStartObject(key);
                writer.WriteString("prop", prop);
                if (expiresAt is { } at)
                    writer.WriteNumber("expiresAt", at);
                else
                    writer.WriteNull("expiresAt");
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        if (LiveProps.Count > 0)
        {
            writer.WriteStartObject("liveProps");
            foreach (var (path, listeners, throttle) in LiveProps)
            {
                writer.WritePropertyName(path);
                InertiaLive.Write(writer, listeners, throttle);
            }
            writer.WriteEndObject();
        }
    }

    private static void WriteList(Utf8JsonWriter writer, string name, List<string> values)
    {
        if (values.Count == 0)
            return;
        writer.WriteStartArray(name);
        foreach (var value in values)
            writer.WriteStringValue(value);
        writer.WriteEndArray();
    }

    private static void WritePage(Utf8JsonWriter writer, string name, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNull(name);
                break;
            case int i:
                writer.WriteNumber(name, i);
                break;
            case long l:
                writer.WriteNumber(name, l);
                break;
            default:
                writer.WriteString(name, Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture));
                break;
        }
    }
}

/// <summary>Laravel's <c>preserveBigIntegers</c>: integers beyond ±(2^53 − 1) become <c>{"$bigint": "digits"}</c>.</summary>
internal static class BigIntegers
{
    private const long MaxSafeInteger = 9007199254740991;

    public static JsonNode? Encode(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(static p => p.Key).ToList())
                    obj[key] = Encode(obj[key]?.DeepClone() is var child ? child : null);
                return obj;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                    array[i] = Encode(array[i]?.DeepClone());
                return array;
            case JsonValue value when value.GetValueKind() == JsonValueKind.Number:
            {
                var text = value.ToJsonString();
                if (text.Contains('.') || text.Contains('e') || text.Contains('E'))
                    return value;
                var digits = text.TrimStart('-');
                // MaxSafeInteger has 16 digits, so a 16-digit value can be unsafe too (9007199254740992 and up).
                var big = digits.Length >= 16 && (digits.Length > 19 || !long.TryParse(text, out var parsed) || parsed is > MaxSafeInteger or < -MaxSafeInteger);
                return big ? new JsonObject { ["$bigint"] = text } : value;
            }
            default:
                return node;
        }
    }
}

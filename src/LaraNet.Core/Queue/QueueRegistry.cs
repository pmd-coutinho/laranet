using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Queue;

/// <summary>What a descriptor describes.</summary>
public enum QueueableKind
{
    /// <summary>A <see cref="Job"/>.</summary>
    Job,

    /// <summary>A <see cref="QueueCallback"/> stored with a batch or chain.</summary>
    Callback,

    /// <summary>An event listener (Laravel's listener class).</summary>
    Listener,

    /// <summary>An event carried by a queued listener: serialized only.</summary>
    Data,
}

/// <summary>The context a job, callback or listener runs in: its DI scope and what the framework passes in.</summary>
public sealed class QueueInvocation(IServiceProvider services, CancellationToken cancellationToken)
{
    public IServiceProvider Services { get; } = services;

    public CancellationToken CancellationToken { get; } = cancellationToken;

    /// <summary>The queued job being run, when there is one.</summary>
    public QueuedJob? Job { get; init; }

    /// <summary>The batch, for batch callbacks.</summary>
    public Batch? Batch { get; init; }

    /// <summary>The exception, for <c>Failed</c> methods and catch callbacks.</summary>
    public Exception? Exception { get; init; }

    /// <summary>The event, for listeners.</summary>
    public object? Event { get; init; }

    /// <summary>A required service (generated invokers call this for every other parameter).</summary>
    public T Service<T>() where T : notnull => Services.GetRequiredService<T>();

    /// <summary>An optional service (a parameter with a default value or a nullable annotation).</summary>
    public T? OptionalService<T>() => Services.GetService<T>();

    /// <summary>The exception, cast to the parameter's type.</summary>
    public T ExceptionAs<T>() where T : Exception => Exception as T ?? throw new InvalidOperationException($"No exception of type {typeof(T)} to pass.");

    /// <summary>The batch, or an exception when the method needs one and there is none.</summary>
    public Batch RequiredBatch => Batch ?? throw new InvalidOperationException("No batch to pass to the callback.");
}

/// <summary>One <c>Handle</c> overload of a listener: the event type it takes and how to call it.</summary>
public sealed record ListenerHandler(Type EventType, Func<object, object, QueueInvocation, ValueTask> Invoke);

/// <summary>
/// The generated description of a job, callback, listener or queued event: its name, its JSON writer and reader,
/// and how to invoke it. The source generator registers one per type with <see cref="QueueRegistry.Register"/>
/// from a module initializer; nothing here uses reflection.
/// </summary>
public sealed class QueueableDescriptor
{
    public QueueableDescriptor(
        Type type,
        string name,
        QueueableKind kind,
        Action<Utf8JsonWriter, object>? write = null,
        Func<JsonElement, QueueInvocation, ValueTask<object>>? read = null,
        Func<object, QueueInvocation, ValueTask>? handle = null,
        Func<object, QueueInvocation, ValueTask>? failed = null,
        Func<IServiceProvider, object>? create = null,
        IReadOnlyList<ListenerHandler>? handlers = null,
        IReadOnlyList<ListenerHandler>? failedHandlers = null,
        Func<object, object, bool>? shouldQueue = null)
    {
        Type = type ?? throw new ArgumentNullException(nameof(type));
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Kind = kind;
        Write = write;
        Read = read;
        Handle = handle;
        Failed = failed;
        Create = create;
        Handlers = handlers ?? [];
        FailedHandlers = failedHandlers ?? [];
        ShouldQueue = shouldQueue;
    }

    public Type Type { get; }

    /// <summary>The type's full name (<c>commandName</c>).</summary>
    public string Name { get; }

    public QueueableKind Kind { get; }

    /// <summary>Writes the type's own properties into an open JSON object.</summary>
    public Action<Utf8JsonWriter, object>? Write { get; }

    /// <summary>Builds an instance from its JSON object (models are fetched again, hence asynchronous).</summary>
    public Func<JsonElement, QueueInvocation, ValueTask<object>>? Read { get; }

    /// <summary>Calls <c>Handle</c>/<c>HandleAsync</c>.</summary>
    public Func<object, QueueInvocation, ValueTask>? Handle { get; }

    /// <summary>Calls <c>Failed</c>/<c>FailedAsync</c>, when the type declares one.</summary>
    public Func<object, QueueInvocation, ValueTask>? Failed { get; }

    /// <summary>Creates a listener with its constructor dependencies from the scope.</summary>
    public Func<IServiceProvider, object>? Create { get; }

    /// <summary>A listener's <c>Handle</c> overloads, one per event type.</summary>
    public IReadOnlyList<ListenerHandler> Handlers { get; }

    /// <summary>A queued listener's <c>Failed</c> overloads, one per event type.</summary>
    public IReadOnlyList<ListenerHandler> FailedHandlers { get; }

    /// <summary>A queued listener's <c>ShouldQueue(event)</c>, when declared.</summary>
    public Func<object, object, bool>? ShouldQueue { get; }
}

/// <summary>
/// Every generated descriptor, by type and by name, across the loaded assemblies. Jobs are found by the
/// <c>commandName</c> in their payload, as Laravel finds the class.
/// </summary>
public static class QueueRegistry
{
    private static readonly ConcurrentDictionary<Type, QueueableDescriptor> ByType = new();
    private static readonly ConcurrentDictionary<string, QueueableDescriptor> ByName = new(StringComparer.Ordinal);

    static QueueRegistry()
    {
        // The framework's own jobs, described by hand (Core does not run the generator on itself).
        Register(LaraNet.Core.Events.CallQueuedListener.Descriptor);
        Register(LaraNet.Core.Broadcasting.BroadcastEventJob.Descriptor);
    }

    /// <summary>Called by generated module initializers.</summary>
    public static void Register(QueueableDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ByType[descriptor.Type] = descriptor;
        ByName[descriptor.Name] = descriptor;
    }

    public static QueueableDescriptor? Find(Type type) => ByType.TryGetValue(type, out var d) ? d : null;

    public static QueueableDescriptor? Find(string name) => ByName.TryGetValue(name, out var d) ? d : null;

    public static QueueableDescriptor Get(Type type)
        => Find(type) ?? throw new InvalidOperationException(
            $"{type} has no generated queue descriptor. Jobs, queue callbacks, listeners and queued events are described by the LaraNet source generator: " +
            "make the type a non-abstract class in a project that references LaraNet.Core (the generator ships with it), and check the build for LN22x diagnostics.");

    public static QueueableDescriptor Get(string name)
        => Find(name) ?? throw new InvalidOperationException(
            $"No job, callback or event named [{name}] is registered in this process. Was the type renamed, or is its assembly not loaded?");

    /// <summary>All registered descriptors (for diagnostics and tests).</summary>
    public static IReadOnlyCollection<QueueableDescriptor> All => [.. ByType.Values];

    // ---- Commands --------------------------------------------------------------------------------------------

    /// <summary>
    /// The JSON object of a job or callback: its own properties, then the framework's queueable state under
    /// lower-case keys (<c>connection</c>, <c>queue</c>, <c>delay</c>, <c>afterCommit</c>, <c>chained</c>,
    /// <c>chainConnection</c>, <c>chainQueue</c>, <c>chainCatchCallbacks</c>, <c>batchId</c>), as Laravel's
    /// serialized command carries them.
    /// </summary>
    public static void WriteCommand(Utf8JsonWriter writer, object command)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(command);
        var descriptor = Get(command.GetType());
        writer.WriteStartObject();
        descriptor.Write?.Invoke(writer, command);
        if (command is Job job)
        {
            WriteNullable(writer, "connection", job.QueueConnection);
            WriteNullable(writer, "queue", job.QueueName);
            if (job.QueueDelay is { } delay)
                writer.WriteNumber("delay", delay.TotalSeconds);
            if (job.DispatchAfterCommit is { } afterCommit)
                writer.WriteBoolean("afterCommit", afterCommit);
            WriteStrings(writer, "chained", job.ChainedJobs);
            WriteNullable(writer, "chainConnection", job.ChainConnection);
            WriteNullable(writer, "chainQueue", job.ChainQueue);
            WriteStrings(writer, "chainCatchCallbacks", job.ChainCatchCallbacks);
            WriteNullable(writer, "batchId", job.BatchId);
        }
        writer.WriteEndObject();
    }

    /// <summary>Reads a job or callback written by <see cref="WriteCommand"/>.</summary>
    public static async ValueTask<object> ReadCommandAsync(string commandName, JsonElement command, QueueInvocation context)
    {
        var descriptor = Get(commandName);
        if (descriptor.Read is null)
            throw new InvalidOperationException($"[{commandName}] cannot be read from a payload.");
        var instance = await descriptor.Read(command, context).ConfigureAwait(false);
        if (instance is Job job && command.ValueKind == JsonValueKind.Object)
        {
            job.QueueConnection = QueueJson.ReadString(command, "connection");
            job.QueueName = QueueJson.ReadString(command, "queue");
            job.QueueDelay = command.TryGetProperty("delay", out var d) && d.ValueKind == JsonValueKind.Number ? TimeSpan.FromSeconds(d.GetDouble()) : null;
            job.DispatchAfterCommit = QueueJson.ReadNullableBoolean(command, "afterCommit");
            job.ChainedJobs = ReadStrings(command, "chained");
            job.ChainConnection = QueueJson.ReadString(command, "chainConnection");
            job.ChainQueue = QueueJson.ReadString(command, "chainQueue");
            job.ChainCatchCallbacks = ReadStrings(command, "chainCatchCallbacks");
            job.BatchId = QueueJson.ReadString(command, "batchId");
        }
        return instance;
    }

    /// <summary>A job or callback as one string, <c>{"commandName": ..., "command": {...}}</c> (a chained job, a stored callback).</summary>
    public static string SerializeCommand(object command)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, QueueJson.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("commandName", Get(command.GetType()).Name);
            writer.WritePropertyName("command");
            WriteCommand(writer, command);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Reads a string written by <see cref="SerializeCommand"/>.</summary>
    public static async ValueTask<object> DeserializeCommandAsync(string serialized, QueueInvocation context)
    {
        using var document = JsonDocument.Parse(serialized);
        var root = document.RootElement;
        var name = root.GetProperty("commandName").GetString() ?? throw new JsonException("The command has no name.");
        return await ReadCommandAsync(name, root.GetProperty("command"), context).ConfigureAwait(false);
    }

    /// <summary>The <c>commandName</c> of a string written by <see cref="SerializeCommand"/>.</summary>
    public static string CommandNameOf(string serialized)
    {
        using var document = JsonDocument.Parse(serialized);
        return document.RootElement.GetProperty("commandName").GetString() ?? string.Empty;
    }

    private static void WriteNullable(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
            writer.WriteString(name, value);
    }

    private static void WriteStrings(Utf8JsonWriter writer, string name, List<string>? values)
    {
        if (values is not { Count: > 0 })
            return;
        writer.WriteStartArray(name);
        foreach (var value in values)
            writer.WriteStringValue(value);
        writer.WriteEndArray();
    }

    // Lua's cjson writes an empty array as {}, so an object here is an empty list.
    private static List<string>? ReadStrings(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            return null;
        var list = new List<string>(value.GetArrayLength());
        foreach (var item in value.EnumerateArray())
            list.Add(item.GetString() ?? string.Empty);
        return list.Count == 0 ? null : list;
    }
}

/// <summary>
/// The JSON helpers generated serializers call: one writer and reader per supported member type, model references
/// (<see cref="IQueueableEntity{TKey}"/>) and, for any other type, the application's source-generated
/// <see cref="JsonTypeInfo{T}"/>. Not meant for application code.
/// </summary>
public static class QueueJson
{
    /// <summary>Compact output; non-ASCII text is kept as is (Laravel's <c>JSON_UNESCAPED_UNICODE</c>).</summary>
    public static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static void WriteString(Utf8JsonWriter w, string name, string? value)
    {
        if (value is null) w.WriteNull(name); else w.WriteString(name, value);
    }

    public static void WriteBoolean(Utf8JsonWriter w, string name, bool value) => w.WriteBoolean(name, value);

    public static void WriteBoolean(Utf8JsonWriter w, string name, bool? value)
    {
        if (value is { } v) w.WriteBoolean(name, v); else w.WriteNull(name);
    }

    public static void WriteNumber(Utf8JsonWriter w, string name, long value) => w.WriteNumber(name, value);

    public static void WriteNumber(Utf8JsonWriter w, string name, long? value)
    {
        if (value is { } v) w.WriteNumber(name, v); else w.WriteNull(name);
    }

    public static void WriteNumber(Utf8JsonWriter w, string name, ulong value) => w.WriteNumber(name, value);

    public static void WriteNumber(Utf8JsonWriter w, string name, ulong? value)
    {
        if (value is { } v) w.WriteNumber(name, v); else w.WriteNull(name);
    }

    public static void WriteNumber(Utf8JsonWriter w, string name, double value)
    {
        if (double.IsFinite(value)) w.WriteNumber(name, value);
        else w.WriteString(name, value.ToString(CultureInfo.InvariantCulture));
    }

    public static void WriteNumber(Utf8JsonWriter w, string name, double? value)
    {
        if (value is { } v) WriteNumber(w, name, v); else w.WriteNull(name);
    }

    public static void WriteNumber(Utf8JsonWriter w, string name, decimal value) => w.WriteNumber(name, value);

    public static void WriteNumber(Utf8JsonWriter w, string name, decimal? value)
    {
        if (value is { } v) w.WriteNumber(name, v); else w.WriteNull(name);
    }

    public static void WriteGuid(Utf8JsonWriter w, string name, Guid? value)
    {
        if (value is { } v) w.WriteString(name, v); else w.WriteNull(name);
    }

    public static void WriteDateTime(Utf8JsonWriter w, string name, DateTime? value)
    {
        if (value is { } v) w.WriteString(name, v); else w.WriteNull(name);
    }

    public static void WriteDateTimeOffset(Utf8JsonWriter w, string name, DateTimeOffset? value)
    {
        if (value is { } v) w.WriteString(name, v); else w.WriteNull(name);
    }

    public static void WriteTimeSpan(Utf8JsonWriter w, string name, TimeSpan? value)
    {
        if (value is { } v) w.WriteString(name, v.ToString("c", CultureInfo.InvariantCulture)); else w.WriteNull(name);
    }

    public static void WriteChar(Utf8JsonWriter w, string name, char? value)
    {
        if (value is { } v) w.WriteString(name, v.ToString()); else w.WriteNull(name);
    }

    /// <summary>A value of any other type through the application's source-generated metadata.</summary>
    public static void WriteJson<T>(Utf8JsonWriter w, string name, T value, JsonTypeInfo<T> info)
    {
        w.WritePropertyName(name);
        if (value is null) w.WriteNullValue();
        else JsonSerializer.Serialize(w, value, info);
    }

    /// <summary>A model reference, Laravel's <c>ModelIdentifier</c>: <c>{"class": ..., "id": ...}</c>.</summary>
    public static void WriteModel<TModel, TKey>(Utf8JsonWriter w, string name, TModel? model, Action<Utf8JsonWriter, TKey> writeKey)
        where TModel : class, IQueueableEntity<TKey>
    {
        w.WritePropertyName(name);
        if (model is null)
        {
            w.WriteNullValue();
            return;
        }
        w.WriteStartObject();
        w.WriteString("class", typeof(TModel).FullName);
        w.WritePropertyName("id");
        writeKey(w, model.QueueableId);
        w.WriteEndObject();
    }

    /// <summary>A queued event or other described data object, written through its own descriptor.</summary>
    public static void WriteDescribed(Utf8JsonWriter w, string name, object? value)
    {
        w.WritePropertyName(name);
        if (value is null)
        {
            w.WriteNullValue();
            return;
        }
        WriteDescribedValue(w, value);
    }

    /// <summary>Writes a described object as <c>{"commandName": ..., "command": {...}}</c>.</summary>
    public static void WriteDescribedValue(Utf8JsonWriter w, object value)
    {
        w.WriteStartObject();
        w.WriteString("commandName", QueueRegistry.Get(value.GetType()).Name);
        w.WritePropertyName("command");
        QueueRegistry.WriteCommand(w, value);
        w.WriteEndObject();
    }

    // ---- Readers: a missing or null property reads as the type's default -------------------------------------

    public static bool TryGet(JsonElement e, string name, out JsonElement value)
        => e.TryGetProperty(name, out value) && value.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined;

    public static string? ReadString(JsonElement e, string name)
        => TryGet(e, name, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText()) : null;

    public static bool ReadBoolean(JsonElement e, string name) => ReadNullableBoolean(e, name) ?? false;

    public static bool? ReadNullableBoolean(JsonElement e, string name)
        => TryGet(e, name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => v.GetDouble() != 0,
            _ => null,
        } : null;

    public static long? ReadNullableInt64(JsonElement e, string name)
    {
        if (!TryGet(e, name, out var v))
            return null;
        if (v.ValueKind == JsonValueKind.Number)
            return v.TryGetInt64(out var l) ? l : (long)v.GetDouble();
        return long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    public static long ReadInt64(JsonElement e, string name) => ReadNullableInt64(e, name) ?? 0;

    public static ulong? ReadNullableUInt64(JsonElement e, string name)
        => TryGet(e, name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetUInt64(out var u) ? u : null;

    public static ulong ReadUInt64(JsonElement e, string name) => ReadNullableUInt64(e, name) ?? 0;

    public static double? ReadNullableDouble(JsonElement e, string name)
    {
        if (!TryGet(e, name, out var v))
            return null;
        if (v.ValueKind == JsonValueKind.Number)
            return v.GetDouble();
        return double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    public static double ReadDouble(JsonElement e, string name) => ReadNullableDouble(e, name) ?? 0;

    public static decimal? ReadNullableDecimal(JsonElement e, string name)
        => TryGet(e, name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;

    public static decimal ReadDecimal(JsonElement e, string name) => ReadNullableDecimal(e, name) ?? 0;

    public static Guid? ReadNullableGuid(JsonElement e, string name)
        => TryGet(e, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetGuid() : null;

    public static Guid ReadGuid(JsonElement e, string name) => ReadNullableGuid(e, name) ?? Guid.Empty;

    public static DateTime? ReadNullableDateTime(JsonElement e, string name)
        => TryGet(e, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetDateTime() : null;

    public static DateTime ReadDateTime(JsonElement e, string name) => ReadNullableDateTime(e, name) ?? default;

    public static DateTimeOffset? ReadNullableDateTimeOffset(JsonElement e, string name)
        => TryGet(e, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetDateTimeOffset() : null;

    public static DateTimeOffset ReadDateTimeOffset(JsonElement e, string name) => ReadNullableDateTimeOffset(e, name) ?? default;

    public static TimeSpan? ReadNullableTimeSpan(JsonElement e, string name)
        => TryGet(e, name, out var v) && v.ValueKind == JsonValueKind.String
            ? TimeSpan.ParseExact(v.GetString()!, "c", CultureInfo.InvariantCulture) : null;

    public static TimeSpan ReadTimeSpan(JsonElement e, string name) => ReadNullableTimeSpan(e, name) ?? default;

    public static char? ReadNullableChar(JsonElement e, string name)
        => TryGet(e, name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s[0] : null;

    public static char ReadChar(JsonElement e, string name) => ReadNullableChar(e, name) ?? default;

    public static T? ReadJson<T>(JsonElement e, string name, JsonTypeInfo<T> info)
        => TryGet(e, name, out var v) ? v.Deserialize(info) : default;

    /// <summary>Fetches a model again by the key stored by <see cref="WriteModel{TModel,TKey}"/>; a missing row throws <see cref="ModelNotFoundException"/>.</summary>
    public static async ValueTask<TModel?> ReadModelAsync<TModel, TKey>(JsonElement e, string name, QueueInvocation context, Func<JsonElement, TKey> readKey)
        where TModel : class
    {
        if (!TryGet(e, name, out var reference) || !reference.TryGetProperty("id", out var id))
            return null;
        var key = readKey(id);
        var resolver = context.Services.GetService<IQueueModelResolver>()
            ?? throw new InvalidOperationException($"A job carries a {typeof(TModel).Name} but no IQueueModelResolver is registered (LaraNet.Data's services.AddQueueModels<TDbContext>() adds one).");
        return await resolver.FindAsync<TModel, TKey>(key, context.CancellationToken).ConfigureAwait(false)
            ?? throw new ModelNotFoundException(typeof(TModel).FullName ?? typeof(TModel).Name, Convert.ToString(key, CultureInfo.InvariantCulture) ?? string.Empty);
    }

    /// <summary>Reads a described object written by <see cref="WriteDescribed"/>.</summary>
    public static async ValueTask<T?> ReadDescribedAsync<T>(JsonElement e, string name, QueueInvocation context) where T : class
    {
        if (!TryGet(e, name, out var v))
            return null;
        return (T)await ReadDescribedValueAsync(v, context).ConfigureAwait(false);
    }

    public static ValueTask<object> ReadDescribedValueAsync(JsonElement value, QueueInvocation context)
        => QueueRegistry.ReadCommandAsync(value.GetProperty("commandName").GetString()!, value.GetProperty("command"), context);

    // Key readers for model references.
    public static long KeyInt64(JsonElement e) => e.ValueKind == JsonValueKind.Number ? e.GetInt64() : long.Parse(e.GetString()!, CultureInfo.InvariantCulture);

    public static int KeyInt32(JsonElement e) => checked((int)KeyInt64(e));

    public static string KeyString(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetRawText();

    public static Guid KeyGuid(JsonElement e) => e.GetGuid();
}

/// <summary>Collections the queue can carry without an application JSON context.</summary>
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(List<int>))]
[JsonSerializable(typeof(IReadOnlyList<int>))]
[JsonSerializable(typeof(long[]))]
[JsonSerializable(typeof(List<long>))]
[JsonSerializable(typeof(IReadOnlyList<long>))]
[JsonSerializable(typeof(Guid[]))]
[JsonSerializable(typeof(List<Guid>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, int>))]
[JsonSerializable(typeof(Dictionary<string, long>))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(System.Text.Json.Nodes.JsonObject))]
[JsonSerializable(typeof(System.Text.Json.Nodes.JsonNode))]
[JsonSerializable(typeof(System.Text.Json.Nodes.JsonArray))]
public sealed partial class QueueJsonContext : JsonSerializerContext;

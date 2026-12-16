using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Broadcasting.Server;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Broadcasting;

/// <summary>The keys a connection signs channel authorizations with (Laravel reads them from the default connection).</summary>
/// <param name="Key">The app key (the <c>auth</c> prefix).</param>
/// <param name="Secret">The app secret.</param>
/// <param name="EncryptionMasterKey">The 32-byte master key of encrypted channels, or null.</param>
public sealed record BroadcastCredentials(string Key, string Secret, byte[]? EncryptionMasterKey = null);

/// <summary>Laravel's <c>config/broadcasting.php</c>: named connections and the default.</summary>
public sealed class BroadcastingOptions
{
    private readonly Dictionary<string, Func<IServiceProvider, IBroadcaster>> _connections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BroadcastCredentials> _credentials = new(StringComparer.Ordinal);
    private readonly List<Action<BroadcastChannels>> _channels = [];
    private JsonSerializerOptions? _json;

    /// <summary>The default connection (<c>BROADCAST_CONNECTION</c>). Default <c>null</c>.</summary>
    public string Default { get; set; } = "null";

    /// <summary>The JSON metadata of the event and member-info types (the app's <c>JsonSerializerContext</c>). Web defaults (camelCase).</summary>
    public IJsonTypeInfoResolver? JsonTypeInfoResolver { get; set; }

    /// <summary>A user's id in presence channels when it does not implement <see cref="IBroadcastIdentifiable"/>.</summary>
    public Func<object, string?>? UserIdentifier { get; set; }

    /// <summary>The capacity of the in-process broadcast queue.</summary>
    public int QueueCapacity { get; set; } = 10_000;

    /// <summary>How long queuing waits for room in a full in-process queue before the broadcast is dropped (and logged).</summary>
    public TimeSpan QueueFullWait { get; set; } = TimeSpan.FromSeconds(1);

    internal IReadOnlyDictionary<string, Func<IServiceProvider, IBroadcaster>> Connections => _connections;

    internal IReadOnlyList<Action<BroadcastChannels>> ChannelRegistrations => _channels;

    /// <summary>Adds a connection with a custom driver (Laravel's <c>Broadcast::extend</c>).</summary>
    public BroadcastingOptions Extend(string name, Func<IServiceProvider, IBroadcaster> factory, BroadcastCredentials? credentials = null)
    {
        _connections[name] = factory;
        if (credentials is not null)
            _credentials[name] = credentials;
        return this;
    }

    /// <summary>A <c>pusher</c> (or <c>reverb</c>) connection: events go to a Pusher-protocol server's HTTP API.</summary>
    public BroadcastingOptions AddPusher(string name, PusherConnectionOptions options)
        => Extend(name, sp => new PusherBroadcaster(options, sp.GetService<IHttpClientFactoryLite>()?.Create() ?? SharedHttp.Client),
            new BroadcastCredentials(options.Key, options.Secret, options.EncryptionMasterKey));

    /// <summary>A <c>laranet</c> connection: the websocket server running in this process.</summary>
    public BroadcastingOptions AddServer(string name, BroadcastApplication app, byte[]? encryptionMasterKey = null)
        => Extend(name, sp => new ServerBroadcaster(sp.GetRequiredService<BroadcastServer>(), app.Id, encryptionMasterKey),
            new BroadcastCredentials(app.Key, app.Secret, encryptionMasterKey));

    /// <summary>A <c>log</c> connection.</summary>
    public BroadcastingOptions AddLog(string name = "log")
        => Extend(name, sp => new LogBroadcaster(sp.GetService<ILoggerFactory>()?.CreateLogger("LaraNet.Broadcasting") ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));

    /// <summary>Registers channel authorization rules (Laravel's <c>routes/channels.php</c>).</summary>
    public BroadcastingOptions Channels(Action<BroadcastChannels> register)
    {
        _channels.Add(register);
        return this;
    }

    internal BroadcastCredentials? CredentialsFor(string name) => _credentials.GetValueOrDefault(name);

    /// <summary>The serializer options payloads and member info are written with.</summary>
    public JsonSerializerOptions JsonOptions => _json ??= new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = JsonTypeInfoResolver is { } app
            ? System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine(app, BroadcastJsonContext.Default)
            : BroadcastJsonContext.Default,
    };

    private static class SharedHttp
    {
        public static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(10) };
    }
}

/// <summary>Supplies the <see cref="HttpClient"/> of the <c>pusher</c> driver (tests and apps that pool clients).</summary>
public interface IHttpClientFactoryLite
{
    HttpClient Create();
}

[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class BroadcastJsonContext : JsonSerializerContext;

/// <summary>The <c>Broadcast</c> facade and <c>broadcast()</c> helper.</summary>
public interface IBroadcastManager
{
    /// <summary>A named connection (<c>Broadcast::connection($name)</c>); null is the default.</summary>
    IBroadcaster Connection(string? name = null);

    /// <summary><c>broadcast($event)</c>: await the result (or call <c>ToOthers(request)</c> first).</summary>
    PendingBroadcast Event(IShouldBroadcast @event);

    /// <summary>An anonymous event on <paramref name="channels"/> (<c>Broadcast::on(...)</c>).</summary>
    AnonymousEvent On(params Channel[] channels);

    /// <summary><c>Broadcast::private($channel)</c>.</summary>
    AnonymousEvent Private(string channel);

    /// <summary><c>Broadcast::presence($channel)</c>.</summary>
    AnonymousEvent Presence(string channel);

    /// <summary>The <c>X-Socket-ID</c> of <paramref name="request"/> (<c>Broadcast::socket()</c>).</summary>
    string? Socket(Request request);

    /// <summary><c>Broadcast::queue($event)</c>: now-events are sent at once, others go to the broadcast queue.</summary>
    Task QueueAsync(IShouldBroadcast @event, IReadOnlyList<string?>? connections = null, CancellationToken cancellationToken = default);

    /// <summary>The broadcast job (<c>BroadcastEvent::handle</c>): sends the event on each of its connections.</summary>
    Task BroadcastNowAsync(IShouldBroadcast @event, IReadOnlyList<string?>? connections = null, CancellationToken cancellationToken = default);

    /// <summary>The channel authorization rules.</summary>
    BroadcastChannels Channels { get; }

    /// <summary>The options.</summary>
    BroadcastingOptions Options { get; }
}

/// <summary>The default <see cref="IBroadcastManager"/>.</summary>
public sealed class BroadcastManager : IBroadcastManager
{
    private readonly IServiceProvider _services;
    private readonly Dictionary<string, IBroadcaster> _resolved = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly ILogger? _logger;

    public BroadcastManager(BroadcastingOptions options, IServiceProvider services, BroadcastChannels channels)
    {
        Options = options;
        _services = services;
        Channels = channels;
        // The public AuthorizeAsync judges member info as JSON, as the endpoint does (V1-NIT-5).
        channels.Serializer ??= Serialize;
        _logger = services.GetService<ILoggerFactory>()?.CreateLogger("LaraNet.Broadcasting");
    }

    public BroadcastingOptions Options { get; }

    public BroadcastChannels Channels { get; }

    public IBroadcaster Connection(string? name = null)
    {
        name ??= Options.Default;
        lock (_gate)
        {
            if (_resolved.TryGetValue(name, out var existing))
                return existing;
            IBroadcaster broadcaster = name switch
            {
                _ when Options.Connections.TryGetValue(name, out var factory) => factory(_services),
                "null" => NullBroadcaster.Instance,
                "log" => new LogBroadcaster(_logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
                _ => throw new InvalidOperationException($"Broadcast connection [{name}] is not defined."),
            };
            _resolved[name] = broadcaster;
            return broadcaster;
        }
    }

    /// <summary>The credentials auth responses are signed with: the default connection's.</summary>
    public BroadcastCredentials? Credentials => Options.CredentialsFor(Options.Default);

    public PendingBroadcast Event(IShouldBroadcast @event) => new(this, @event);

    public AnonymousEvent On(params Channel[] channels) => new(this, channels);

    public AnonymousEvent Private(string channel) => On(new PrivateChannel(channel));

    public AnonymousEvent Presence(string channel) => On(new PresenceChannel(channel));

    public string? Socket(Request request) => request.Header("X-Socket-ID");

    /// <summary>Laravel's event dispatcher for a broadcast event: <c>broadcastWhen()</c>, then <c>queue()</c>.</summary>
    internal Task DispatchAsync(IShouldBroadcast @event, IReadOnlyList<string?>? connections, bool now, CancellationToken cancellationToken)
    {
        if (!@event.BroadcastWhen())
            return Task.CompletedTask;
        return now ? RescueAsync(@event, () => BroadcastNowAsync(@event, connections, cancellationToken)) : QueueAsync(@event, connections, cancellationToken);
    }

    public Task QueueAsync(IShouldBroadcast @event, IReadOnlyList<string?>? connections = null, CancellationToken cancellationToken = default)
    {
        if (@event is IShouldBroadcastNow || @event is AnonymousEvent { ShouldBroadcastNow: true })
            return RescueAsync(@event, () => BroadcastNowAsync(@event, connections, cancellationToken));
        var queue = _services.GetService<IBroadcastQueue>();
        if (queue is null)
            return RescueAsync(@event, () => BroadcastNowAsync(@event, connections, cancellationToken));
        return RescueAsync(@event, () => queue.EnqueueAsync(new QueuedBroadcast(@event, @event.BroadcastQueue, connections), cancellationToken).AsTask());
    }

    private async Task RescueAsync(IShouldBroadcast @event, Func<Task> send)
    {
        if (@event is not IShouldRescue)
        {
            await send().ConfigureAwait(false);
            return;
        }
        try
        {
            await send().ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _logger?.LogError(error, "Broadcasting {Event} failed and was rescued", @event.GetType().Name);
        }
    }

    public async Task BroadcastNowAsync(IShouldBroadcast @event, IReadOnlyList<string?>? connections = null, CancellationToken cancellationToken = default)
    {
        var name = EventName(@event);
        var channels = @event.BroadcastOn();
        if (channels.Count == 0)
            return;
        var names = channels.Select(c => c.Name).ToArray();
        var payload = Payload(@event);
        var socket = (@event as IInteractsWithSockets)?.Socket;
        foreach (var connection in connections ?? @event.BroadcastConnections() ?? [null])
            await Connection(connection).BroadcastAsync(names, name, payload, socket, cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>broadcastAs()</c>, else the type's full name with <c>.</c> as <c>\</c>.</summary>
    public static string EventName(IShouldBroadcast @event)
        => @event.BroadcastAs() ?? DefaultEventName(@event.GetType());

    /// <summary>The default event name for <paramref name="type"/>: <c>Publishing\App\Events\PostPublished</c>.</summary>
    public static string DefaultEventName(Type type) => (type.FullName ?? type.Name).Replace('.', '\\').Replace('+', '\\');

    /// <summary>
    /// <c>broadcastWith()</c>, else the event's public properties through the JSON metadata, without
    /// <c>broadcastQueue</c> and <c>socket</c> (Laravel's <c>getPayloadFromEvent</c>).
    /// </summary>
    public JsonObject Payload(IShouldBroadcast @event)
    {
        if (@event.BroadcastWith() is { } with)
            return (JsonObject)with.DeepClone();
        JsonTypeInfo info;
        try
        {
            info = Options.JsonOptions.GetTypeInfo(@event.GetType());
        }
        catch (NotSupportedException error)
        {
            throw new InvalidOperationException(
                $"Broadcasting cannot serialize {@event.GetType().FullName}: register it in your JsonSerializerContext ([JsonSerializable(typeof(...))]) and pass the context to services.AddBroadcasting(o => o.JsonTypeInfoResolver = AppJsonContext.Default), or implement BroadcastWith().",
                error);
        }
        var node = JsonSerializer.SerializeToNode(@event, info) as JsonObject ?? [];
        foreach (var key in node.Select(p => p.Key).ToArray())
        {
            if (string.Equals(key, "broadcastQueue", StringComparison.OrdinalIgnoreCase) || string.Equals(key, "socket", StringComparison.OrdinalIgnoreCase))
                node.Remove(key);
        }
        return node;
    }

    /// <summary>The JSON of a value through the options' metadata (presence member info).</summary>
    internal JsonNode? Serialize(object? value, Type type)
    {
        if (value is null)
            return null;
        if (value is JsonNode node)
            return node.DeepClone();
        return JsonSerializer.SerializeToNode(value, Options.JsonOptions.GetTypeInfo(type));
    }
}

/// <summary>
/// <c>broadcast($event)</c>: Laravel dispatches it when the object is destroyed; here it is sent when awaited.
/// </summary>
public sealed class PendingBroadcast
{
    private readonly BroadcastManager _manager;
    private IReadOnlyList<string?>? _connections;

    internal PendingBroadcast(BroadcastManager manager, IShouldBroadcast @event)
    {
        _manager = manager;
        Event = @event;
    }

    public IShouldBroadcast Event { get; }

    /// <summary>Broadcasts on <paramref name="connection"/> instead of the event's connections (<c>via()</c>).</summary>
    public PendingBroadcast Via(string? connection)
    {
        _connections = [connection];
        return this;
    }

    /// <summary>Skips the socket that made <paramref name="request"/> (<c>toOthers()</c>, from <c>X-Socket-ID</c>).</summary>
    public PendingBroadcast ToOthers(Request request)
    {
        if (Event is IInteractsWithSockets sockets)
            sockets.Socket = _manager.Socket(request);
        return this;
    }

    /// <summary>Sends or queues the event.</summary>
    public Task SendAsync(CancellationToken cancellationToken = default)
        => _manager.DispatchAsync(Event, _connections, now: false, cancellationToken);

    public TaskAwaiter GetAwaiter() => SendAsync().GetAwaiter();
}

/// <summary>Laravel's <c>AnonymousEvent</c>: <c>Broadcast::on('orders.1')->as('Shipped')->with([...])->send()</c>.</summary>
public sealed class AnonymousEvent : IShouldBroadcast, IInteractsWithSockets
{
    private readonly BroadcastManager _manager;
    private readonly Channel[] _channels;
    private string? _name;
    private JsonObject _payload = [];
    private string? _connection;
    private bool _includeCurrentUser = true;
    private Request? _request;

    internal AnonymousEvent(BroadcastManager manager, Channel[] channels)
    {
        _manager = manager;
        _channels = channels;
    }

    public string? Socket { get; set; }

    internal bool ShouldBroadcastNow { get; private set; }

    public AnonymousEvent Via(string connection)
    {
        _connection = connection;
        return this;
    }

    public AnonymousEvent As(string name)
    {
        _name = name;
        return this;
    }

    public AnonymousEvent With(JsonObject payload)
    {
        _payload = payload;
        return this;
    }

    public AnonymousEvent With<T>(T payload, JsonTypeInfo<T> typeInfo)
    {
        _payload = JsonSerializer.SerializeToNode(payload, typeInfo) as JsonObject ?? [];
        return this;
    }

    public AnonymousEvent ToOthers(Request request)
    {
        _includeCurrentUser = false;
        _request = request;
        return this;
    }

    public Task SendNowAsync(CancellationToken cancellationToken = default)
    {
        ShouldBroadcastNow = true;
        return SendAsync(cancellationToken);
    }

    public Task SendAsync(CancellationToken cancellationToken = default)
    {
        var pending = new PendingBroadcast(_manager, this).Via(_connection);
        if (!_includeCurrentUser && _request is not null)
            pending.ToOthers(_request);
        return pending.SendAsync(cancellationToken);
    }

    public IReadOnlyList<Channel> BroadcastOn() => _channels;

    public string? BroadcastAs() => _name ?? nameof(AnonymousEvent);

    public JsonObject? BroadcastWith() => _payload;
}

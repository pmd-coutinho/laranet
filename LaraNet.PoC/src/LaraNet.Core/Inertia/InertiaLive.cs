using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Inertia;

/// <summary>One <c>-&gt;live($on, $channel)</c> call: its events and channels, resolved when the page is built.</summary>
internal sealed record LiveDeclaration(object[] Events, object[] Channels);

/// <summary>A channel a live prop listens on: <c>{"name": "posts", "type": "private"}</c>.</summary>
public sealed record LiveChannel(string Name, string Type);

/// <summary>A live prop's listener: a channel and the events on it that refresh the prop.</summary>
public sealed record LiveListener(LiveChannel Channel, List<string> Events);

/// <summary>
/// Inertia v3 live props, as <c>inertia-laravel</c>'s <c>HasLiveUpdates</c> defines them. A live prop lists the
/// broadcast events that refresh it in the page's <c>liveProps</c>; the client subscribes through Echo and, when one
/// arrives, reloads the prop (or takes the value from the event's <c>__inertia.props</c>).
/// </summary>
public static class InertiaLive
{
    private static readonly (string Type, string Prefix)[] Prefixes =
        [("public", ""), ("private", "private-"), ("presence", "presence-"), ("encrypted-private", "private-encrypted-")];

    /// <summary>
    /// Refreshes the prop when <paramref name="on"/> is broadcast (<c>-&gt;live($on, $channel, $throttle)</c>).
    /// <paramref name="on"/> is an event name, an event type, an <see cref="IShouldBroadcast"/> instance or a list of
    /// them; <paramref name="channel"/> is a name (a public channel), a <see cref="Channel"/>, an
    /// <see cref="IHasBroadcastChannel"/> or a list. Without a channel, an event instance's <c>BroadcastOn()</c> is used.
    /// <paramref name="throttle"/> is the client's minimum interval between reloads, in milliseconds.
    /// </summary>
    public static TProp Live<TProp>(this TProp prop, object? on = null, object? channel = null, int? throttle = null) where TProp : InertiaProp
    {
        if (!prop.SupportsLive)
            throw new InvalidOperationException($"Live() is not supported on {prop.Kind} props, as in the Laravel adapter.");
        if (prop.IsMergeable && prop.MergeEnabled)
            throw new InvalidOperationException("Live updates are not supported on merge properties.");
        (prop.LiveDeclarations ??= []).Add(new LiveDeclaration(Wrap(on), Wrap(channel)));
        if (throttle is not null)
            prop.LiveThrottle = throttle;
        return prop;
    }

    internal static void RejectMergeOnLive(InertiaProp prop)
    {
        if (prop.IsLive)
            throw new InvalidOperationException("Live updates are not supported on merge properties.");
    }

    /// <summary>The prop's listeners (<c>liveListeners()</c>): one per channel, its events deduplicated in order.</summary>
    public static IReadOnlyList<LiveListener> Listeners(InertiaProp prop)
    {
        var declarations = prop.LiveDeclarations ?? [];
        if (!declarations.Any(static d => d.Events.Length > 0))
            throw new InvalidOperationException("A live property must listen for at least one event. Pass the event to the [on] argument.");

        var listeners = new List<(string Key, LiveListener Listener)>();
        foreach (var declaration in declarations)
        {
            foreach (var @event in declaration.Events)
            {
                var name = EventName(@event);
                var channels = declaration.Channels.Length > 0 ? declaration.Channels : ChannelsFromEvent(@event);
                foreach (var channel in channels)
                {
                    var resolved = ResolveChannel(channel);
                    var key = resolved.Type + ":" + resolved.Name;
                    var index = listeners.FindIndex(l => l.Key == key);
                    if (index < 0)
                    {
                        listeners.Add((key, new LiveListener(resolved, [name])));
                    }
                    else if (!listeners[index].Listener.Events.Contains(name))
                    {
                        listeners[index].Listener.Events.Add(name);
                    }
                }
            }
        }
        return listeners.Select(static l => l.Listener).ToList();
    }

    private static string EventName(object @event) => @event switch
    {
        string name => name,
        IShouldBroadcast instance => BroadcastManager.EventName(instance),
        // Laravel reads broadcastAs() off an instance built without its constructor; .NET cannot without
        // reflection, so a type gives its default name: pass an instance or the name when broadcastAs() differs.
        Type type => BroadcastManager.DefaultEventName(type),
        _ => throw new InvalidOperationException($"A live event must be a name, an event type or an IShouldBroadcast instance, not {@event.GetType().Name}."),
    };

    private static object[] ChannelsFromEvent(object @event)
    {
        if (@event is string name)
            throw new InvalidOperationException($"Unable to resolve the channels for the [{name}] event because it was given as a string. Pass the [channel] argument, or pass an event instance to the [on] argument.");
        if (@event is Type type)
            throw new InvalidOperationException($"Unable to resolve the channels for the [{type.FullName}] event because it was given as a type. Pass the [channel] argument, or pass an event instance to the [on] argument.");
        var channels = ((IShouldBroadcast)@event).BroadcastOn();
        if (channels.Count == 0)
            throw new InvalidOperationException($"The [{@event.GetType().FullName}] event does not broadcast on any channels. Pass the [channel] argument instead.");
        return channels.Cast<object>().ToArray();
    }

    private static LiveChannel ResolveChannel(object channel)
    {
        if (channel is IHasBroadcastChannel model)
            channel = model.BroadcastChannel();
        if (channel is string name)
            return new LiveChannel(name, "public"); // A bare string is a public channel, as Laravel's broadcaster sees it.
        if (channel is not Channel typed)
            throw new InvalidOperationException($"A live channel must be a name, a Channel or an IHasBroadcastChannel, not {channel.GetType().Name}.");
        var type = typed switch
        {
            EncryptedPrivateChannel => "encrypted-private",
            PresenceChannel => "presence",
            PrivateChannel => "private",
            _ => "public",
        };
        var prefix = Prefixes.First(p => p.Type == type).Prefix;
        var resolved = prefix.Length > 0 && typed.Name.StartsWith(prefix, StringComparison.Ordinal) ? typed.Name[prefix.Length..] : typed.Name;
        return new LiveChannel(resolved, type);
    }

    private static object[] Wrap(object? value) => value switch
    {
        null => [],
        string or Type or Channel or IShouldBroadcast or IHasBroadcastChannel => [value],
        IEnumerable list => list.Cast<object>().Where(static v => v is not null).ToArray(),
        _ => [value],
    };

    internal static void Write(Utf8JsonWriter writer, IReadOnlyList<LiveListener> listeners, int? throttle)
    {
        writer.WriteStartObject();
        writer.WriteStartArray("listeners");
        foreach (var listener in listeners)
        {
            writer.WriteStartObject();
            writer.WriteStartObject("channel");
            writer.WriteString("name", listener.Channel.Name);
            writer.WriteString("type", listener.Channel.Type);
            writer.WriteEndObject();
            writer.WriteStartArray("events");
            foreach (var @event in listener.Events)
                writer.WriteStringValue(@event);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        if (throttle is { } ms)
            writer.WriteNumber("throttle", ms);
        writer.WriteEndObject();
    }
}

public static partial class Inertia
{
    /// <summary>A closure the client reloads when <paramref name="on"/> is broadcast (<c>Inertia::live()</c>).</summary>
    public static InertiaProp<T> Live<T>(Func<T> callback, object? on = null, object? channel = null, int? throttle = null)
        => new InertiaProp<T>(InertiaPropKind.Live, Wrap(callback)).Live(on, channel, throttle);

    public static InertiaProp<T> Live<T>(Func<Task<T>> callback, object? on = null, object? channel = null, int? throttle = null)
        => new InertiaProp<T>(InertiaPropKind.Live, Wrap(callback)).Live(on, channel, throttle);

    public static InertiaProp<T> Live<T>(Func<CancellationToken, Task<T>> callback, object? on = null, object? channel = null, int? throttle = null)
        => new InertiaProp<T>(InertiaPropKind.Live, Wrap(callback)).Live(on, channel, throttle);

    /// <summary>
    /// The payload that delivers props by value with a broadcast (<c>Inertia::broadcastProps()</c>):
    /// <c>{"__inertia":{"props":{...}}}</c>. Every prop resolves (deferred and optional ones too); a rescued deferred
    /// prop is left out. Send it as an event's <c>BroadcastWith()</c>, or with <c>Broadcast.On(...).With(payload)</c>.
    /// </summary>
    public static async ValueTask<JsonObject> BroadcastPropsAsync(IServiceProvider services, InertiaProps props, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(props);
        var options = services.GetService<InertiaOptions>()
            ?? throw new InvalidOperationException("Inertia is not configured: call services.AddInertia(...).");
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger("LaraNet.Inertia");
        var request = Request.Create("GET", "/", aborted: cancellationToken);
        request.Services = services;
        var resolver = new PropsResolver(request, string.Empty, options, logger);
        var resolved = await resolver.ResolveBroadcastPropsAsync(props, cancellationToken).ConfigureAwait(false);
        var page = new InertiaPage(string.Empty, resolved, string.Empty, string.Empty, new PageMetadata(), false, false, false, false, null, options.JsonOptions);
        return new JsonObject { ["__inertia"] = new JsonObject { ["props"] = page.PropsAsJson().DeepClone() } };
    }
}

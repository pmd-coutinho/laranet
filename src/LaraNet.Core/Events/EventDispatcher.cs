using System.Collections.Concurrent;
using LaraNet.Core.Http;
using LaraNet.Core.Queue;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LaraNet.Core.Events;

/// <summary>
/// The event dispatcher (Laravel's <c>Illuminate\Events\Dispatcher</c>). M13 added it for the cache events with
/// synchronous closures; M16 makes it Laravel's: class listeners resolved from DI and found by the source generator,
/// queued listeners (<see cref="IShouldQueue"/>), events and listeners that wait for the transaction to commit,
/// subscribers, wildcard and string events, <c>until</c>, and <c>push</c>/<c>flush</c>.
/// </summary>
public interface IEventDispatcher
{
    /// <summary>Calls the listeners of <typeparamref name="TEvent"/>, then the wildcard listeners, then those of its base types and interfaces.</summary>
    void Dispatch<TEvent>(TEvent @event) where TEvent : class;

    /// <summary>
    /// True when a listener would receive <typeparamref name="TEvent"/>. Callers check it first so an event nobody
    /// listens to is never allocated.
    /// </summary>
    bool HasListeners<TEvent>() where TEvent : class;
}

/// <summary>An event to dispatch only after the open transaction commits (Laravel's <c>ShouldDispatchAfterCommit</c>).</summary>
public interface IShouldDispatchAfterCommit;

/// <summary>A listener that runs only after the open transaction commits (Laravel's <c>ShouldHandleEventsAfterCommit</c>).</summary>
public interface IShouldHandleEventsAfterCommit;

/// <summary>
/// Marks a listener class for the source generator (Laravel's event discovery finds listeners by their
/// <c>handle</c> methods). Each public <c>Handle</c>/<c>HandleAsync</c> method whose first parameter is the event
/// listens to that event; the other parameters come from DI, as do the constructor's.
/// </summary>
public interface IListener;

/// <summary>
/// The options of a queued listener (Laravel's listener properties <c>$connection</c>, <c>$queue</c>,
/// <c>$delay</c>, <c>$tries</c>, ... and methods <c>viaConnection()</c>, <c>viaQueue()</c>, <c>withDelay()</c>,
/// <c>shouldQueue()</c>, <c>middleware()</c>). Every member has Laravel's default.
/// </summary>
public interface IQueuedListenerOptions
{
    string? ViaConnection(object @event) => null;

    string? ViaQueue(object @event) => null;

    TimeSpan? WithDelay(object @event) => null;

    /// <summary>False skips queueing this event (<c>shouldQueue($event)</c>).</summary>
    bool ShouldQueue(object @event) => true;

    int? Tries => null;

    int? MaxExceptions => null;

    int? Timeout => null;

    bool FailOnTimeout => false;

    int[]? Backoff => null;

    DateTimeOffset? RetryUntil => null;

    bool? AfterCommit => null;

    IEnumerable<IJobMiddleware> Middleware(object @event) => [];
}

/// <summary>An event subscriber (Laravel's subscriber class with <c>subscribe($events)</c>).</summary>
public interface IEventSubscriber
{
    void Subscribe(EventDispatcher events);
}

/// <summary>A string event's payload, for wildcard listeners (Laravel passes the event name and the payload array).</summary>
public sealed record StringEvent(string Name, object?[] Payload);

/// <summary>The default <see cref="IEventDispatcher"/>. Thread-safe; listeners may be added at any time.</summary>
public sealed partial class EventDispatcher : IEventDispatcher
{
    private readonly ConcurrentDictionary<Type, Listener[]> _typed = new();
    private readonly ConcurrentDictionary<string, Listener[]> _named = new(StringComparer.Ordinal);
    private (string Pattern, Listener Listener)[] _wildcards = [];
    private (Action<object> Callback, Func<Type, bool>? Filter)[] _all = [];
    private readonly ConcurrentDictionary<Type, Listener[]> _resolved = new();
    private readonly Lock _gate = new();

    /// <summary>Creates the scope class listeners run in when a dispatch passes no services (set when the container first resolves the queue or <see cref="IEvents"/>).</summary>
    public IServiceScopeFactory? ScopeFactory { get; set; }

    // ---- Registration ---------------------------------------------------------------------------------------

    /// <summary>Calls <paramref name="listener"/> for every dispatched <typeparamref name="TEvent"/>.</summary>
    public EventDispatcher Listen<TEvent>(Action<TEvent> listener) where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(listener);
        return AddTyped(typeof(TEvent), new SyncListener(o => listener((TEvent)o)));
    }

    /// <summary>
    /// Subscribes <paramref name="listener"/> for <typeparamref name="TEvent"/> and returns a handle that
    /// unsubscribes it when disposed.
    /// </summary>
    public IDisposable Subscribe<TEvent>(Action<TEvent> listener) where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(listener);
        var entry = new SyncListener(o => listener((TEvent)o));
        AddTyped(typeof(TEvent), entry);
        return new Subscription(this, typeof(TEvent), entry);
    }

    /// <summary>
    /// Subscribes <paramref name="listener"/> for <typeparamref name="TEvent"/> while signaling to event producers
    /// (such as <c>QueryEventsInterceptor</c>) that this listener does not require expensive optional event details
    /// (such as SQL parameter arrays) unless another listener needs them.
    /// </summary>
    public IDisposable SubscribeWithoutDetails<TEvent>(Action<TEvent> listener) where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(listener);
        var entry = new SyncListener(o => listener((TEvent)o), requiresDetails: false);
        AddTyped(typeof(TEvent), entry);
        return new Subscription(this, typeof(TEvent), entry);
    }

    private void RemoveTyped(Type type, Listener listener)
    {
        lock (_gate)
        {
            if (!_typed.TryGetValue(type, out var existing))
                return;

            var remaining = Array.FindAll(existing, l => !ReferenceEquals(l, listener));
            if (remaining.Length == 0)
                _typed.TryRemove(type, out _);
            else
                _typed[type] = remaining;
            _resolved.Clear();
        }
    }

    private sealed class Subscription(EventDispatcher dispatcher, Type type, Listener listener) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                dispatcher.RemoveTyped(type, listener);
        }
    }

    /// <summary>A listener whose <c>false</c> stops the remaining listeners, and whose non-null result <c>until</c> returns.</summary>
    public EventDispatcher Listen<TEvent>(Func<TEvent, object?> listener) where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(listener);
        return AddTyped(typeof(TEvent), new FuncListener(o => listener((TEvent)o)));
    }

    /// <summary>An asynchronous closure listener.</summary>
    public EventDispatcher Listen<TEvent>(Func<TEvent, CancellationToken, ValueTask> listener) where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(listener);
        return AddTyped(typeof(TEvent), new AsyncListener((o, ct) => listener((TEvent)o, ct)));
    }

    /// <summary>A class listener (found by the source generator), created from the dispatching scope for each event.</summary>
    public EventDispatcher Listen<TEvent, TListener>() where TEvent : class where TListener : class
        => Listen(typeof(TEvent), typeof(TListener));

    /// <summary>A class listener for an event type.</summary>
    public EventDispatcher Listen(Type eventType, Type listenerType)
    {
        var descriptor = QueueRegistry.Get(listenerType);
        if (descriptor.Kind != QueueableKind.Listener)
            throw new ArgumentException($"{listenerType} is not a listener (implement LaraNet.Core.Events.IListener).", nameof(listenerType));
        return AddTyped(eventType, new ClassListener(descriptor));
    }

    /// <summary>Every event a class listener's <c>Handle</c> methods take (Laravel's <c>Event::listen(Listener::class)</c>).</summary>
    public EventDispatcher Listen(Type listenerType)
    {
        var descriptor = QueueRegistry.Get(listenerType);
        foreach (var handler in descriptor.Handlers.DistinctBy(static h => h.EventType))
            AddTyped(handler.EventType, new ClassListener(descriptor));
        return this;
    }

    /// <summary>
    /// A listener for a string event, or a wildcard pattern (<c>*</c> matches anything) over string events and class
    /// events' full names (Laravel's <c>Event::listen('orders.*', fn ($name, $payload) => ...)</c>).
    /// </summary>
    public EventDispatcher Listen(string eventName, Action<string, object?[]> listener)
    {
        ArgumentNullException.ThrowIfNull(eventName);
        ArgumentNullException.ThrowIfNull(listener);
        var entry = new WildcardListener((name, payload) =>
        {
            listener(name, payload);
            return null;
        });
        return AddNamed(eventName, entry);
    }

    /// <summary>A string-event listener that can halt propagation (<c>false</c>) or answer <c>until</c>.</summary>
    public EventDispatcher Listen(string eventName, Func<string, object?[], object?> listener)
    {
        ArgumentNullException.ThrowIfNull(eventName);
        ArgumentNullException.ThrowIfNull(listener);
        return AddNamed(eventName, new WildcardListener(listener));
    }

    /// <summary>Calls <paramref name="listener"/> for every event of any type (Laravel's <c>Event::listen('*', ...)</c>).</summary>
    public EventDispatcher ListenToAll(Action<object> listener) => ListenToAll(listener, null);

    /// <summary>
    /// Calls <paramref name="listener"/> for every event whose type satisfies <paramref name="typeFilter"/>
    /// (or every event when <paramref name="typeFilter"/> is <c>null</c>).
    /// </summary>
    public EventDispatcher ListenToAll(Action<object> listener, Func<Type, bool>? typeFilter)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_gate)
            _all = [.. _all, (listener, typeFilter)];
        return this;
    }

    /// <summary>Registers a subscriber's listeners (<c>Event::subscribe</c>).</summary>
    public EventDispatcher Subscribe(IEventSubscriber subscriber)
    {
        ArgumentNullException.ThrowIfNull(subscriber);
        subscriber.Subscribe(this);
        return this;
    }

    private EventDispatcher AddTyped(Type type, Listener listener)
    {
        lock (_gate)
        {
            var current = _typed.TryGetValue(type, out var existing) ? existing : [];
            _typed[type] = [.. current, listener];
            _resolved.Clear();
        }
        return this;
    }

    private EventDispatcher AddNamed(string name, Listener listener)
    {
        lock (_gate)
        {
            if (name.Contains('*'))
            {
                _wildcards = [.. _wildcards, (name, listener)];
                _resolved.Clear();
            }
            else
            {
                var current = _named.TryGetValue(name, out var existing) ? existing : [];
                _named[name] = [.. current, listener];
            }
        }
        return this;
    }

    /// <summary>Removes every listener for <typeparamref name="TEvent"/> (Laravel's <c>Event::forget</c>).</summary>
    public void Forget<TEvent>() where TEvent : class
    {
        lock (_gate)
        {
            _typed.TryRemove(typeof(TEvent), out _);
            _resolved.Clear();
        }
    }

    /// <summary>Removes the listeners of a string event or wildcard pattern.</summary>
    public void Forget(string eventName)
    {
        lock (_gate)
        {
            if (eventName.Contains('*'))
                _wildcards = [.. _wildcards.Where(w => w.Pattern != eventName)];
            else
                _named.TryRemove(eventName, out _);
            _resolved.Clear();
        }
    }

    /// <summary>Queues a string event to be dispatched by <see cref="Flush"/> (<c>push()</c>).</summary>
    public void Push(string eventName, params object?[] payload)
        => Listen(eventName + "_pushed", (_, _) => Dispatch(eventName, payload));

    /// <summary>Dispatches the events pushed for <paramref name="eventName"/> (<c>flush()</c>).</summary>
    public void Flush(string eventName) => Dispatch(eventName + "_pushed");

    /// <summary>Forgets every pushed event (<c>forgetPushed()</c>).</summary>
    public void ForgetPushed()
    {
        lock (_gate)
        {
            foreach (var key in _named.Keys.Where(static k => k.EndsWith("_pushed", StringComparison.Ordinal)).ToList())
                _named.TryRemove(key, out _);
        }
    }

    // ---- Queries --------------------------------------------------------------------------------------------

    public bool HasListeners<TEvent>() where TEvent : class
        => (TestingHooks.On && MayBeFaked(typeof(TEvent), NameOf(typeof(TEvent)))) || HasAllListenerFor(typeof(TEvent)) || ListenersFor(typeof(TEvent)).Length > 0;

    internal bool HasDirectOrWildcardListeners<TEvent>() where TEvent : class
        => HasAllListenerFor(typeof(TEvent)) || ListenersFor(typeof(TEvent)).Length > 0;

    /// <summary>
    /// True when at least one listener for <typeparamref name="TEvent"/> requires full optional details
    /// (e.g. SQL bound parameters in <c>QueryExecuted</c>). Returns <c>false</c> when only listeners registered
    /// via <see cref="SubscribeWithoutDetails{TEvent}"/> are attached.
    /// </summary>
    public bool HasListenersRequiringDetails<TEvent>() where TEvent : class
    {
        if ((TestingHooks.On && MayBeFaked(typeof(TEvent), NameOf(typeof(TEvent)))) || HasAllListenerFor(typeof(TEvent)))
            return true;
        var listeners = ListenersFor(typeof(TEvent));
        for (var i = 0; i < listeners.Length; i++)
        {
            if (listeners[i].RequiresDetails)
                return true;
        }
        return false;
    }

    private bool HasAllListenerFor(Type eventType)
    {
        var all = _all;
        for (var i = 0; i < all.Length; i++)
        {
            var filter = all[i].Filter;
            if (filter is null || filter(eventType))
                return true;
        }
        return false;
    }

    /// <summary>True when a string event has listeners, wildcard ones included.</summary>
    public bool HasListeners(string eventName)
        => (TestingHooks.On && MayBeFaked(null, eventName)) || _named.ContainsKey(eventName) || HasWildcardListeners(eventName) || _all.Length > 0;

    /// <summary>True when a wildcard pattern matches <paramref name="eventName"/>.</summary>
    public bool HasWildcardListeners(string eventName) => _wildcards.Any(w => Matches(w.Pattern, eventName));

    /// <summary>The number of listeners an event type has, wildcard ones included (<c>getListeners()</c>).</summary>
    public int ListenerCount(Type eventType)
    {
        var allCount = 0;
        var all = _all;
        for (var i = 0; i < all.Length; i++)
        {
            var filter = all[i].Filter;
            if (filter is null || filter(eventType))
                allCount++;
        }
        return ListenersFor(eventType).Length + _wildcards.Count(w => Matches(w.Pattern, eventType.FullName ?? eventType.Name)) + allCount;
    }

    private Listener[] ListenersFor(Type eventType)
    {
        if (_resolved.TryGetValue(eventType, out var cached))
            return cached;
        // Laravel's getListeners order: the type's own listeners, then the matching wildcards, then the listeners
        // of its base types and interfaces (addInterfaceListeners runs last).
        var list = new List<Listener>();
        if (_typed.TryGetValue(eventType, out var exact))
            list.AddRange(exact);
        var name = eventType.FullName ?? eventType.Name;
        foreach (var (pattern, listener) in _wildcards)
        {
            if (Matches(pattern, name))
                list.Add(new ClassAsWildcard(listener, name));
        }
        foreach (var (type, listeners) in _typed)
        {
            if (type != eventType && type.IsAssignableFrom(eventType))
                list.AddRange(listeners);
        }
        var array = list.ToArray();
        _resolved[eventType] = array;
        return array;
    }

    /// <summary>Laravel's <c>Str::is</c>: <c>*</c> matches any run of characters.</summary>
    public static bool Matches(string pattern, string value)
    {
        if (pattern == value)
            return true;
        if (!pattern.Contains('*'))
            return false;
        var parts = pattern.Split('*');
        var position = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (i == 0)
            {
                if (!value.StartsWith(part, StringComparison.Ordinal))
                    return false;
                position = part.Length;
                continue;
            }
            if (i == parts.Length - 1)
                return value.Length - position >= part.Length && value.EndsWith(part, StringComparison.Ordinal);
            var found = value.IndexOf(part, position, StringComparison.Ordinal);
            if (found < 0)
                return false;
            position = found + part.Length;
        }
        return true;
    }

    // ---- Dispatching ----------------------------------------------------------------------------------------

    /// <summary>
    /// Dispatches synchronously (Laravel's <c>Event::dispatch</c>). Closure listeners run on this thread; class and
    /// queued listeners are created in a new scope from <see cref="ScopeFactory"/>, and an asynchronous listener is waited for. Prefer
    /// <see cref="DispatchAsync{TEvent}"/> from application code.
    /// </summary>
    public void Dispatch<TEvent>(TEvent @event) where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(@event);
        var pending = DispatchCoreAsync(@event, null, halt: false, CancellationToken.None);
        if (!pending.IsCompletedSuccessfully)
            pending.AsTask().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Dispatches with the scope's services (Laravel's <c>event()</c>): class listeners and their dependencies come
    /// from <paramref name="services"/>, queued listeners are pushed through its bus, and
    /// <see cref="IShouldDispatchAfterCommit"/> events and <see cref="IShouldHandleEventsAfterCommit"/> listeners wait
    /// for its open transaction to commit. Returns the listeners' non-null results.
    /// </summary>
    public async ValueTask DispatchAsync<TEvent>(TEvent @event, IServiceProvider? services = null, CancellationToken ct = default) where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(@event);
        await DispatchCoreAsync(@event, services, halt: false, ct).ConfigureAwait(false);
    }

    /// <summary>Dispatches until a listener returns a non-null value, and returns it (<c>Event::until</c>).</summary>
    public object? Until<TEvent>(TEvent @event, IServiceProvider? services = null) where TEvent : class
    {
        var pending = DispatchCoreAsync(@event, services, halt: true, CancellationToken.None);
        return pending.IsCompletedSuccessfully ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
    }

    /// <summary><see cref="Until{TEvent}"/> without blocking: a halting dispatch (model events' <c>creating</c>, ...).</summary>
    public ValueTask<object?> UntilAsync<TEvent>(TEvent @event, IServiceProvider? services = null, CancellationToken ct = default) where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(@event);
        return DispatchCoreAsync(@event, services, halt: true, ct);
    }

    /// <summary><see cref="Dispatch(string, object?[])"/> without blocking.</summary>
    public async ValueTask DispatchAsync(string eventName, params object?[] payload)
        => await DispatchNamedAsync(eventName, payload, halt: false).ConfigureAwait(false);

    /// <summary><see cref="Until(string, object?[])"/> without blocking.</summary>
    public ValueTask<object?> UntilAsync(string eventName, params object?[] payload) => DispatchNamedAsync(eventName, payload, halt: true);

    /// <summary>Dispatches a string event with a payload (<c>Event::dispatch('name', [...])</c>).</summary>
    public void Dispatch(string eventName, params object?[] payload)
    {
        var pending = DispatchNamedAsync(eventName, payload, halt: false);
        if (!pending.IsCompletedSuccessfully)
            pending.AsTask().GetAwaiter().GetResult();
    }

    /// <summary><see cref="Until{TEvent}"/> for a string event.</summary>
    public object? Until(string eventName, params object?[] payload)
    {
        var pending = DispatchNamedAsync(eventName, payload, halt: true);
        return pending.IsCompletedSuccessfully ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
    }

    private async ValueTask<object?> DispatchNamedAsync(string eventName, object?[] payload, bool halt)
    {
        if (TestingHooks.On && RecordedByFake(null, eventName, new StringEvent(eventName, payload), payload))
            return null; // M19: faked (Event::fake); until() returns null
        var listeners = new List<Listener>();
        if (_named.TryGetValue(eventName, out var exact))
            listeners.AddRange(exact);
        foreach (var (pattern, listener) in _wildcards)
            if (Matches(pattern, eventName))
                listeners.Add(listener);
        var context = new DispatchContext(this, eventName, new StringEvent(eventName, payload), payload, null, CancellationToken.None);
        foreach (var listener in listeners)
        {
            var response = await listener.InvokeAsync(context).ConfigureAwait(false);
            if (halt && response is not null)
                return response;
            if (response is false)
                break;
        }
        var namedType = context.Event.GetType();
        foreach (var (callback, filter) in _all)
        {
            if (filter is null || filter(namedType))
                callback(context.Event);
        }
        return null;
    }

    private ValueTask<object?> DispatchCoreAsync(object @event, IServiceProvider? services, bool halt, CancellationToken ct)
    {
        if (TestingHooks.On && _fake is not null && Faked(@event, services) is { } faked)
            return faked; // M19: faked (Event::fake), after the commit for an after-commit event; until() returns null
        if (@event is IShouldDispatchAfterCommit && Transactions(services) is { InTransaction: true } transactions)
            return DeferInvokeAsync(transactions, @event, services, halt, ct);
        return InvokeListenersAsync(@event, services, halt, ct);
    }

    // The closure lives in its own method: a lambda that captures this method's parameters makes the compiler allocate its
    // display class (56 B) at entry on every call, after-commit event or not. Every dispatch, including each HTTP request's
    // RequestHandled, paid that.
    private ValueTask<object?> DeferInvokeAsync(IDatabaseTransactions transactions, object @event, IServiceProvider? services, bool halt, CancellationToken ct)
        => DeferAsync(transactions, () => InvokeListenersAsync(@event, services, halt, ct));

    private static async ValueTask<object?> DeferAsync(IDatabaseTransactions transactions, Func<ValueTask<object?>> run)
    {
        await transactions.AddCallbackAsync(async () => await run().ConfigureAwait(false)).ConfigureAwait(false);
        return null;
    }

    private ValueTask<object?> InvokeListenersAsync(object @event, IServiceProvider? services, bool halt, CancellationToken ct)
    {
        var eventType = @event.GetType();
        var listeners = ListenersFor(eventType);
        var all = _all;
        if (listeners.Length == 0)
        {
            for (var i = 0; i < all.Length; i++)
            {
                var filter = all[i].Filter;
                if (filter is null || filter(eventType))
                    all[i].Callback(@event);
            }
            return new ValueTask<object?>((object?)null);
        }

        DispatchContext? context = null;
        for (var i = 0; i < listeners.Length; i++)
        {
            if (listeners[i] is SyncListener sync)
            {
                sync.InvokeDirect(@event);
                continue;
            }

            context ??= new DispatchContext(this, eventType.FullName ?? eventType.Name, @event, [@event], services, ct);
            var pending = listeners[i].InvokeAsync(context);
            if (!pending.IsCompletedSuccessfully)
                return ContinueAsync(pending, listeners, i, context, halt, all);
            var response = pending.Result;
            if (halt && response is not null)
                return new ValueTask<object?>(response);
            if (response is false)
                break;
        }
        for (var i = 0; i < all.Length; i++)
        {
            var filter = all[i].Filter;
            if (filter is null || filter(eventType))
                all[i].Callback(@event);
        }
        return new ValueTask<object?>((object?)null);
    }

    private static async ValueTask<object?> ContinueAsync(ValueTask<object?> pending, Listener[] listeners, int index, DispatchContext context, bool halt, (Action<object> Callback, Func<Type, bool>? Filter)[] all)
    {
        var response = await pending.ConfigureAwait(false);
        if (halt && response is not null)
            return response;
        if (response is not false)
        {
            for (var i = index + 1; i < listeners.Length; i++)
            {
                response = await listeners[i].InvokeAsync(context).ConfigureAwait(false);
                if (halt && response is not null)
                    return response;
                if (response is false)
                    break;
            }
        }
        var eventType = context.Event.GetType();
        for (var i = 0; i < all.Length; i++)
        {
            var filter = all[i].Filter;
            if (filter is null || filter(eventType))
                all[i].Callback(context.Event);
        }
        return null;
    }

    internal static IDatabaseTransactions? Transactions(IServiceProvider? services) => DatabaseTransactionContext.Resolve(services);

    // ---- Listeners ------------------------------------------------------------------------------------------

    internal sealed record DispatchContext(EventDispatcher Dispatcher, string Name, object Event, object?[] Payload, IServiceProvider? Services, CancellationToken CancellationToken);

    internal abstract class Listener
    {
        public virtual bool RequiresDetails => true;
        public abstract ValueTask<object?> InvokeAsync(DispatchContext context);
    }

    private sealed class SyncListener(Action<object> action, bool requiresDetails = true) : Listener
    {
        public override bool RequiresDetails => requiresDetails;

        public void InvokeDirect(object @event) => action(@event);

        public override ValueTask<object?> InvokeAsync(DispatchContext context)
        {
            action(context.Event);
            return new ValueTask<object?>((object?)null);
        }
    }

    private sealed class FuncListener(Func<object, object?> func) : Listener
    {
        public override ValueTask<object?> InvokeAsync(DispatchContext context) => new(func(context.Event));
    }

    private sealed class AsyncListener(Func<object, CancellationToken, ValueTask> func) : Listener
    {
        public override async ValueTask<object?> InvokeAsync(DispatchContext context)
        {
            await func(context.Event, context.CancellationToken).ConfigureAwait(false);
            return null;
        }
    }

    private sealed class WildcardListener(Func<string, object?[], object?> func) : Listener
    {
        public override ValueTask<object?> InvokeAsync(DispatchContext context) => new(func(context.Name, context.Payload));
    }

    private sealed class ClassAsWildcard(Listener inner, string name) : Listener
    {
        public Listener Inner => inner;

        public override ValueTask<object?> InvokeAsync(DispatchContext context) => inner.InvokeAsync(context with { Name = name });
    }

    /// <summary>
    /// A generated listener: created from the dispatching scope; queued when it is <see cref="IShouldQueue"/>
    /// (Laravel's <c>queueHandler</c>), deferred when it waits for the commit, else called at once.
    /// </summary>
    private sealed class ClassListener(QueueableDescriptor descriptor) : Listener
    {
        public Type ListenerType => descriptor.Type;

        public override async ValueTask<object?> InvokeAsync(DispatchContext context)
        {
            if (descriptor.Create is null)
                throw new InvalidOperationException($"{descriptor.Name} cannot be created.");
            var services = context.Services;
            AsyncServiceScope? owned = null;
            if (services is null)
            {
                var factory = context.Dispatcher.ScopeFactory
                    ?? throw new InvalidOperationException($"The listener {descriptor.Name} needs services: dispatch with DispatchAsync(event, services) or register the dispatcher with services.AddEvents().");
                owned = factory.CreateAsyncScope();
                services = owned.Value.ServiceProvider;
            }
            try
            {
                var listener = descriptor.Create(services);
                if (listener is IShouldQueue)
                {
                    await QueueListenerAsync(listener, context.Event, services, context.CancellationToken).ConfigureAwait(false);
                    return null;
                }
                if (listener is IShouldHandleEventsAfterCommit && Transactions(services) is { InTransaction: true } transactions && owned is null)
                {
                    await transactions.AddCallbackAsync(async () => await HandleAsync(listener, context.Event, services, context.CancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
                    return null;
                }
                return await HandleAsync(listener, context.Event, services, context.CancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (owned is { } scope)
                    await scope.DisposeAsync().ConfigureAwait(false);
            }
        }

        private async ValueTask<object?> HandleAsync(object listener, object @event, IServiceProvider services, CancellationToken ct)
        {
            var handler = FindHandler(descriptor.Handlers, @event.GetType())
                ?? throw new InvalidOperationException($"{descriptor.Name} has no Handle method for {@event.GetType()}.");
            await handler.Invoke(listener, @event, new QueueInvocation(services, ct) { Event = @event }).ConfigureAwait(false);
            return null;
        }

        private async ValueTask QueueListenerAsync(object listener, object @event, IServiceProvider services, CancellationToken ct)
        {
            var options = listener as IQueuedListenerOptions;
            if (options is not null && !options.ShouldQueue(@event))
                return;
            var job = new CallQueuedListener
            {
                ListenerClass = descriptor.Name,
                Event = @event,
                ListenerTries = options?.Tries,
                ListenerMaxExceptions = options?.MaxExceptions,
                ListenerTimeout = options?.Timeout,
                ListenerFailOnTimeout = options?.FailOnTimeout ?? false,
                ListenerBackoff = options?.Backoff,
                ListenerRetryUntil = options?.RetryUntil,
            };
            job.OnConnection(options?.ViaConnection(@event));
            job.OnQueue(options?.ViaQueue(@event));
            job.Delay(options?.WithDelay(@event));
            if (options?.AfterCommit is { } afterCommit)
                job.DispatchAfterCommit = afterCommit;
            else if (listener is IShouldQueueAfterCommit)
                job.DispatchAfterCommit = true;
            await services.GetRequiredService<IBus>().DispatchToQueueAsync(job, ct).ConfigureAwait(false);
        }
    }

    internal static ListenerHandler? FindHandler(IReadOnlyList<ListenerHandler> handlers, Type eventType)
    {
        foreach (var handler in handlers)
            if (handler.EventType == eventType)
                return handler;
        foreach (var handler in handlers)
            if (handler.EventType.IsAssignableFrom(eventType))
                return handler;
        return null;
    }
}

/// <summary>Helpers on <see cref="IEventDispatcher"/>.</summary>
public static class EventDispatcherExtensions
{
    /// <summary>Dispatches only when something listens (the event is still built by the caller).</summary>
    public static void DispatchIfListened<TEvent>(this IEventDispatcher dispatcher, TEvent @event) where TEvent : class
    {
        if (dispatcher.HasListeners<TEvent>())
            dispatcher.Dispatch(@event);
    }
}

/// <summary>
/// The dispatcher bound to a DI scope (Laravel's <c>Event</c> facade inside a request or job): inject it, or use
/// <c>request.Events()</c>.
/// </summary>
public interface IEvents
{
    /// <summary>Dispatches with this scope's services and transaction (<c>event()</c>).</summary>
    ValueTask DispatchAsync<TEvent>(TEvent @event, CancellationToken ct = default) where TEvent : class;

    /// <summary>Dispatches until a listener answers (<c>Event::until</c>).</summary>
    object? Until<TEvent>(TEvent @event) where TEvent : class;

    /// <summary>The dispatcher itself, for registering listeners.</summary>
    EventDispatcher Dispatcher { get; }
}

internal sealed class ScopedEvents(EventDispatcher dispatcher, IServiceProvider services) : IEvents
{
    public EventDispatcher Dispatcher => dispatcher;

    public ValueTask DispatchAsync<TEvent>(TEvent @event, CancellationToken ct = default) where TEvent : class
        => dispatcher.DispatchAsync(@event, services, ct);

    public object? Until<TEvent>(TEvent @event) where TEvent : class => dispatcher.Until(@event, services);
}

public static class EventServiceCollectionExtensions
{
    /// <summary>
    /// Registers one <see cref="EventDispatcher"/> as <see cref="IEventDispatcher"/>, and the scoped <see cref="IEvents"/>
    /// (once; later calls only run <paramref name="listeners"/> on the same dispatcher).
    /// </summary>
    public static IServiceCollection AddEvents(this IServiceCollection services, Action<EventDispatcher>? listeners = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var existing = services.FirstOrDefault(static d => d.ServiceType == typeof(EventDispatcher) && d.ImplementationInstance is not null);
        var dispatcher = existing?.ImplementationInstance as EventDispatcher ?? new EventDispatcher();
        if (existing is null)
        {
            services.AddSingleton(dispatcher);
            services.TryAddSingleton<IEventDispatcher>(dispatcher);
            services.TryAddScoped<IEvents>(static sp =>
            {
                var d = sp.GetRequiredService<EventDispatcher>();
                d.ScopeFactory ??= sp.GetRequiredService<IServiceScopeFactory>();
                return new ScopedEvents(d, sp);
            });
        }
        listeners?.Invoke(dispatcher);
        return services;
    }
}

/// <summary><c>request.Events()</c>: the request's <see cref="IEvents"/>.</summary>
public static class RequestEventsExtensions
{
    public static IEvents Events(this Http.Request request) => request.Services.GetRequiredService<IEvents>();
}

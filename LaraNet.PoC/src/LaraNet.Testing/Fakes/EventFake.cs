using LaraNet.Core.Events;
using LaraNet.Core.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Testing.Fakes;

/// <summary>
/// Laravel's <c>Event</c> facade's fakes: <c>Event::fake()</c>, <c>Event::fakeExcept()</c>, <c>Event::fakeFor()</c> and
/// <c>Event::fakeExceptFor()</c>. Each fakes one application's event dispatcher; dispose the returned
/// <see cref="EventFake"/>, or the <see cref="TestApplication"/> it was made from, to restore it.
/// </summary>
public static class Event
{
    /// <summary>
    /// <c>Event::fake($eventsToFake)</c>: the application's events are recorded and no listener runs, model events and
    /// <c>until</c> included (which returns null). With <paramref name="eventsToFake"/>, only those events are faked
    /// (the exact class, the event name, or a predicate) and the others are dispatched as usual.
    /// </summary>
    public static EventFake Fake(TestApplication app, params FakeFilter[] eventsToFake)
        => (app ?? throw new ArgumentNullException(nameof(app))).Track(() => Fake(app.Services, eventsToFake));

    /// <inheritdoc cref="Fake(TestApplication, FakeFilter[])"/>
    public static EventFake Fake(IServiceProvider services, params FakeFilter[] eventsToFake)
        => new(Dispatcher(services), eventsToFake, []);

    /// <summary><c>Event::fakeExcept($eventsToAllow)</c>: every event but these is faked.</summary>
    public static EventFake FakeExcept(TestApplication app, params FakeFilter[] eventsToAllow)
        => (app ?? throw new ArgumentNullException(nameof(app))).Track(() => FakeExcept(app.Services, eventsToAllow));

    /// <inheritdoc cref="FakeExcept(TestApplication, FakeFilter[])"/>
    public static EventFake FakeExcept(IServiceProvider services, params FakeFilter[] eventsToAllow)
        => new(Dispatcher(services), [], eventsToAllow);

    /// <summary>
    /// <c>Event::fakeFor($callable, $eventsToFake)</c>: fakes the events while <paramref name="callback"/> runs, then
    /// restores the dispatcher, and returns the callback's result.
    /// </summary>
    public static Task<T> FakeFor<T>(TestApplication app, Func<EventFake, Task<T>> callback, params FakeFilter[] eventsToFake)
        => FakeFor((app ?? throw new ArgumentNullException(nameof(app))).Services, callback, eventsToFake);

    /// <inheritdoc cref="FakeFor{T}(TestApplication, Func{EventFake, Task{T}}, FakeFilter[])"/>
    public static async Task<T> FakeFor<T>(IServiceProvider services, Func<EventFake, Task<T>> callback, params FakeFilter[] eventsToFake)
    {
        ArgumentNullException.ThrowIfNull(callback);
        using var fake = Fake(services, eventsToFake);
        return await callback(fake).ConfigureAwait(false);
    }

    /// <summary><c>Event::fakeExceptFor($callable, $eventsToAllow)</c>: fakes every event but these while <paramref name="callback"/> runs.</summary>
    public static Task<T> FakeExceptFor<T>(TestApplication app, Func<EventFake, Task<T>> callback, params FakeFilter[] eventsToAllow)
        => FakeExceptFor((app ?? throw new ArgumentNullException(nameof(app))).Services, callback, eventsToAllow);

    /// <inheritdoc cref="FakeExceptFor{T}(TestApplication, Func{EventFake, Task{T}}, FakeFilter[])"/>
    public static async Task<T> FakeExceptFor<T>(IServiceProvider services, Func<EventFake, Task<T>> callback, params FakeFilter[] eventsToAllow)
    {
        ArgumentNullException.ThrowIfNull(callback);
        using var fake = FakeExcept(services, eventsToAllow);
        return await callback(fake).ConfigureAwait(false);
    }

    private static EventDispatcher Dispatcher(IServiceProvider services)
        => (services ?? throw new ArgumentNullException(nameof(services))).GetService<EventDispatcher>()
           ?? throw new InvalidOperationException("Event.Fake needs the application's event dispatcher: call services.AddEvents().");
}

/// <summary>
/// Laravel's <c>EventFake</c>: records the events an application dispatches and asserts on them, with Laravel's failure
/// messages. Events are matched by their exact class, as Laravel matches <c>get_class($event)</c>, and named by their
/// full .NET name. Disposing it restores the application's dispatcher.
/// </summary>
public sealed class EventFake : IEventFakeSeam, IDisposable, IOwnedFake
{
    TestApplication? IOwnedFake.Owner { get; set; }

    bool IOwnedFake.IsLive => !_disposed;

    IOwnedFake? IOwnedFake.Previous => _previous as IOwnedFake;

    string IOwnedFake.Facade => "Event";

    private readonly EventDispatcher _dispatcher;
    private readonly IEventFakeSeam? _previous;
    private readonly List<FakeFilter> _eventsToFake;
    private readonly List<FakeFilter> _eventsToDispatch;
    private readonly Lock _gate = new();
    private readonly List<string> _order = [];
    private readonly Dictionary<string, List<Recorded>> _events = new(StringComparer.Ordinal);
    private bool _disposed;

    internal EventFake(EventDispatcher dispatcher, IEnumerable<FakeFilter> eventsToFake, IEnumerable<FakeFilter> eventsToDispatch)
    {
        _dispatcher = dispatcher;
        _eventsToFake = [.. eventsToFake];
        _eventsToDispatch = [.. eventsToDispatch];
        Seams.SwitchOn("Event.Fake");
        // Read and install under the fakes' gate, so TestApplication.Track's check sees every fake installed before it.
        lock (FakeSlots.Gate)
        {
            _previous = dispatcher.Fake;
            dispatcher.Fake = this;
        }
    }

    private sealed record Recorded(object Event, object?[] Payload);

    /// <summary><c>Event::fake()-&gt;except($eventsToDispatch)</c>: these events are dispatched as usual.</summary>
    public EventFake Except(params FakeFilter[] eventsToDispatch)
    {
        lock (_gate)
            _eventsToDispatch.AddRange(eventsToDispatch);
        return this;
    }

    // ------------------------------------------------------------------ assertions

    /// <summary>
    /// <c>assertDispatched($event, $callback)</c>: a <typeparamref name="TEvent"/> was dispatched (and passed
    /// <paramref name="callback"/>).
    /// </summary>
    public void AssertDispatched<TEvent>(Func<TEvent, bool>? callback = null) where TEvent : class
        => Check.That(Dispatched(callback).Count > 0, $"The expected [{FakeNames.Of(typeof(TEvent))}] event was not dispatched.");

    /// <summary><c>assertDispatched($event, $times)</c>: the same as <see cref="AssertDispatchedTimes{TEvent}"/>.</summary>
    public void AssertDispatched<TEvent>(int times) where TEvent : class => AssertDispatchedTimes<TEvent>(times);

    /// <summary><c>assertDispatchedTimes($event, $times)</c>.</summary>
    public void AssertDispatchedTimes<TEvent>(int times = 1) where TEvent : class
        => AssertTimes(FakeNames.Of(typeof(TEvent)), times);

    /// <summary><c>assertDispatchedOnce($event)</c>.</summary>
    public void AssertDispatchedOnce<TEvent>() where TEvent : class => AssertDispatchedTimes<TEvent>(1);

    /// <summary><c>assertNotDispatched($event, $callback)</c>.</summary>
    public void AssertNotDispatched<TEvent>(Func<TEvent, bool>? callback = null) where TEvent : class
        => Check.That(Dispatched(callback).Count == 0, $"The unexpected [{FakeNames.Of(typeof(TEvent))}] event was dispatched.");

    /// <summary><c>assertDispatched('name', $callback)</c> for a string event; the callback gets the payload.</summary>
    public void AssertDispatched(string eventName, Func<object?[], bool>? callback = null)
        => Check.That(Dispatched(eventName, callback).Count > 0, $"The expected [{eventName}] event was not dispatched.");

    /// <summary><c>assertDispatchedTimes('name', $times)</c>.</summary>
    public void AssertDispatchedTimes(string eventName, int times = 1) => AssertTimes(eventName, times);

    /// <summary><c>assertNotDispatched('name', $callback)</c>.</summary>
    public void AssertNotDispatched(string eventName, Func<object?[], bool>? callback = null)
        => Check.That(Dispatched(eventName, callback).Count == 0, $"The unexpected [{eventName}] event was dispatched.");

    /// <summary><c>assertNothingDispatched()</c>: lists what was dispatched, and how often.</summary>
    public void AssertNothingDispatched()
    {
        string message;
        int count;
        lock (_gate)
        {
            count = _events.Values.Sum(static list => list.Count);
            var names = string.Join("\n- ", _order.Select(name => $"{name} dispatched {_events[name].Count} {FakeNames.Times(_events[name].Count)}"));
            message = $"{count} unexpected events were dispatched:\n\n- {names}\n";
        }
        Check.That(count == 0, message);
    }

    /// <summary>
    /// <c>assertListening($event, $listener)</c>: <typeparamref name="TListener"/> listens for
    /// <typeparamref name="TEvent"/> on the real dispatcher. A closure listener is <see cref="Delegate"/>, as
    /// Laravel's is <c>Closure::class</c>.
    /// </summary>
    public void AssertListening<TEvent, TListener>() where TEvent : class
        => AssertListening(typeof(TEvent), typeof(TListener));

    /// <inheritdoc cref="AssertListening{TEvent, TListener}"/>
    public void AssertListening(Type eventType, Type listener)
    {
        ArgumentNullException.ThrowIfNull(eventType);
        ArgumentNullException.ThrowIfNull(listener);
        Check.That(_dispatcher.ListenerTypes(eventType, FakeNames.Of(eventType)).Contains(listener),
            $"Event [{FakeNames.Of(eventType)}] does not have the [{FakeNames.Of(listener)}] listener attached to it");
    }

    /// <summary><c>assertListening('name', $listener)</c> for a string event.</summary>
    public void AssertListening(string eventName, Type listener)
    {
        ArgumentNullException.ThrowIfNull(eventName);
        ArgumentNullException.ThrowIfNull(listener);
        Check.That(_dispatcher.ListenerTypes(null, eventName).Contains(listener),
            $"Event [{eventName}] does not have the [{FakeNames.Of(listener)}] listener attached to it");
    }

    // ------------------------------------------------------------------ inspection

    /// <summary><c>dispatched($event, $callback)</c>: the recorded <typeparamref name="TEvent"/> events that pass the callback.</summary>
    public IReadOnlyList<TEvent> Dispatched<TEvent>(Func<TEvent, bool>? callback = null) where TEvent : class
    {
        callback ??= static _ => true;
        return [.. Snapshot(FakeNames.Of(typeof(TEvent))).Select(static r => r.Event).OfType<TEvent>().Where(callback)];
    }

    /// <summary>The payloads of a string event that pass the callback.</summary>
    public IReadOnlyList<object?[]> Dispatched(string eventName, Func<object?[], bool>? callback = null)
    {
        callback ??= static _ => true;
        return [.. Snapshot(eventName).Select(static r => r.Payload).Where(callback)];
    }

    /// <summary><c>hasDispatched($event)</c>.</summary>
    public bool HasDispatched<TEvent>() where TEvent : class => Snapshot(FakeNames.Of(typeof(TEvent))).Count > 0;

    /// <summary><c>dispatchedEvents()</c>: every recorded event, by name, in the order first dispatched.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<object>> DispatchedEvents()
    {
        lock (_gate)
            return _order.ToDictionary(static n => n, n => (IReadOnlyList<object>)[.. _events[n].Select(static r => r.Event)], StringComparer.Ordinal);
    }

    /// <summary>Restores the application's dispatcher: events are dispatched to their listeners again.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        lock (FakeSlots.Gate)
        {
            if (ReferenceEquals(_dispatcher.Fake, this))
                _dispatcher.Fake = LivePrevious();
        }
    }

    // The fake below this one that is still live: a fake disposed out of order is skipped, never reinstalled.
    private IEventFakeSeam? LivePrevious()
    {
        var previous = _previous;
        while (previous is EventFake { _disposed: true } disposed)
            previous = disposed._previous;
        return previous;
    }

    // ------------------------------------------------------------------ the seam

    bool IEventFakeSeam.ShouldFake(Type? eventType, string name, object @event)
    {
        lock (_gate)
            return ShouldFake(eventType, name, @event);
    }

    void IEventFakeSeam.Record(Type? eventType, string name, object @event, object?[] payload)
    {
        lock (_gate)
        {
            if (!_events.TryGetValue(name, out var list))
            {
                _events[name] = list = [];
                _order.Add(name);
            }
            list.Add(new Recorded(@event, payload));
        }
    }

    bool IEventFakeSeam.MayFake(Type? eventType, string name)
    {
        lock (_gate)
        {
            if (_eventsToDispatch.Any(f => !f.IsPredicate && Matches(f, eventType, name)))
                return false;
            return _eventsToFake.Count == 0 || _eventsToFake.Any(f => f.IsPredicate || Matches(f, eventType, name));
        }
    }

    // Laravel's shouldFakeEvent: never an event in except(); every event without a list; else one on the list.
    private bool ShouldFake(Type? eventType, string name, object @event)
    {
        if (_eventsToDispatch.Any(f => f.IsPredicate ? f.Predicate!(@event) : Matches(f, eventType, name)))
            return false;
        return _eventsToFake.Count == 0 || _eventsToFake.Any(f => f.IsPredicate ? f.Predicate!(@event) : Matches(f, eventType, name));
    }

    private static bool Matches(FakeFilter filter, Type? eventType, string name)
        => filter.Type is { } type ? type == eventType : filter.Name == name;

    private void AssertTimes(string name, int times)
    {
        var count = Snapshot(name).Count;
        Check.That(count == times, $"The expected [{name}] event was dispatched {count} {FakeNames.Times(count)} instead of {times} {FakeNames.Times(times)}.");
    }

    private List<Recorded> Snapshot(string name)
    {
        lock (_gate)
            return _events.TryGetValue(name, out var list) ? [.. list] : [];
    }
}

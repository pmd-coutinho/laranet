using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LaraNet.Core.Events;

/// <summary>
/// Synchronous, in-process events, like Laravel's <c>Event::dispatch</c> for events without queued listeners.
/// Listeners run on the dispatching thread, in registration order. This is not the M5 outbox: an event here is
/// gone when the process ends. Use it for notifications such as cache hits; keep durable effects in the outbox.
/// </summary>
public interface IEventDispatcher
{
    /// <summary>Calls every listener registered for exactly <typeparamref name="TEvent"/>, then the wildcard listeners.</summary>
    void Dispatch<TEvent>(TEvent @event) where TEvent : class;

    /// <summary>
    /// True when a listener would receive <typeparamref name="TEvent"/>. Callers check it first so an event nobody
    /// listens to is never allocated.
    /// </summary>
    bool HasListeners<TEvent>() where TEvent : class;
}

/// <summary>The default <see cref="IEventDispatcher"/>. Thread-safe; listeners may be added at any time.</summary>
public sealed class EventDispatcher : IEventDispatcher
{
    private readonly ConcurrentDictionary<Type, Delegate[]> _listeners = new();
    private Action<object>[] _wildcards = [];
    private readonly Lock _gate = new();

    /// <summary>Calls <paramref name="listener"/> for every dispatched <typeparamref name="TEvent"/>.</summary>
    public EventDispatcher Listen<TEvent>(Action<TEvent> listener) where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_gate)
        {
            var current = _listeners.TryGetValue(typeof(TEvent), out var existing) ? existing : [];
            _listeners[typeof(TEvent)] = [.. current, listener];
        }
        return this;
    }

    /// <summary>Calls <paramref name="listener"/> for every event of any type (Laravel's <c>Event::listen('*', ...)</c>).</summary>
    public EventDispatcher ListenToAll(Action<object> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_gate)
            _wildcards = [.. _wildcards, listener];
        return this;
    }

    /// <summary>Removes every listener for <typeparamref name="TEvent"/> (Laravel's <c>Event::forget</c>).</summary>
    public void Forget<TEvent>() where TEvent : class
    {
        lock (_gate)
            _listeners.TryRemove(typeof(TEvent), out _);
    }

    public bool HasListeners<TEvent>() where TEvent : class
        => _wildcards.Length > 0 || _listeners.ContainsKey(typeof(TEvent));

    public void Dispatch<TEvent>(TEvent @event) where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(@event);
        if (_listeners.TryGetValue(typeof(TEvent), out var listeners))
        {
            foreach (var listener in listeners)
                ((Action<TEvent>)listener)(@event);
        }
        foreach (var wildcard in _wildcards)
            wildcard(@event);
    }
}

public static class EventServiceCollectionExtensions
{
    /// <summary>
    /// Registers one <see cref="EventDispatcher"/> as <see cref="IEventDispatcher"/> (once; later calls only run
    /// <paramref name="listeners"/> on the same dispatcher).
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
        }
        listeners?.Invoke(dispatcher);
        return services;
    }
}

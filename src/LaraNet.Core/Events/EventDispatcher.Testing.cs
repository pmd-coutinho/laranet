using LaraNet.Core.Queue;
using LaraNet.Core.Testing;

namespace LaraNet.Core.Events;

// M19 phase 2a: the seam of LaraNet.Testing's Event fake (Laravel's Event::fake). Read only behind TestingHooks.On.
public sealed partial class EventDispatcher
{
    private volatile IEventFakeSeam? _fake;

    /// <summary>The fake that records this dispatcher's events, or null. Set by LaraNet.Testing.</summary>
    internal IEventFakeSeam? Fake
    {
        get => _fake;
        set => _fake = value;
    }

    private static string NameOf(Type eventType) => eventType.FullName ?? eventType.Name;

    private bool RecordedByFake(Type? eventType, string name, object @event, object?[] payload)
    {
        if (_fake is not { } fake || !fake.ShouldFake(eventType, name, @event))
            return false;
        fake.Record(eventType, name, @event, payload);
        return true;
    }

    // Laravel's EventFake::fakeEvent: a faked IShouldDispatchAfterCommit event is recorded through the transaction's
    // addCallback, so it is recorded when the transaction commits (at once outside one) and never on a rollback.
    private ValueTask<object?>? Faked(object @event, IServiceProvider? services)
    {
        if (_fake is not { } fake)
            return null;
        var type = @event.GetType();
        var name = NameOf(type);
        if (!fake.ShouldFake(type, name, @event))
            return null;
        if (@event is IShouldDispatchAfterCommit && Transactions(services) is { InTransaction: true } transactions)
        {
            return DeferAsync(transactions, () =>
            {
                fake.Record(type, name, @event, [@event]);
                return new ValueTask<object?>((object?)null);
            });
        }
        fake.Record(type, name, @event, [@event]);
        return new ValueTask<object?>((object?)null);
    }

    private bool MayBeFaked(Type? eventType, string name) => _fake is { } fake && fake.MayFake(eventType, name);

    /// <summary>
    /// The listeners of an event, in Laravel's <c>getListeners</c> order, for <c>assertListening</c>: a class listener
    /// as its class, a closure (or wildcard closure) as <see cref="Delegate"/>.
    /// </summary>
    internal IReadOnlyList<Type> ListenerTypes(Type? eventType, string name)
    {
        var listeners = new List<Listener>();
        if (eventType is not null)
            listeners.AddRange(ListenersFor(eventType));
        else
        {
            if (_named.TryGetValue(name, out var exact))
                listeners.AddRange(exact);
            foreach (var (pattern, listener) in _wildcards)
            {
                if (Matches(pattern, name))
                    listeners.Add(listener);
            }
        }
        return [.. listeners.Select(TypeOf)];

        static Type TypeOf(Listener listener) => listener switch
        {
            ClassAsWildcard wrapped => TypeOf(wrapped.Inner),
            ClassListener classListener => classListener.ListenerType,
            _ => typeof(Delegate),
        };
    }
}

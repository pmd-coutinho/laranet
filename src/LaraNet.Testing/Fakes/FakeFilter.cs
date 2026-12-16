using LaraNet.Core.Events;

namespace LaraNet.Testing.Fakes;

/// <summary>
/// One entry of a fake's list of what to fake (<c>Event::fake([...])</c>, <c>Queue::fake([...])</c>,
/// <c>Bus::fake([...])</c>) or to let through (<c>except</c>): a type, an event name, or a predicate (Laravel's closure).
/// Types, strings and predicates convert to it, so <c>Event.Fake(app, typeof(OrderShipped), "order.*")</c> reads as in
/// Laravel. How a type matches differs by fake, as in Laravel; see each fake.
/// </summary>
public readonly struct FakeFilter
{
    private FakeFilter(Type? type, string? name, Func<object, bool>? predicate)
    {
        Type = type;
        Name = name;
        Predicate = predicate;
    }

    /// <summary>The type, or null.</summary>
    public Type? Type { get; }

    /// <summary>The event name, or null (events only: a string event, or a class event by its full name).</summary>
    public string? Name { get; }

    /// <summary>The predicate, or null. An event fake passes the event object (a <see cref="StringEvent"/> for a string event).</summary>
    public Func<object, bool>? Predicate { get; }

    public static FakeFilter Of(Type type) => new(type ?? throw new ArgumentNullException(nameof(type)), null, null);

    public static FakeFilter Of(string name) => new(null, name ?? throw new ArgumentNullException(nameof(name)), null);

    public static FakeFilter When(Func<object, bool> predicate) => new(null, null, predicate ?? throw new ArgumentNullException(nameof(predicate)));

    public static implicit operator FakeFilter(Type type) => Of(type);

    public static implicit operator FakeFilter(string name) => Of(name);

    public static implicit operator FakeFilter(Func<object, bool> predicate) => When(predicate);

    /// <summary>True for a predicate, which can only be checked against the event or job itself.</summary>
    internal bool IsPredicate => Predicate is not null;

    /// <summary>The bus and event fakes' match: the exact class (or name), or the predicate.</summary>
    internal bool MatchesExactly(Type type, string name, object value)
        => Predicate is { } predicate ? predicate(value) : Type is not null ? Type == type : Name == name;

    /// <summary>The queue fake's match: <c>$job instanceof $class</c>, or the predicate.</summary>
    internal bool MatchesInstance(object job)
        => Predicate is { } predicate ? predicate(job) : Type is not null ? Type.IsInstanceOfType(job) : job.GetType().FullName == Name;
}

/// <summary>Switches the seams on for a fake made without a <see cref="TestApplication"/>.</summary>
internal static class Seams
{
    public static void SwitchOn(string fake)
    {
        if (!LaraNet.Core.Http.TestingHooks.Supported)
            throw new InvalidOperationException($"{fake} needs the LaraNet.Testing.Hooks feature switch, which this application turns off (or a trimmed build leaves off): set <RuntimeHostConfigurationOption Include=\"LaraNet.Testing.Hooks\" Value=\"true\" Trim=\"true\" />.");
        LaraNet.Core.Http.TestingHooks.Active = true;
    }
}

/// <summary>What the fakes share: names as Laravel prints them, and the plural of "time".</summary>
internal static class FakeNames
{
    /// <summary>A class as Laravel prints it in a failure message: its full name.</summary>
    public static string Of(Type type) => type.FullName ?? type.Name;

    public static string Times(int count) => count == 1 ? "time" : "times";
}

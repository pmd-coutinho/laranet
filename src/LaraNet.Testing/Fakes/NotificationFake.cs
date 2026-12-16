using LaraNet.Core.Localization;
using LaraNet.Mail;
using LaraNet.Notifications;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Testing.Fakes;

/// <summary>
/// Laravel's <c>Notification::fake()</c>. It fakes one application's notification dispatcher (and the dispatchers its
/// <c>Locale(...)</c> returns): notifications are recorded instead of sent or queued. Dispose the returned
/// <see cref="NotificationFake"/>, or the <see cref="TestApplication"/> it was made from, to restore it. In a file that
/// also uses <c>LaraNet.Notifications</c>, write <c>using Notification = LaraNet.Testing.Fakes.Notification;</c>.
/// </summary>
public static class Notification
{
    /// <summary><c>Notification::fake()</c>.</summary>
    public static NotificationFake Fake(TestApplication app)
        => (app ?? throw new ArgumentNullException(nameof(app))).Track(() => Fake(app.Services));

    /// <inheritdoc cref="Fake(TestApplication)"/>
    public static NotificationFake Fake(IServiceProvider services)
    {
        var dispatcher = (services ?? throw new ArgumentNullException(nameof(services))).GetService<INotificationDispatcher>() as NotificationDispatcher
            ?? throw new InvalidOperationException("Notification.Fake needs the application's notification dispatcher: call services.AddNotifications(...).");
        return new NotificationFake(dispatcher);
    }
}

/// <summary>One notification the fake recorded for one notifiable (an entry of Laravel's <c>sentNotifications()</c>).</summary>
/// <param name="Notification">The notification instance that was sent.</param>
/// <param name="Channels">The channels it would have gone through: the given ones or its <c>Via</c>, less those <c>ShouldSend</c> refused.</param>
/// <param name="Notifiable">Who it was sent to.</param>
/// <param name="Locale">The notification's locale, else the dispatcher's or the fake's, else the notifiable's preferred one.</param>
public sealed record SentNotification(LaraNet.Notifications.Notification Notification, IReadOnlyList<string> Channels, INotifiable Notifiable, string? Locale);

/// <summary>
/// Laravel's <c>NotificationFake</c>: records the notifications an application sends, per notifiable, and asserts on
/// them with Laravel's failure messages. As in Laravel, notifications are matched by their exact class, notifiables by
/// their class and key (<see cref="INotifiable.NotifiableKey"/>; on-demand notifiables share the empty key), queued
/// notifications are recorded at once (as Laravel's <c>send</c> calls <c>sendNow</c>), and so is an after-commit one,
/// without waiting for a commit.
/// </summary>
public sealed class NotificationFake : INotificationFakeSeam, IDisposable, IOwnedFake
{
    TestApplication? IOwnedFake.Owner { get; set; }

    bool IOwnedFake.IsLive => !_disposed;

    IOwnedFake? IOwnedFake.Previous => _previous as IOwnedFake;

    string IOwnedFake.Facade => "Notification";

    private readonly NotificationDispatcher _dispatcher;
    private readonly INotificationFakeSeam? _previous;
    private readonly Lock _gate = new();
    private readonly List<SentNotification> _notifications = [];
    private volatile string? _locale;
    private bool _disposed;

    internal NotificationFake(NotificationDispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        Seams.SwitchOn("Notification.Fake");
        // Read and install under the fakes' gate, so TestApplication.Track's check sees every fake installed before it.
        lock (FakeSlots.Gate)
        {
            _previous = dispatcher.Fake;
            dispatcher.Fake = this;
        }
    }

    /// <summary>
    /// <c>Notification::locale($locale)</c> under the fake: the locale recorded for notifications that have none of
    /// their own (and were not sent through a dispatcher's <c>Locale(...)</c>).
    /// </summary>
    public NotificationFake Locale(string? locale)
    {
        _locale = locale;
        return this;
    }

    // ------------------------------------------------------------------ sent to

    /// <summary><c>assertSentTo($notifiable, $notification, $callback)</c>.</summary>
    public void AssertSentTo<TNotification>(INotifiable notifiable, Func<TNotification, bool>? callback = null) where TNotification : LaraNet.Notifications.Notification
        => SentToCheck<TNotification>(notifiable, callback is null ? null : s => callback((TNotification)s.Notification));

    /// <summary><c>assertSentTo($notifiable, $notification, fn ($notification, $channels) =&gt; ...)</c>.</summary>
    public void AssertSentTo<TNotification>(INotifiable notifiable, Func<TNotification, IReadOnlyList<string>, bool> callback) where TNotification : LaraNet.Notifications.Notification
        => SentToCheck<TNotification>(notifiable, Wrap(callback));

    /// <summary><c>assertSentTo($notifiable, $notification, fn ($notification, $channels, $notifiable) =&gt; ...)</c>.</summary>
    public void AssertSentTo<TNotification>(INotifiable notifiable, Func<TNotification, IReadOnlyList<string>, INotifiable, bool> callback) where TNotification : LaraNet.Notifications.Notification
        => SentToCheck<TNotification>(notifiable, Wrap(callback));

    /// <summary><c>assertSentTo($notifiable, $notification, fn ($notification, $channels, $notifiable, $locale) =&gt; ...)</c>.</summary>
    public void AssertSentTo<TNotification>(INotifiable notifiable, Func<TNotification, IReadOnlyList<string>, INotifiable, string?, bool> callback) where TNotification : LaraNet.Notifications.Notification
        => SentToCheck<TNotification>(notifiable, Wrap(callback));

    /// <summary><c>assertSentTo($notifiable, $notification, $times)</c>: the same as <see cref="AssertSentToTimes{TNotification}"/>.</summary>
    public void AssertSentTo<TNotification>(INotifiable notifiable, int times) where TNotification : LaraNet.Notifications.Notification
        => AssertSentToTimes<TNotification>(notifiable, times);

    /// <summary><c>assertSentTo([...notifiables], $notification, $callback)</c>: sent to each of them.</summary>
    public void AssertSentTo<TNotification>(IEnumerable<INotifiable> notifiables, Func<TNotification, bool>? callback = null) where TNotification : LaraNet.Notifications.Notification
    {
        foreach (var notifiable in Each(notifiables))
            AssertSentTo(notifiable, callback);
    }

    /// <summary><c>assertSentTo([...notifiables], $notification, $times)</c>: sent to each of them <paramref name="times"/> times.</summary>
    public void AssertSentTo<TNotification>(IEnumerable<INotifiable> notifiables, int times) where TNotification : LaraNet.Notifications.Notification
    {
        foreach (var notifiable in Each(notifiables))
            AssertSentToTimes<TNotification>(notifiable, times);
    }

    /// <summary><c>assertSentTo([...notifiables], $notification, fn ($notification, $channels) =&gt; ...)</c>.</summary>
    public void AssertSentTo<TNotification>(IEnumerable<INotifiable> notifiables, Func<TNotification, IReadOnlyList<string>, bool> callback) where TNotification : LaraNet.Notifications.Notification
    {
        foreach (var notifiable in Each(notifiables))
            AssertSentTo(notifiable, callback);
    }

    /// <summary><c>assertSentTo([...notifiables], $notification, fn ($notification, $channels, $notifiable) =&gt; ...)</c>.</summary>
    public void AssertSentTo<TNotification>(IEnumerable<INotifiable> notifiables, Func<TNotification, IReadOnlyList<string>, INotifiable, bool> callback) where TNotification : LaraNet.Notifications.Notification
    {
        foreach (var notifiable in Each(notifiables))
            AssertSentTo(notifiable, callback);
    }

    /// <summary><c>assertSentTo([...notifiables], $notification, fn ($notification, $channels, $notifiable, $locale) =&gt; ...)</c>.</summary>
    public void AssertSentTo<TNotification>(IEnumerable<INotifiable> notifiables, Func<TNotification, IReadOnlyList<string>, INotifiable, string?, bool> callback) where TNotification : LaraNet.Notifications.Notification
    {
        foreach (var notifiable in Each(notifiables))
            AssertSentTo(notifiable, callback);
    }

    /// <summary><c>assertSentToTimes($notifiable, $notification, $times)</c>.</summary>
    public void AssertSentToTimes<TNotification>(INotifiable notifiable, int times = 1) where TNotification : LaraNet.Notifications.Notification
    {
        var count = Sent<TNotification>(notifiable).Count;
        // Laravel's message says "times" whatever the count.
        Check.That(count == times, $"Expected [{Name<TNotification>()}] to be sent {times} times, but was sent {count} times.");
    }

    /// <summary><c>assertNotSentTo($notifiable, $notification, $callback)</c>.</summary>
    public void AssertNotSentTo<TNotification>(INotifiable notifiable, Func<TNotification, bool>? callback = null) where TNotification : LaraNet.Notifications.Notification
        => NotSentToCheck<TNotification>(notifiable, callback is null ? null : s => callback((TNotification)s.Notification));

    /// <summary><c>assertNotSentTo($notifiable, $notification, fn ($notification, $channels) =&gt; ...)</c>.</summary>
    public void AssertNotSentTo<TNotification>(INotifiable notifiable, Func<TNotification, IReadOnlyList<string>, bool> callback) where TNotification : LaraNet.Notifications.Notification
        => NotSentToCheck<TNotification>(notifiable, Wrap(callback));

    /// <summary><c>assertNotSentTo($notifiable, $notification, fn ($notification, $channels, $notifiable) =&gt; ...)</c>.</summary>
    public void AssertNotSentTo<TNotification>(INotifiable notifiable, Func<TNotification, IReadOnlyList<string>, INotifiable, bool> callback) where TNotification : LaraNet.Notifications.Notification
        => NotSentToCheck<TNotification>(notifiable, Wrap(callback));

    /// <summary><c>assertNotSentTo($notifiable, $notification, fn ($notification, $channels, $notifiable, $locale) =&gt; ...)</c>.</summary>
    public void AssertNotSentTo<TNotification>(INotifiable notifiable, Func<TNotification, IReadOnlyList<string>, INotifiable, string?, bool> callback) where TNotification : LaraNet.Notifications.Notification
        => NotSentToCheck<TNotification>(notifiable, Wrap(callback));

    /// <summary><c>assertNotSentTo([...notifiables], $notification, fn ($notification, $channels) =&gt; ...)</c>.</summary>
    public void AssertNotSentTo<TNotification>(IEnumerable<INotifiable> notifiables, Func<TNotification, IReadOnlyList<string>, bool> callback) where TNotification : LaraNet.Notifications.Notification
    {
        foreach (var notifiable in Each(notifiables))
            AssertNotSentTo(notifiable, callback);
    }

    /// <summary><c>assertNotSentTo([...notifiables], $notification, fn ($notification, $channels, $notifiable) =&gt; ...)</c>.</summary>
    public void AssertNotSentTo<TNotification>(IEnumerable<INotifiable> notifiables, Func<TNotification, IReadOnlyList<string>, INotifiable, bool> callback) where TNotification : LaraNet.Notifications.Notification
    {
        foreach (var notifiable in Each(notifiables))
            AssertNotSentTo(notifiable, callback);
    }

    /// <summary><c>assertNotSentTo([...notifiables], $notification, fn ($notification, $channels, $notifiable, $locale) =&gt; ...)</c>.</summary>
    public void AssertNotSentTo<TNotification>(IEnumerable<INotifiable> notifiables, Func<TNotification, IReadOnlyList<string>, INotifiable, string?, bool> callback) where TNotification : LaraNet.Notifications.Notification
    {
        foreach (var notifiable in Each(notifiables))
            AssertNotSentTo(notifiable, callback);
    }

    /// <summary><c>assertNotSentTo([...notifiables], $notification, $callback)</c>: sent to none of them.</summary>
    public void AssertNotSentTo<TNotification>(IEnumerable<INotifiable> notifiables, Func<TNotification, bool>? callback = null) where TNotification : LaraNet.Notifications.Notification
    {
        foreach (var notifiable in Each(notifiables))
            AssertNotSentTo(notifiable, callback);
    }

    /// <summary><c>assertNothingSentTo($notifiable)</c>.</summary>
    public void AssertNothingSentTo(INotifiable notifiable)
    {
        ArgumentNullException.ThrowIfNull(notifiable);
        Check.That(Snapshot().All(s => !SameNotifiable(s.Notifiable, notifiable)), "Notifications were sent unexpectedly.");
    }

    /// <summary><c>assertNothingSentTo([...notifiables])</c>.</summary>
    public void AssertNothingSentTo(IEnumerable<INotifiable> notifiables)
    {
        foreach (var notifiable in Each(notifiables))
            AssertNothingSentTo(notifiable);
    }

    // ------------------------------------------------------------------ on demand

    /// <summary><c>assertSentOnDemand($notification, $callback)</c>: sent to an on-demand notifiable (<c>Notification::route(...)</c>).</summary>
    public void AssertSentOnDemand<TNotification>(Func<TNotification, bool>? callback = null) where TNotification : LaraNet.Notifications.Notification
        => AssertSentTo(new AnonymousNotifiable(), callback);

    /// <summary><c>assertSentOnDemand($notification, fn ($notification, $channels, $notifiable) =&gt; ...)</c>; the notifiable has the routes.</summary>
    public void AssertSentOnDemand<TNotification>(Func<TNotification, IReadOnlyList<string>, INotifiable, bool> callback) where TNotification : LaraNet.Notifications.Notification
        => AssertSentTo(new AnonymousNotifiable(), callback);

    /// <summary><c>assertSentOnDemand($notification, fn ($notification, $channels) =&gt; ...)</c>.</summary>
    public void AssertSentOnDemand<TNotification>(Func<TNotification, IReadOnlyList<string>, bool> callback) where TNotification : LaraNet.Notifications.Notification
        => AssertSentTo(new AnonymousNotifiable(), callback);

    /// <summary><c>assertSentOnDemand($notification, fn ($notification, $channels, $notifiable, $locale) =&gt; ...)</c>.</summary>
    public void AssertSentOnDemand<TNotification>(Func<TNotification, IReadOnlyList<string>, INotifiable, string?, bool> callback) where TNotification : LaraNet.Notifications.Notification
        => AssertSentTo(new AnonymousNotifiable(), callback);

    /// <summary><c>assertSentOnDemand($notification, $times)</c>.</summary>
    public void AssertSentOnDemand<TNotification>(int times) where TNotification : LaraNet.Notifications.Notification
        => AssertSentToTimes<TNotification>(new AnonymousNotifiable(), times);

    /// <summary><c>assertSentOnDemandTimes($notification, $times)</c>.</summary>
    public void AssertSentOnDemandTimes<TNotification>(int times = 1) where TNotification : LaraNet.Notifications.Notification
        => AssertSentToTimes<TNotification>(new AnonymousNotifiable(), times);

    // ------------------------------------------------------------------ totals

    /// <summary><c>assertNothingSent()</c>.</summary>
    public void AssertNothingSent()
    {
        var sent = Snapshot();
        // Laravel lists the notification classes per notifiable class and key, each class once.
        var names = sent.GroupBy(s => s.Notifiable.GetType())
            .SelectMany(byType => byType.GroupBy(s => Key(s.Notifiable), StringComparer.Ordinal))
            .SelectMany(byKey => byKey.Select(s => s.Notification.GetType()).Distinct())
            .Select(FakeNames.Of);
        Check.That(sent.Length == 0, $"The following notifications were sent unexpectedly:\n\n- {string.Join("\n- ", names)}\n");
    }

    /// <summary><c>assertSentTimes($notification, $expectedCount)</c>: sent this many times, to anyone.</summary>
    public void AssertSentTimes<TNotification>(int expectedCount) where TNotification : LaraNet.Notifications.Notification
    {
        var actual = Snapshot().Count(s => s.Notification.GetType() == typeof(TNotification));
        Check.That(actual == expectedCount, $"Expected [{Name<TNotification>()}] to be sent {expectedCount} {FakeNames.Times(expectedCount)}, but was sent {actual} {FakeNames.Times(actual)}.");
    }

    /// <summary><c>assertCount($expectedCount)</c>: the total number of notifications sent, to anyone.</summary>
    public void AssertCount(int expectedCount)
    {
        var actual = Snapshot().Length;
        Check.That(actual == expectedCount, $"Expected {expectedCount} notifications to be sent, but {actual} were sent.");
    }

    // ------------------------------------------------------------------ inspection

    /// <summary><c>sent($notifiable, $notification, $callback)</c>: the <typeparamref name="TNotification"/>s sent to <paramref name="notifiable"/>.</summary>
    public IReadOnlyList<TNotification> Sent<TNotification>(INotifiable notifiable, Func<TNotification, bool>? callback = null) where TNotification : LaraNet.Notifications.Notification
        => [.. For<TNotification>(notifiable).Where(s => callback is null || callback((TNotification)s.Notification)).Select(s => (TNotification)s.Notification)];

    /// <summary><c>sent(...)</c> with the full callback: <c>fn ($notification, $channels, $notifiable, $locale)</c>.</summary>
    public IReadOnlyList<TNotification> Sent<TNotification>(INotifiable notifiable, Func<TNotification, IReadOnlyList<string>, INotifiable, string?, bool> callback) where TNotification : LaraNet.Notifications.Notification
    {
        ArgumentNullException.ThrowIfNull(callback);
        var test = Wrap(callback);
        return [.. For<TNotification>(notifiable).Where(test).Select(s => (TNotification)s.Notification)];
    }

    /// <summary><c>sent(...)</c> with <c>fn ($notification, $channels)</c>.</summary>
    public IReadOnlyList<TNotification> Sent<TNotification>(INotifiable notifiable, Func<TNotification, IReadOnlyList<string>, bool> callback) where TNotification : LaraNet.Notifications.Notification
    {
        var test = Wrap(callback);
        return [.. For<TNotification>(notifiable).Where(test).Select(s => (TNotification)s.Notification)];
    }

    /// <summary><c>sent(...)</c> with <c>fn ($notification, $channels, $notifiable)</c>.</summary>
    public IReadOnlyList<TNotification> Sent<TNotification>(INotifiable notifiable, Func<TNotification, IReadOnlyList<string>, INotifiable, bool> callback) where TNotification : LaraNet.Notifications.Notification
    {
        var test = Wrap(callback);
        return [.. For<TNotification>(notifiable).Where(test).Select(s => (TNotification)s.Notification)];
    }

    /// <summary><c>hasSent($notifiable, $notification)</c>.</summary>
    public bool HasSent<TNotification>(INotifiable notifiable) where TNotification : LaraNet.Notifications.Notification
        => For<TNotification>(notifiable).Count > 0;

    /// <summary><c>sentNotifications()</c>: every recorded notification, in the order sent.</summary>
    public IReadOnlyList<SentNotification> SentNotifications() => Snapshot();

    // ------------------------------------------------------------------ the seam

    void INotificationFakeSeam.Record(IReadOnlyList<INotifiable> notifiables, LaraNet.Notifications.Notification notification, IReadOnlyList<string>? channels, string? locale)
    {
        foreach (var notifiable in notifiables)
        {
            // Laravel's NotificationFake::sendNow: one id for the notification, the given channels or via(), less the
            // channels shouldSend() refuses; a notifiable left with none is not recorded.
            if (string.IsNullOrEmpty(notification.Id))
                notification.Id = Guid.NewGuid().ToString();
            var via = channels is { Count: > 0 } ? channels : notification.Via(notifiable);
            string[] kept = [.. via.Where(channel => notification.ShouldSend(notifiable, channel))];
            if (kept.Length == 0)
                continue;
            var sentLocale = notification.LocaleName ?? locale ?? _locale ?? (notifiable as IHasLocalePreference)?.PreferredLocale();
            lock (_gate)
                _notifications.Add(new SentNotification(notification, kept, notifiable, sentLocale));
        }
    }

    /// <summary>Restores the notification dispatcher.</summary>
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

    private INotificationFakeSeam? LivePrevious()
    {
        var previous = _previous;
        while (previous is NotificationFake { _disposed: true } disposed)
            previous = disposed._previous;
        return previous;
    }

    // ------------------------------------------------------------------ helpers

    private void SentToCheck<TNotification>(INotifiable notifiable, Func<SentNotification, bool>? test) where TNotification : LaraNet.Notifications.Notification
        => Check.That(For<TNotification>(notifiable).Any(s => test is null || test(s)), $"The expected [{Name<TNotification>()}] notification was not sent.");

    private void NotSentToCheck<TNotification>(INotifiable notifiable, Func<SentNotification, bool>? test) where TNotification : LaraNet.Notifications.Notification
        => Check.That(!For<TNotification>(notifiable).Any(s => test is null || test(s)), $"The unexpected [{Name<TNotification>()}] notification was sent.");

    private static Func<SentNotification, bool> Wrap<TNotification>(Func<TNotification, IReadOnlyList<string>, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return s => callback((TNotification)(object)s.Notification, s.Channels);
    }

    private static Func<SentNotification, bool> Wrap<TNotification>(Func<TNotification, IReadOnlyList<string>, INotifiable, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return s => callback((TNotification)(object)s.Notification, s.Channels, s.Notifiable);
    }

    private static Func<SentNotification, bool> Wrap<TNotification>(Func<TNotification, IReadOnlyList<string>, INotifiable, string?, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return s => callback((TNotification)(object)s.Notification, s.Channels, s.Notifiable, s.Locale);
    }

    // Laravel's notificationsFor: $notifications[get_class($notifiable)][(string) $notifiable->getKey()][$notification].
    private List<SentNotification> For<TNotification>(INotifiable notifiable)
    {
        ArgumentNullException.ThrowIfNull(notifiable);
        return [.. Snapshot().Where(s => SameNotifiable(s.Notifiable, notifiable) && s.Notification.GetType() == typeof(TNotification))];
    }

    private static bool SameNotifiable(INotifiable recorded, INotifiable asked)
        => recorded.GetType() == asked.GetType() && string.Equals(Key(recorded), Key(asked), StringComparison.Ordinal);

    private static string Key(INotifiable notifiable) => notifiable.NotifiableKey ?? string.Empty;

    // Laravel throws for an empty list of notifiables.
    private static IReadOnlyList<INotifiable> Each(IEnumerable<INotifiable> notifiables)
    {
        ArgumentNullException.ThrowIfNull(notifiables);
        IReadOnlyList<INotifiable> list = [.. notifiables];
        return list.Count == 0 ? throw new InvalidOperationException("No notifiable given.") : list;
    }

    private SentNotification[] Snapshot()
    {
        lock (_gate)
            return [.. _notifications];
    }

    private static string Name<TNotification>() => FakeNames.Of(typeof(TNotification));
}

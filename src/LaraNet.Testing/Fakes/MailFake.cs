using LaraNet.Mail;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Testing.Fakes;

/// <summary>
/// Laravel's <c>Mail::fake()</c>. It fakes one application's mail manager: every mailer of it records mailables
/// instead of sending or queuing them. Dispose the returned <see cref="MailFake"/>, or the
/// <see cref="TestApplication"/> it was made from, to restore it. In a file that also uses <c>LaraNet.Mail</c>, write
/// <c>using Mail = LaraNet.Testing.Fakes.Mail;</c> (the namespace <c>LaraNet.Mail</c> otherwise wins).
/// </summary>
public static class Mail
{
    /// <summary><c>Mail::fake()</c>: mailables are recorded, as sent or queued, and nothing reaches a transport or the queue.</summary>
    public static MailFake Fake(TestApplication app)
        => (app ?? throw new ArgumentNullException(nameof(app))).Track(() => Fake(app.Services));

    /// <inheritdoc cref="Fake(TestApplication)"/>
    public static MailFake Fake(IServiceProvider services)
    {
        var manager = (services ?? throw new ArgumentNullException(nameof(services))).GetService<IMailManager>() as MailManager
            ?? throw new InvalidOperationException("Mail.Fake needs the application's mail manager: call services.AddMail(...).");
        return new MailFake(manager);
    }
}

/// <summary>
/// Laravel's <c>MailFake</c>: records the mailables an application sends and queues, and asserts on them with
/// Laravel's failure messages. Mailables are matched as Laravel matches them, with <c>instanceof</c>: a subclass of the
/// asked class counts as one. As in Laravel, a message that is not a mailable (<c>Mail::raw</c>,
/// <c>Mail::html</c>, a view, and a notification's mail channel) is dropped, not recorded.
/// </summary>
public sealed class MailFake : IMailFakeSeam, IDisposable, IOwnedFake
{
    TestApplication? IOwnedFake.Owner { get; set; }

    bool IOwnedFake.IsLive => !_disposed;

    IOwnedFake? IOwnedFake.Previous => _previous as IOwnedFake;

    string IOwnedFake.Facade => "Mail";

    private readonly MailManager _manager;
    private readonly IMailFakeSeam? _previous;
    private readonly Lock _gate = new();
    private readonly List<Mailable> _mailables = [];
    private readonly List<Mailable> _queuedMailables = [];
    private bool _disposed;

    internal MailFake(MailManager manager)
    {
        _manager = manager;
        Seams.SwitchOn("Mail.Fake");
        // Read and install under the fakes' gate, so TestApplication.Track's check sees every fake installed before it.
        lock (FakeSlots.Gate)
        {
            _previous = manager.Fake;
            manager.Fake = this;
        }
    }

    /// <summary>The real mail manager (Laravel's <c>$manager</c>).</summary>
    public IMailManager Manager => _manager;

    // ------------------------------------------------------------------ sent

    /// <summary><c>assertSent($mailable, $callback)</c>: a <typeparamref name="TMailable"/> was sent (and passed <paramref name="callback"/>).</summary>
    public void AssertSent<TMailable>(Func<TMailable, bool>? callback = null) where TMailable : Mailable
        => Check.That(Sent(callback).Count > 0, $"The expected [{Name<TMailable>()}] mailable was not sent.{Suggestion()}");

    /// <summary><c>assertSent($mailable, $times)</c>: the same as <see cref="AssertSentTimes{TMailable}"/>.</summary>
    public void AssertSent<TMailable>(int times) where TMailable : Mailable => AssertSentTimes<TMailable>(times);

    /// <summary><c>assertSent($mailable, 'address')</c>: a <typeparamref name="TMailable"/> was sent to <paramref name="address"/> (<c>hasTo</c>).</summary>
    public void AssertSent<TMailable>(string address) where TMailable : Mailable => AssertSent<TMailable>([address]);

    /// <summary><c>assertSent($mailable, [...addresses])</c>: a <typeparamref name="TMailable"/> was sent to each address.</summary>
    public void AssertSent<TMailable>(IEnumerable<string> addresses) where TMailable : Mailable
    {
        ArgumentNullException.ThrowIfNull(addresses);
        var suggestion = Suggestion();
        foreach (var address in addresses)
            Check.That(Sent<TMailable>(m => m.HasTo(address)).Count > 0, $"The expected [{Name<TMailable>()}] mailable was not sent to address [{address}].{suggestion}");
    }

    /// <summary><c>assertSentTimes($mailable, $times)</c>.</summary>
    public void AssertSentTimes<TMailable>(int times = 1) where TMailable : Mailable
    {
        var count = Sent<TMailable>().Count;
        Check.That(count == times, $"The expected [{Name<TMailable>()}] mailable was sent {count} {FakeNames.Times(count)} instead of {times} {FakeNames.Times(times)}.");
    }

    /// <summary><c>assertNotSent($mailable, $callback)</c>.</summary>
    public void AssertNotSent<TMailable>(Func<TMailable, bool>? callback = null) where TMailable : Mailable
        => Check.That(Sent(callback).Count == 0, $"The unexpected [{Name<TMailable>()}] mailable was sent.");

    /// <summary><c>assertNotSent($mailable, 'address')</c>.</summary>
    public void AssertNotSent<TMailable>(string address) where TMailable : Mailable => AssertNotSent<TMailable>([address]);

    /// <summary><c>assertNotSent($mailable, [...addresses])</c>: no <typeparamref name="TMailable"/> was sent to any of them.</summary>
    public void AssertNotSent<TMailable>(IEnumerable<string> addresses) where TMailable : Mailable
    {
        ArgumentNullException.ThrowIfNull(addresses);
        foreach (var address in addresses)
            Check.That(Sent<TMailable>(m => m.HasTo(address)).Count == 0, $"The unexpected [{Name<TMailable>()}] mailable was sent to address [{address}].");
    }

    /// <summary><c>assertNothingSent()</c>.</summary>
    public void AssertNothingSent()
    {
        var sent = Snapshot(_mailables);
        Check.That(sent.Length == 0, $"The following mailables were sent unexpectedly:\n\n- {string.Join("\n- ", sent.Select(m => FakeNames.Of(m.GetType())))}\n");
    }

    /// <summary><c>assertSentCount($count)</c>: the total number of mailables sent.</summary>
    public void AssertSentCount(int count)
    {
        var total = Snapshot(_mailables).Length;
        Check.That(total == count, $"The total number of mailables sent was {total} instead of {count}.");
    }

    // ------------------------------------------------------------------ queued

    /// <summary><c>assertQueued($mailable, $callback)</c>: a <typeparamref name="TMailable"/> was queued (and passed <paramref name="callback"/>).</summary>
    public void AssertQueued<TMailable>(Func<TMailable, bool>? callback = null) where TMailable : Mailable
        => Check.That(Queued(callback).Count > 0, $"The expected [{Name<TMailable>()}] mailable was not queued.");

    /// <summary><c>assertQueued($mailable, $times)</c>: the same as <see cref="AssertQueuedTimes{TMailable}"/>.</summary>
    public void AssertQueued<TMailable>(int times) where TMailable : Mailable => AssertQueuedTimes<TMailable>(times);

    /// <summary><c>assertQueued($mailable, 'address')</c>.</summary>
    public void AssertQueued<TMailable>(string address) where TMailable : Mailable => AssertQueued<TMailable>([address]);

    /// <summary><c>assertQueued($mailable, [...addresses])</c>: a <typeparamref name="TMailable"/> was queued to each address.</summary>
    public void AssertQueued<TMailable>(IEnumerable<string> addresses) where TMailable : Mailable
    {
        ArgumentNullException.ThrowIfNull(addresses);
        foreach (var address in addresses)
            Check.That(Queued<TMailable>(m => m.HasTo(address)).Count > 0, $"The expected [{Name<TMailable>()}] mailable was not queued to address [{address}].");
    }

    /// <summary>
    /// <c>assertQueuedTimes($mailable, $times)</c> (protected in Laravel, reached through <c>assertQueued($mailable, $times)</c>).
    /// </summary>
    public void AssertQueuedTimes<TMailable>(int times = 1) where TMailable : Mailable
    {
        var count = Queued<TMailable>().Count;
        Check.That(count == times, $"The expected [{Name<TMailable>()}] mailable was queued {count} {FakeNames.Times(count)} instead of {times} {FakeNames.Times(times)}.");
    }

    /// <summary><c>assertNotQueued($mailable, $callback)</c>.</summary>
    public void AssertNotQueued<TMailable>(Func<TMailable, bool>? callback = null) where TMailable : Mailable
        => Check.That(Queued(callback).Count == 0, $"The unexpected [{Name<TMailable>()}] mailable was queued.");

    /// <summary><c>assertNotQueued($mailable, 'address')</c>.</summary>
    public void AssertNotQueued<TMailable>(string address) where TMailable : Mailable => AssertNotQueued<TMailable>([address]);

    /// <summary><c>assertNotQueued($mailable, [...addresses])</c>.</summary>
    public void AssertNotQueued<TMailable>(IEnumerable<string> addresses) where TMailable : Mailable
    {
        ArgumentNullException.ThrowIfNull(addresses);
        foreach (var address in addresses)
            Check.That(Queued<TMailable>(m => m.HasTo(address)).Count == 0, $"The unexpected [{Name<TMailable>()}] mailable was queued to address [{address}].");
    }

    /// <summary><c>assertNothingQueued()</c>.</summary>
    public void AssertNothingQueued()
    {
        var queued = Snapshot(_queuedMailables);
        Check.That(queued.Length == 0, $"The following mailables were queued unexpectedly:\n\n- {string.Join("\n- ", queued.Select(m => FakeNames.Of(m.GetType())))}\n");
    }

    /// <summary><c>assertQueuedCount($count)</c>: the total number of mailables queued.</summary>
    public void AssertQueuedCount(int count)
    {
        var total = Snapshot(_queuedMailables).Length;
        Check.That(total == count, $"The total number of mailables queued was {total} instead of {count}.");
    }

    // ------------------------------------------------------------------ outgoing

    /// <summary><c>assertNotOutgoing($mailable, $callback)</c>: neither sent nor queued.</summary>
    public void AssertNotOutgoing<TMailable>(Func<TMailable, bool>? callback = null) where TMailable : Mailable
    {
        AssertNotSent(callback);
        AssertNotQueued(callback);
    }

    /// <summary><c>assertNotOutgoing($mailable, 'address')</c>: not sent and not queued to <paramref name="address"/>.</summary>
    public void AssertNotOutgoing<TMailable>(string address) where TMailable : Mailable => AssertNotOutgoing<TMailable>([address]);

    /// <summary><c>assertNotOutgoing($mailable, [...addresses])</c>: neither sent nor queued to any of them.</summary>
    public void AssertNotOutgoing<TMailable>(IEnumerable<string> addresses) where TMailable : Mailable
    {
        string[] list = [.. addresses ?? throw new ArgumentNullException(nameof(addresses))];
        AssertNotSent<TMailable>(list);
        AssertNotQueued<TMailable>(list);
    }

    /// <summary><c>assertNothingOutgoing()</c>: nothing sent and nothing queued.</summary>
    public void AssertNothingOutgoing()
    {
        AssertNothingSent();
        AssertNothingQueued();
    }

    /// <summary><c>assertOutgoingCount($count)</c>: the total number of mailables sent or queued.</summary>
    public void AssertOutgoingCount(int count)
    {
        int total;
        lock (_gate)
            total = _mailables.Count + _queuedMailables.Count;
        Check.That(total == count, $"The total number of outgoing mailables was {total} instead of {count}.");
    }

    // ------------------------------------------------------------------ inspection

    /// <summary><c>sent($mailable, $callback)</c>: the sent <typeparamref name="TMailable"/>s that pass <paramref name="callback"/>.</summary>
    public IReadOnlyList<TMailable> Sent<TMailable>(Func<TMailable, bool>? callback = null) where TMailable : Mailable
        => [.. Snapshot(_mailables).OfType<TMailable>().Where(m => callback is null || callback(m))];

    /// <summary><c>hasSent($mailable)</c>.</summary>
    public bool HasSent<TMailable>() where TMailable : Mailable => Sent<TMailable>().Count > 0;

    /// <summary><c>queued($mailable, $callback)</c>: the queued <typeparamref name="TMailable"/>s that pass <paramref name="callback"/>.</summary>
    public IReadOnlyList<TMailable> Queued<TMailable>(Func<TMailable, bool>? callback = null) where TMailable : Mailable
        => [.. Snapshot(_queuedMailables).OfType<TMailable>().Where(m => callback is null || callback(m))];

    /// <summary><c>hasQueued($mailable)</c>.</summary>
    public bool HasQueued<TMailable>() where TMailable : Mailable => Queued<TMailable>().Count > 0;

    // ------------------------------------------------------------------ the seam

    void IMailFakeSeam.Record(Mailable mailable, string mailer, bool queued)
    {
        // Laravel's sendMail and queue: the mailable remembers the mailer it went through.
        mailable.Mailer(mailer);
        lock (_gate)
            (queued ? _queuedMailables : _mailables).Add(mailable);
    }

    /// <summary>Restores the mail manager: mail is sent again (or the fake this one replaced records it).</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        lock (FakeSlots.Gate)
        {
            if (ReferenceEquals(_manager.Fake, this))
                _manager.Fake = LivePrevious();
        }
    }

    // The fake below this one that is still live: a fake disposed out of order is skipped, never reinstalled.
    private IMailFakeSeam? LivePrevious()
    {
        var previous = _previous;
        while (previous is MailFake { _disposed: true } disposed)
            previous = disposed._previous;
        return previous;
    }

    private string Suggestion()
    {
        lock (_gate)
            return _queuedMailables.Count > 0 ? " Did you mean to use assertQueued() instead?" : string.Empty;
    }

    private Mailable[] Snapshot(List<Mailable> list)
    {
        lock (_gate)
            return [.. list];
    }

    private static string Name<TMailable>() => FakeNames.Of(typeof(TMailable));
}

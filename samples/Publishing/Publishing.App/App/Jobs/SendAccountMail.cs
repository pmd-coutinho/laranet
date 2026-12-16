using LaraNet.Core.Queue;
using LaraNet.Notifications;

namespace Publishing.App.App.Jobs;

/// <summary>
/// M17 phase 2: sends an account mail (the password reset link) after the response, Laravel's
/// <c>dispatch(fn () =&gt; $user-&gt;notify(...))-&gt;afterResponse()</c>. The forgot-password answer then takes the
/// broker's timebox whether a link is sent or not: the SMTP send no longer runs inside it. Outside a request it sends at
/// once. It is never queued: the recipient and the mail are kept in fields, not serialized payload properties.
/// </summary>
public sealed class SendAccountMail : Job
{
    private INotifiable? _to;
    private Notification? _notification;

    /// <summary>The job that sends <paramref name="notification"/> to <paramref name="to"/>.</summary>
    public static SendAccountMail To(INotifiable to, Notification notification) => new() { _to = to, _notification = notification };

    public async Task Handle(INotificationDispatcher notifications, CancellationToken ct)
    {
        if (_to is null || _notification is null)
            throw new InvalidOperationException("SendAccountMail runs in the process that made it (dispatchAfterResponse); it cannot be queued.");
        await notifications.SendAsync(_to, _notification, ct).ConfigureAwait(false);
    }
}

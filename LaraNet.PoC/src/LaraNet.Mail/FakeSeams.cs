using LaraNet.Notifications;

namespace LaraNet.Mail;

// M19 phase 2b: the seams LaraNet.Testing's Mail and Notification fakes plug into. As in phase 2a (LaraNet.Core's
// Testing/FakeSeams.cs), they are internal (LaraNet.Testing and LaraNet.Tests see them through InternalsVisibleTo),
// they hang off the application's own singletons (MailManager and NotificationDispatcher), so a fake acts on one
// application only, and every read of them is guarded by TestingHooks.On: false outside tests, and the constant false
// in trimmed and AOT output (LaraNet.Core's ILLink.Substitutions.xml), so the trimmer removes the guarded code.

/// <summary>Laravel's <c>MailFake</c> as the mailers see it.</summary>
internal interface IMailFakeSeam
{
    /// <summary>Records a mailable sent (<paramref name="queued"/> false) or queued through the mailer <paramref name="mailer"/>.</summary>
    void Record(Mailable mailable, string mailer, bool queued);
}

/// <summary>Laravel's <c>NotificationFake</c> as the notification dispatcher sees it.</summary>
internal interface INotificationFakeSeam
{
    /// <summary>
    /// Records a notification for each notifiable (Laravel's <c>NotificationFake::sendNow</c>), on
    /// <paramref name="channels"/> or the notification's own; <paramref name="locale"/> is the dispatcher's
    /// (<c>Notification::locale(...)</c>).
    /// </summary>
    void Record(IReadOnlyList<INotifiable> notifiables, Notification notification, IReadOnlyList<string>? channels, string? locale);
}

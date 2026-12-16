# Notifications

Notifications are in the `LaraNet.Mail` package, namespace `LaraNet.Notifications`. A notification goes to a
notifiable through the `mail`, `database` and `broadcast` channels, or a channel the app adds, as in Laravel. The
[parity table](../parity/mail.md#notification) maps each Laravel method, and the
[M18 decision](../decisions/2026-12-15-m18-mail.md) explains the differences.

## Configuration

```csharp
services.AddMail(mail => { /* see Mail */ });
services.AddNotifications(database: database =>
    database.DataSource = sp => sp.GetRequiredService<NpgsqlDataSource>());   // the notifications table
```

`NotificationOptions.Extend(name, factory)` adds a channel.

## A notification

A notification derives from `Notification`, chooses its channels in `Via`, and implements one interface per channel:
`IMailNotification` (`toMail`), `IDatabaseNotification` (`toDatabase`), `IArrayNotification` (`toArray`) and
`IBroadcastableNotification` (`toBroadcast`). This one is the publishing sample's
([`PostPublished.cs`](../../samples/Publishing/Publishing.App/App/Notifications/PostPublished.cs)):

```csharp
public sealed class PostPublished(int postId, string slug, string title, string url)
    : Notification, IMailNotification, IDatabaseNotification
{
    public override IReadOnlyList<string> Via(INotifiable notifiable) => [NotificationChannels.Mail, NotificationChannels.Database];

    public MailMessage ToMail(INotifiable notifiable) => new MailMessage()
        .Subject("Your post was published")
        .Greet($"Hello {(notifiable as Author)?.Name}!")
        .Line($"\"{title}\" is now live.")
        .Action("View post", url)
        .Line("Thank you for writing.");

    public JsonObject ToDatabase(INotifiable notifiable) => new() { ["post_id"] = postId, ["slug"] = slug, ["url"] = url };
}
```

`MailMessage` is Laravel's notification mail (`Subject`, `Greet`, `Line`, `Action`, `Salute`, `Success()`, `Error()`)
rendered with Laravel's `notifications::email` view. A notification that implements `IShouldQueue` is queued, one job
per notifiable and channel.

## Notifiables and sending

A notifiable implements `INotifiable` (its `NotifiableType` and `NotifiableKey` are the database row's
`notifiable_type` and `notifiable_id`) and `IMailRecipient` for the mail channel.

```csharp
await author.NotifyAsync(request.Notifications(), new PostPublished(...));          // $user->notify(...)
await request.Notifications().SendAsync(authors, new PostPublished(...));          // Notification::send(...)
await request.Notifications().Route("mail", "ops@example.com").NotifyAsync(...);    // on-demand
```

The database channel stores rows in Laravel's `notifications` table, so `read_at`, `MarkAsRead` and unread counts work
as in Laravel; the publishing sample's `/api/v1/me/notifications` lists them.

## Testing

`Notification.Fake(app)` from `LaraNet.Testing` records what was sent, with Laravel's assertions. See
[Testing](testing.md#mail-and-notifications).

# Mail

The `LaraNet.Mail` package is Laravel's mail with C# names: mailers configured like `config/mail.php`, mailables with an
envelope and content, Markdown mail with Laravel's components and theme, and queued mail through the
[queue](queues.md). It depends on `LaraNet.Core` and Markdig. The [parity table](../parity/mail.md) maps every Laravel
method to its LaraNet equivalent, and the [M18 decision](../decisions/2026-12-15-m18-mail.md) explains the differences.

Views are typed [Blade views](views.md), not view-name strings: where Laravel writes
`markdown: 'mail.order-shipped', with: [...]`, LaraNet writes `new Content { Markdown = new Views_Mail_OrderShipped(order) }`.

## Configuration

```csharp
// config/mail.php
services.AddMail(mail =>
{
    mail.Default = "smtp";                                                    // MAIL_MAILER (Laravel's default: log)
    mail.AddSmtp("smtp", o => { o.Host = "127.0.0.1"; o.Port = 1025; });      // mailers.smtp
    mail.AddLog("log");                                                       // mailers.log
    mail.AddArray("array");                                                   // mailers.array
    mail.AddFailover("failover", ["smtp", "log"], retryAfter: 60);            // mailers.failover
    mail.AddRoundRobin("roundrobin", ["smtp", "smtp2"]);                      // mailers.roundrobin
    mail.From = new Address("hello@example.com", "Example");                  // from
    mail.AppName = "Example"; mail.AppUrl = "https://example.com";            // config('app.name'), config('app.url')
    mail.Markdown.Theme = "default";                                          // markdown.theme
});
```

The SMTP client is LaraNet's own; `SmtpOptions` has Laravel's `scheme`, `url`, `host`, `port`, `username`,
`password`, `timeout` and `local_domain`. The publishing sample reads them from `MAIL_*` variables
([`AppNotifications.cs`](../../samples/Publishing/Publishing.App/App/Notifications/AppNotifications.cs)).
`MailOptions.Extend(name, factory)` adds a transport the package does not ship (SES, Postmark and the like).

## Mailables

A mailable derives from `Mailable` and overrides `Envelope()`, `Content()`, `Attachments()` and `Headers()`, as in
Laravel 12. A mailable that also implements `IShouldQueue` is queued when it is sent.

```csharp
public sealed class OrderShipped(Order order) : Mailable
{
    public override Envelope? Envelope() => new() { Subject = "Order Shipped" };

    public override Content? Content() => new() { Markdown = new Views_Mail_OrderShipped(order) };
}
```

A Markdown view uses Laravel's components (`<x-mail::message>`, `button`, `panel`, `table`, `subcopy`):

```html
@model(Order)
<x-mail::message>
# Order shipped

Your order {{ Model.Number }} is on its way.

<x-mail::button :url="Model.TrackingUrl">Track it</x-mail::button>
</x-mail::message>
```

To change a component or the theme, add `Views/vendor/mail/html/<component>.blade.html` (and the `text` variant) to
the app, as `vendor:publish --tag=laravel-mail` does.

## Sending

```csharp
await request.Mail().To(user).SendAsync(new OrderShipped(order));          // Mail::to($user)->send(...)
await request.Mail().To(user).QueueAsync(new OrderShipped(order));         // ->queue(...)
await request.Mail().Mailer("log").To("ops@example.com").SendNowAsync(new OrderShipped(order));
```

`request.Mail()` returns the `IMailManager`; outside a request, inject `IMailManager`. `To`, `Cc` and `Bcc` take an
`Address`, a string, an `IMailRecipient` (something with `Email` and `Name`) or lists of them. A queued mailable runs
as the `LaraNet.Mail.SendQueuedMailable` job on the [queue](queues.md).

## Testing

`Mail.Fake(app)` from `LaraNet.Testing` records what the app sends and queues, with Laravel's assertions. See
[Testing](testing.md#mail-and-notifications).

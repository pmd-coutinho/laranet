# M18 · Mail and notifications: parity with Laravel 12

This table maps every public method of the following Laravel 12 pieces to its LaraNet equivalent, or says why it is left out:

- The `Mail` facade: the `MailManager` and a `Mailer`.
- `PendingMail`.
- `Mailable`, with its `Envelope`, `Content`, `Headers` and `Attachment`.
- The callback `Message`.
- The notification `MailMessage`, with `SimpleMessage`.
- `Notification`.
- The `Notification` facade: `ChannelManager` and `NotificationSender`.
- The `Notifiable` traits: `RoutesNotifications` and `HasDatabaseNotifications`.
- `DatabaseNotification` and `AnonymousNotifiable`.
- The `config/mail.php` options.

The Laravel source compared is `laravel/framework` 12.x (v12.77.0), `src/Illuminate/{Mail,Notifications}`. The decision record is [2026-12-15-m18-mail.md](../decisions/2026-12-15-m18-mail.md). [Rendering](#rendering) lists what is compared with Laravel byte for byte, and the differences that remain.

Status words:

- **Same** behaves as Laravel's. Each claim names the test that backs it, or belongs to a group the [tests section](#tests) covers.
- **Different** exists but differs as described.
- **Left out** does not exist; the reason is given.
- **Later** belongs to a planned milestone.

.NET naming applies throughout: methods are PascalCase, and I/O methods are `async` and end in `Async`.

Everything lives in the `LaraNet.Mail` package, in the namespaces `LaraNet.Mail`, `LaraNet.Mail.Transport` and `LaraNet.Notifications`. It depends on `LaraNet.Core` and Markdig.

Views are typed Blade (M10) template instances, not view-name strings. Where Laravel writes `markdown: 'mail.order-shipped', with: [...]`, LaraNet writes `new Content { Markdown = new Views_Mail_OrderShipped(order) }`. This difference runs through every table below, so no row repeats it.

## Configuration (`config/mail.php`)

```csharp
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

| Laravel | LaraNet | Status | Notes |
|---|---|---|---|
| `default` | `MailOptions.Default` | Same | |
| `mailers.*.transport = smtp`: `scheme`, `url`, `host`, `port`, `username`, `password`, `timeout`, `local_domain` | `AddSmtp(name, o => ...)`: `Scheme` (`smtp`/`smtps`), `Url`, `Host`, `Port`, `Username`, `Password`, `Timeout`, `LocalDomain`, `RestartThreshold` | Same | Our own SMTP client, with no NuGet package. It does, as Symfony's `EsmtpTransport` does: <ul><li>EHLO with a HELO fallback;</li><li>`STARTTLS` when offered, unless `AutoTls = false`; `RequireTls` refuses to go on without it; `auto_tls` and `require_tls` are read as PHP's `FILTER_VALIDATE_BOOL` reads them (`1`, `true`, `on`, `yes` in any case), as is the publishing app's `MAIL_REQUIRE_TLS`;</li><li>`local_domain` must be a host name or an address literal, since EHLO sends it as given;</li><li>implicit TLS for `smtps` or port 465;</li><li>AUTH with `CRAM-MD5`, `LOGIN`, `PLAIN` and `XOAUTH2`, in that order, each only when offered, with `RSET` and the next one after a refusal, and Symfony's error listing them;</li><li>`timeout` (default 60 s) for each connect, read and write, as PHP's stream timeout, not for the whole send;</li><li>every bare CR and LF in the message made CRLF before dot-stuffing, so `<LF>.<CR><LF>` cannot end the data early (SMTP smuggling);</li><li>`RSET` between messages on one connection, `NOOP` before a send after 100 seconds idle (`ping_threshold`), a new connection after `RestartThreshold` messages (`restart_threshold`, default 100; also `?restart_threshold=` in the URL);</li><li>the connection dropped after any failure, timeout or cancellation, so a half-finished transaction is never reused;</li><li>the timeout covers a whole reply, and a reply of more than 1,000 lines fails, so a server that keeps sending `250-` lines cannot hold a send (Symfony waits for ever);</li><li>IDN domains sent as punycode, `SMTPUTF8` for a non-ASCII local part;</li><li>`QUIT` on dispose.</li></ul> Tested against Mailpit and a scripted server |
| `mailers.*.transport = log`, `channel` | `AddLog(name, channel)` | Different | Writes the whole MIME message to an `ILogger` category (`channel`, default `LaraNet.Mail`) at `Debug`, as Laravel logs at `debug`. Laravel's `LogTransport` also decodes quoted-printable parts so the log is readable; LaraNet logs the message exactly as it would be sent |
| `mailers.*.transport = array` | `AddArray(name)` | Same | `ArrayTransport.Messages` holds the `SentMessage`s; `Flush()` |
| `mailers.*.transport = failover`, `mailers`, `retry_after` | `AddFailover(name, mailers, retryAfter)` | Same | Symfony's `FailoverTransport`: when a mailer throws, the next one is tried, and a failed mailer is skipped for `retry_after` seconds (default 60). When all fail it throws |
| `mailers.*.transport = roundrobin`, `mailers`, `retry_after` | `AddRoundRobin(name, mailers, retryAfter)` | Same | Symfony's `RoundRobinTransport`: starts at a random mailer, then rotates, and skips a failed one for `retry_after` |
| `transport = sendmail`, `ses`, `ses-v2`, `postmark`, `resend`, `mailgun` | — | Left out | Each needs a vendor SDK or a local binary. `MailOptions.Extend(name, (services, options) => ITransport)` adds any of them |
| `from.address`, `from.name` | `MailOptions.From` | Same | Laravel's `alwaysFrom`: used when the message has no From |
| `reply_to`, `to`, `return_path` | `MailOptions.ReplyTo`, `To`, `ReturnPath` | Same | `to` overrides every recipient and drops Cc and Bcc, as `Mailer::setGlobalToAndRemoveCcAndBcc` does |
| `markdown.theme` | `MailOptions.Markdown.Theme` | Same | `default` is Laravel's `default.css`, embedded. `Markdown.AddTheme(name, css)` adds another |
| `markdown.paths` | `Views/vendor/mail/html/*.blade.html`, `Views/vendor/mail/text/*.blade.html` in the app | Different | The app overrides a component by adding the file, as `vendor:publish --tag=laravel-mail` does. There are no other paths, because the templates are compiled. The package's defaults are compiled into the app by `buildTransitive/LaraNet.Mail.targets`; an app file with the same name replaces the default |
| `mailers.*.url` (DSN) | `SmtpOptions.Url` | Same | `smtp://user:pass@host:port?local_domain=...` |

## `Mail` facade: `MailManager` and `Mailer`

`IMailManager` is the facade, registered by `AddMail`; its members not on a mailer go to the default one. `IMailer` is one mailer.

| Laravel | LaraNet | Status | Notes |
|---|---|---|---|
| `Mail::mailer($name)`, `Mail::driver($name)` | `IMailManager.Mailer(name)` | Same | Built once and cached |
| `Mail::build($config)`, `createSymfonyTransport` | — | Left out | Mailers are configured in `AddMail`, and there is no Symfony |
| `getDefaultDriver`, `setDefaultDriver` | `IMailManager.DefaultDriver { get; set; }` | Same | |
| `purge($name)`, `forgetMailers()` | `Purge(name)`, `ForgetMailers()` | Same | |
| `extend($driver, $callback)` | `MailOptions.Extend(name, factory)` | Different | At configuration time, not on the running manager |
| `alwaysFrom`, `alwaysReplyTo`, `alwaysReturnPath`, `alwaysTo` | Same names, or the options | Same | |
| `to`, `cc`, `bcc` | `To(...)`, `Cc`, `Bcc` → `PendingMail` | Same | They accept an `Address`, a string, an `IMailRecipient` (something with `Email` and `Name`), or lists of them |
| `send(Mailable)` | `SendAsync(mailable)` | Same | Queues the mailable when it is `IShouldQueue`, as Laravel does, and returns `null` |
| `send($view, $data, $callback)` | `SendAsync(Template? html, Template? text, Action<Message> callback)` | Different | Typed views. The `$view` array form (`['html' => ..., 'text' => ...]`) becomes the two parameters |
| `sendNow(...)` | `SendNowAsync(...)` | Same | |
| `html($html, $callback)`, `raw($text, $callback)`, `plain($view, $data, $callback)` | `HtmlAsync`, `RawAsync`, `PlainAsync` | Same | |
| `render($view, $data)` | `Render(Template view)` | Same | |
| `queue(Mailable, $queue)`, `onQueue`, `queueOn` | `QueueAsync(mailable, queue)` | Same | Through M16's queue, as job `LaraNet.Mail.SendQueuedMailable`. The queued mailable remembers its mailer |
| `later($delay, Mailable, $queue)`, `laterOn` | `LaterAsync(delay, mailable, queue)` | Same | |
| `getSymfonyTransport`, `setSymfonyTransport` | `IMailer.Transport { get; set; }` | Different | LaraNet's `ITransport` |
| `getViewFactory`, `setQueue`, `getApplication`, `setApplication` | — | Left out | Views are compiled; the queue and the container come from DI |
| `macro`, `mixin`, `hasMacro`, `flushMacros` | — | Left out | Use C# extension methods |
| `Mail::fake()`, its assertions, `sent`, `queued` | `Mail.Fake(app)` in LaraNet.Testing | Yes | M19 phase 2b, through a test-only seam on `MailManager`; see the [testing parity table](testing.md#mail) |
| Events `MessageSending` (cancellable), `MessageSent` | `MessageSending`, `MessageSent` records through `IEventDispatcher` | Same | A `MessageSending` listener that returns `false` stops the send |
| `SentMessage` (`getMessageId`, `getOriginalMessage`, `getDebug`, `getEnvelope`) | `SentMessage.MessageId`, `Original`, `Debug`, `Envelope`, `Raw` | Same | `Debug` is the SMTP conversation, with credentials hidden |

## `PendingMail`

| Laravel | LaraNet | Status | Notes |
|---|---|---|---|
| `locale($locale)` | `Locale(locale)` | Same | |
| `to`, `cc`, `bcc` | `To`, `Cc`, `Bcc` | Same | `To(user)` takes the user's preferred locale (`IHasLocalePreference.PreferredLocale()`) when no locale is set, as Laravel does |
| `send`, `sendNow`, `queue`, `later` | `SendAsync`, `SendNowAsync`, `QueueAsync`, `LaterAsync` | Same | |

## `Mailable`

A mailable is a class that derives from `LaraNet.Mail.Mailable`. Only a queued mailable (`IShouldQueue`) needs a payload. For one, the source generator writes the code that stores its public properties on the queue, reusing M16's payload writer, so nothing uses reflection. A property that cannot be stored is an LN281 build error.

| Laravel | LaraNet | Status | Notes |
|---|---|---|---|
| `envelope()`, `content()`, `attachments()`, `headers()` | `override Envelope? Envelope()`, `Content? Content()`, `IEnumerable<Attachment> Attachments()`, `Headers? Headers()` | Same | The envelope's subject wins over `Subject(...)`, as in Laravel |
| `build()` | `override void Build()` | Same | The older fluent style. It runs before the envelope and content are read |
| `send($mailer)` | `SendAsync(IMailer)` | Same | |
| `queue($queue)`, `later($delay, $queue)` on the mailable | — | Different | Queue it through the mailer: `QueueAsync(mailable)`, `LaterAsync(delay, mailable)` |
| `render()` | `Render(services)` | Same | The HTML body |
| Returning a mailable from a route (browser preview) | `MailPreview.Response(mailable, services)` or `MailPreview.Response(request, mailable)` | Same | A `text/html` response with the rendered HTML, as `Mailable::toResponse` |
| `buildViewData()`, `with($key, $value)`, `buildViewDataUsing` | — | Different | Views are typed: their data are what the mailable passes to the view's constructor |
| `locale($locale)` | `Locale(locale)` | Same | Rendered in that locale through M14 (`Lang` in the view, `MailTemplate.Trans` in the components) |
| `priority($level)` | `Priority(level)` | Same | `X-Priority: 1 (Highest)` … `5 (Lowest)` |
| `from`, `to`, `cc`, `bcc`, `replyTo` and `hasFrom`, `hasTo`, `hasCc`, `hasBcc`, `hasReplyTo` | Same names | Same | |
| `subject`, `hasSubject` | `Subject`, `HasSubject` | Same | The default subject is Laravel's `Str::title(Str::snake(class, ' '))`: `OrderShipped` gives `Order Shipped` |
| `markdown($view)`, `view($view)`, `html($html)`, `text($view)` | `Markdown(template)`, `View(template)`, `Html(string)`, `Text(template)` | Same | A Markdown view uses `<x-mail::...>` components, and its text part is its generated text twin |
| `attach($file, $options)`, `attachMany`, `attachData`, `hasAttachment`, `hasAttachedData` | Same names | Same | Options: the name and the MIME type |
| `attachFromStorage`, `attachFromStorageDisk`, `hasAttachmentFromStorage*` | — | Left out | There are no filesystem disks yet |
| `tag`, `hasTag`, `metadata`, `hasMetadata` | Same names | Same | Written as `X-Tag` and `X-Metadata-{key}` headers, as Symfony's SMTP transport does |
| `mailer($name)` | `Mailer(name)`, `MailerName` | Same | |
| `theme` property | `Theme` | Same | |
| `withSymfonyMessage($callback)` | `WithMessage(Action<MimeMessage>)` | Different | LaraNet's MIME message, not Symfony's |
| `__call` (`withFoo`) | — | Left out | Dynamic methods |
| `assertFrom` … `assertHasMetadata`, `assertSeeInHtml` and the others | Extension methods on `Mailable` in LaraNet.Testing | Yes | M19 phase 2b, except the storage-disk attachment assertions; see the [testing parity table](testing.md#mailable-assertions) |
| `ShouldQueue` mailable | `: Mailable, IShouldQueue` | Different | `OnConnection`, `OnQueue`, `Delay`, `AfterCommit`, `Tries`, `Timeout`, `MaxExceptions`, `Backoff`, `RetryUntil`, `Failed`. Laravel serializes the whole object; LaraNet writes its public properties and the fluent state. Content set fluently with `Html(...)` travels. `View`, `Markdown`, `Text` and `WithMessage` called outside `Build()` hold a compiled view or a callback, which cannot be serialized, so dispatching such a mailable throws rather than losing them; set them in `Content()` or `Build()`, which run in the worker |
| `Envelope(from, to, cc, bcc, replyTo, subject, tags, metadata, using)` | `new Envelope { From, To, Cc, Bcc, ReplyTo, Subject, Tags, Metadata, Using }` | Same | `Using` takes `Action<MimeMessage>` |
| `Content(view, html, text, markdown, with, htmlString)` | `new Content { View/Html, Text, Markdown, HtmlString }` | Same | |
| `Headers(messageId, references, text)` | `new Headers { MessageId, References, Text }` | Same | `MessageId` and each of `References` must be an `addr-spec` (`id@domain`), or `ArgumentException`, as Symfony's `IdentificationHeader` checks; angle brackets are taken off. Text header names and values with CR or LF are refused |
| `Attachment::fromPath`, `fromData`, `as`, `withMime` | `Attachment.FromPath`, `FromData`, `As`, `WithMime` | Same | `WithMime` takes `type/subtype` (RFC 2045 tokens, each at most 127 characters as RFC 6838 allows) only, so no line break or parameter can reach the header. A non-ASCII or long file name is written as RFC 2231 (`filename*=utf-8''...`, continued as `filename*0*=`, `filename*1*=`), as Symfony's `ParameterizedHeader` does |
| `Address` (Symfony) | `new Address(email, name)` | Same | The e-mail must be a valid `addr-spec` (dot-atom or quoted local part, with `"` and `\` only as quoted pairs; dot-atom or literal domain; UTF-8 allowed); control characters and line breaks are refused, in the name too. An address longer than 900 octets is refused, since it cannot be folded to fit a 998-octet header line (Symfony writes it over the limit). A long display name is folded: an ASCII name at its spaces, a non-ASCII one as encoded words on lines of their own. A non-ASCII domain goes out as punycode (`EncodedEmail`), as Symfony's `getEncodedAddress` |
| `Attachment::fromUrl($url)` | `Attachment.FromUrl(url)`, fetched asynchronously through M24's HTTP client when the mail is sent | Different | Only `http` and `https`, a 30-second timeout, at most 5 redirects, at most `MailOptions.MaxUrlAttachmentBytes` (10 MiB), and private, loopback and link-local addresses refused unless `MailOptions.AllowPrivateNetworkAttachments`. While that guard is on, no proxy is used. The HTTP client's global options and middleware never apply, and TLS is always verified, even after a global `WithoutVerifying`. See [HTTP client](http-client.md#mail-attachmentfromurl-m18). `MailUrlAttachmentM24Tests` |
| `Attachment::fromUploadedFile`, `fromStorage*` | — | Left out | There is no filesystem disk in the mail package |
| `Attachable` contract | `IAttachable.ToMailAttachment()` | Same | |

## The callback `Message`

| Laravel | LaraNet | Status | Notes |
|---|---|---|---|
| `from`, `sender`, `returnPath`, `to`, `cc`, `bcc`, `replyTo`, `subject`, `priority` | Same names | Same | |
| `forgetTo`, `forgetCc`, `forgetBcc` | Same names | Same | |
| `attach`, `attachData` | Same names | Same | |
| `embed($file)`, `embedData($data, $name)` → `cid:` | `Embed(path)`, `EmbedData(bytes, name, mime)` → `"cid:..."` | Same | Inline parts in `multipart/related`. In a template, Laravel's `$message->embed(...)` is `Message.Current!.Embed(...)`, because the message being built is ambient while the view renders |
| `getSymfonyMessage()` | `Mime` | Different | LaraNet's `MimeMessage` |

## Markdown mail

| Laravel | LaraNet | Status | Notes |
|---|---|---|---|
| `<x-mail::message>`, `button`, `panel`, `table`, `subcopy`, `header`, `footer`, `layout` | Same tags | Same | Laravel's templates ported to the LaraNet Blade dialect, in HTML and text variants |
| `default.css` theme, inlined by `tijsverkoyen/css-to-inline-styles` | The same theme, inlined by a port of `CssToInlineStyles` with Symfony's CSS selector | Same | Includes libxml2's HTML parsing and re-serialization, which decides the exact output |
| `Markdown::parse` (league/commonmark, tables, no unsafe links) | Markdig with CommonMark and pipe tables, its renderers adjusted to league's output | Same for the corpus | See [Rendering](#rendering) |
| `Markdown::withSecuredEncoding()` | `MailOptions.Markdown.SecuredEncoding = true` | Same | Off by default, as in Laravel. When on, every `{{ }}` echo in a Markdown mail's HTML render also has `\`, `[` and `]` backslash-escaped, so user data cannot become a Markdown link or image. The publishing app turns it on |
| `vendor:publish --tag=laravel-mail` | Add `Views/vendor/mail/{html,text}/<component>.blade.html` | Different | See the configuration table |
| The text part's `html_entity_decode` and `strip_tags`, and blank-line folding | Same | Same | PHP's `strip_tags` state machine and entity table, ported |

## `Notification`

A notification is a class that derives from `LaraNet.Notifications.Notification`. Laravel finds channels by method name; LaraNet finds them by interface:

- `IMailNotification.ToMail` returns a `MailMessage`. `IMailableNotification.ToMail` returns a `Mailable`.
- `IDatabaseNotification.ToDatabase` returns a `JsonObject`.
- `IBroadcastableNotification.ToBroadcast` returns a `BroadcastMessage`.
- `IArrayNotification.ToArray` is the fallback for both database and broadcast, as in Laravel.

The generator checks a `Via` that returns channel constants: a channel without its interface is an LN287 build error. A `Via` it cannot read, such as one computed at run time, is checked when the notification is sent.

| Laravel | LaraNet | Status | Notes |
|---|---|---|---|
| `via($notifiable)` | `abstract IReadOnlyList<string> Via(INotifiable)` | Same | `NotificationChannels.Mail`, `Database`, `Broadcast`, or a name added with `NotificationOptions.Extend`. An unknown name throws `Driver [x] not supported.` |
| `toMail` | `IMailNotification` or `IMailableNotification` | Same | A `MailMessage` is sent with the ported `notifications::email` view, or the one the message names |
| `toDatabase`, `toArray` | `IDatabaseNotification`, `IArrayNotification` | Same | |
| `databaseType($notifiable)` | `override string? DatabaseType(notifiable)` | Same | The default is the class name with backslashes (`App\Notifications\PostPublished`), as Laravel stores `get_class($notification)` |
| `toBroadcast` returning `BroadcastMessage` | `IBroadcastableNotification.ToBroadcast` → `BroadcastMessage(JsonObject)` with `OnConnection` and `OnQueue` | Same | Event `Illuminate\Notifications\Events\BroadcastNotificationCreated`, with the payload data plus `id` and `type`, as Echo's `.notification()` expects |
| `broadcastOn()`, `broadcastType()` | `override BroadcastOn()`, `BroadcastType()` | Same | As `BroadcastNotificationCreated::broadcastOn`: an on-demand notifiable's `broadcast` route wins (`Arr::wrap`: a name, a `Channel`, or a list; a name is a public channel of that name), then the notification's `BroadcastOn()`, then the notifiable's `ReceivesBroadcastNotificationsOn`, then `private-{Type}.{key}` |
| `broadcastWith()`, `broadcastAs()` | `override JsonObject? BroadcastWith()`, `string? BroadcastAs()` | Same | Used for the event's payload and name when they return a value, as `BroadcastNotificationCreated` does |
| `initialDatabaseReadAtValue($notifiable)` | `override DateTime? InitialDatabaseReadAtValue(notifiable)` | Same | The database row's `read_at` when it is stored; `null` by default |
| `shouldSend($notifiable, $channel)` | `override bool ShouldSend(notifiable, channel)` | Same | |
| `locale($locale)`, `$locale` | `Locale(locale)`, `LocaleName` | Same | The order is: the notification's locale, then the sender's (`Locale(...)` on the dispatcher), then the notifiable's preference |
| `$id` | `Id` | Different | A new uuid for each notifiable, shared by that notifiable's channels, as `NotificationSender` does. An id set in advance is kept when there is one notifiable, as in Laravel. With several notifiables Laravel keeps it for all of them and the second database insert fails on the duplicate key; LaraNet gives each notifiable a UUIDv5 derived from the id and the notifiable's type and key, so every row is stored and a retry of the same send gives the same ids. Storing an id that belongs to another notifiable, or to another notification type for the same notifiable, throws; a retry of the same notification for the same notifiable stores nothing new. A notifiable sent the same preset id once in a batch and once alone gets two ids (the derived one, then the preset one); a retry keeps the batch, so this matters only to an app that re-sends on purpose |
| `ShouldQueue` notification, `viaQueues`, `viaConnections`, `withDelay`, `afterCommit`, `middleware`, `failed`, `tries`, `backoff`, `timeout`, `retryUntil` | `: Notification, IShouldQueue` with `ViaQueues()`, `ViaConnections()`, `WithDelay(notifiable, channel)`, `AfterCommit()`, `Middleware(notifiable, channel)`, `Failed(e)`, `Tries`, `Backoff`, `Timeout`, `RetryUntil` | Same | One queued job (`LaraNet.Notifications.SendQueuedNotifications`) for each notifiable and channel, as Laravel does. The notifiable is stored as its key and fetched again. The middleware is rebuilt from the notification when the job runs, not serialized |
| `deleteWhenMissingModels` | — | Left out | A missing notifiable fails the job |
| Events `NotificationSending` (cancellable), `NotificationSent`, `NotificationFailed` | Same names | Same | A failing channel dispatches `NotificationFailed`, then rethrows |

## `MailMessage` (notification mail)

| Laravel | LaraNet | Status | Notes |
|---|---|---|---|
| `level`, `success`, `error` | `WithLevel`, `Success()`, `Error()` | Same | The button colour follows the level |
| `subject`, `greeting`, `salutation` | `Subject`, `Greet`, `Salute` | Same | Without a subject, the notification's class name, as Laravel does |
| `line`, `lineIf`, `lines`, `linesIf`, `with` | `Line`, `LineIf`, `Lines`, `LinesIf` | Same | A line is a string, formatted as Laravel formats it (trimmed, newlines joined), or `HtmlContent`, which is Laravel's `Htmlable` |
| `action($text, $url)` | `Action(text, url)` | Same | `DisplayableActionUrl` drops `mailto:` and `tel:` |
| `toArray()` | `ToArray()` | Same | |
| `mailer($mailer)` | `Mailer(name)` | Same | |
| `view`, `text`, `markdown`, `template` | `View(html, text)`, `Text(template)`, `Markdown(template)` | Same | |
| `theme($theme)` | `WithTheme(name)` | Same | |
| `from`, `replyTo`, `cc`, `bcc`, `attach`, `attachMany`, `attachData`, `tag`, `metadata`, `priority` | `From`, `ReplyTo`, `Cc`, `Bcc`, `Attach`, `AttachData`, `Tag`, `WithMetadata`, `Priority` | Same | |
| `viewData`, `with` data for a custom view | `WithData(key, value)`, `ViewData` | Same | |
| `data()`, `render()` | — | Left out | Render a notification mail by sending it through the array mailer |
| `withSymfonyMessage` | `WithMessage(Action<MimeMessage>)` | Different | |

## `Notification` facade: `ChannelManager` and `NotificationSender`

`INotificationDispatcher` is the facade, registered by `AddNotifications`; `request.Notifications()` returns it.

| Laravel | LaraNet | Status | Notes |
|---|---|---|---|
| `Notification::send($notifiables, $n)` | `SendAsync(notifiable or notifiables, n)` | Same | Queues `IShouldQueue` notifications |
| `Notification::sendNow($notifiables, $n, $channels)` | `SendNowAsync(notifiables, n, channels)` | Same | Clones the notification for each channel, as Laravel does |
| `Notification::route($channel, $route)` | `Route(channel, route)` → `AnonymousNotifiable` | Same | A mail route can be an address string, an `Address`, a list of them, or Laravel's `[email => name]` as a `Dictionary<string, string>`; all of them survive the queue |
| `locale($locale)` | `Locale(locale)` | Same | |
| `channel($name)`, `driver($name)` | `Channel(name)` | Same | |
| `extend($driver, $callback)` | `NotificationOptions.Extend(name, factory)` | Different | At configuration time |
| `getDefaultDriver`, `deliversVia`, `deliverVia` | — | Left out | A channel is always named in `Via` |
| `getDrivers`, `forgetDrivers`, `getContainer`, `setContainer`, `macro` | — | Left out | DI container and extension methods |
| `Notification::fake()` and its assertions | `Notification.Fake(app)` in LaraNet.Testing | Yes | M19 phase 2b, through a test-only seam on `NotificationDispatcher`; see the [testing parity table](testing.md#notifications) |

## Notifiable users (`RoutesNotifications`, `HasDatabaseNotifications`)

A user is notifiable when it implements `INotifiable`, whose members have Laravel's defaults. A notifiable that is also an `IQueueableEntity<TKey>` (with an `int`, `long`, `string` or `Guid` key) can receive queued notifications: the generator registers it, so the worker can fetch it again through M16's `IQueueModelResolver`. Another key type is an LN288 warning.

| Laravel | LaraNet | Status | Notes |
|---|---|---|---|
| `notify($instance)` | `notifiable.NotifyAsync(dispatcher, n)` | Different | The dispatcher comes from DI, not a global container |
| `notifyNow($instance, $channels)` | `notifiable.NotifyNowAsync(dispatcher, n, channels)` | Different | The same |
| `routeNotificationFor($driver, $n)`, `routeNotificationForMail` | `RouteNotificationFor(channel, n)` | Same | Mail falls back to `IMailRecipient.Email`, as Laravel falls back to `$this->email`. The bare address has no name, as in Laravel. Return `null` to skip the channel |
| `receivesBroadcastNotificationsOn()` | `ReceivesBroadcastNotificationsOn(n)` | Same | The default is the private channel `{full type name}.{key}`, matching Laravel's `App.Models.User.1` (M12's `IHasBroadcastChannel` wins when present) |
| `getMorphClass()` (`notifiable_type`) | `NotifiableType` | Different | The default is the .NET full name (`Publishing.App.Models.User`), not a PHP class. Override it to share a table with a Laravel app |
| `preferredLocale()` (`HasLocalePreference`) | `IHasLocalePreference.PreferredLocale()` (M14) | Same | |
| `notifications()` | `DatabaseNotifications.ForAsync(notifiable)` | Different | There is no Eloquent relation, but it gives the same rows, newest first |
| `readNotifications()`, `unreadNotifications()` | `ReadAsync`, `UnreadAsync` | Same | |
| `DatabaseNotification::markAsRead`, `markAsUnread`, `read`, `unread`, `delete` | `MarkAsReadAsync(id)`, `MarkAsUnreadAsync(id)`, `IsRead`, `IsUnread`, `DeleteAsync(id)` | Same | |
| `$user->unreadNotifications->markAsRead()`, `$user->notifications()->delete()` | `MarkAllAsReadAsync(notifiable)`, `DeleteAllAsync(notifiable)` | Same | |
| `DatabaseNotificationCollection::markAsUnread`, `scopeRead`, `scopeUnread`, `notifiable()` | — | Left out | There is no query builder over the table |
| `notifications` table: `id` uuid, `type`, `notifiable_type`, `notifiable_id`, `data` text, `read_at`, timestamps | The same columns on PostgreSQL. `DatabaseNotifications.CreateTableSql` and `EnsureTableAsync` create it | Same | `notifiable_id` is `bigint` by default, from `DatabaseNotificationOptions.NotifiableKeyType`; Laravel's `morphs` gives `unsignedBigInteger`. `data` is written as PHP's `json_encode` writes it (escaped `/`, `\uXXXX`, `[]` for an empty object), so a Laravel app reads the same text |

## `AnonymousNotifiable` (on-demand notifications)

| Laravel | LaraNet | Status | Notes |
|---|---|---|---|
| `route($channel, $route)` | `Route(channel, route)` | Same | `database` throws, as Laravel does. The database channel is skipped for an anonymous notifiable |
| `notify`, `notifyNow` | `NotifyAsync`, `NotifyNowAsync` | Same | Queued, its routes travel in the payload: strings, `Address`es, `Channel`s, lists of them and `[email => name]` maps. A route of another type cannot be serialized and throws when the notification is dispatched, not on every attempt in the worker |
| `routeNotificationFor($driver)` | `RouteNotificationFor(channel, n)` | Same | |
| `getKey()` | `NotifiableKey` (`null`) | Same | |

## Rendering

Laravel's output for a shared set of cases is recorded in `conformance/m18-laravel/recorded/laravel.json`, using PHP 8.4.28, libxml 2.15.4, Laravel 12.77.0, league/commonmark 2.10 and css-to-inline-styles 2.x. `MailConformanceM18Tests` compares LaraNet's output with it, and all 104 cases are byte-identical:

| Group | Cases | What is compared |
|---|---|---|
| `markdown` | 43 | `Markdown::parse` HTML: paragraphs, headings (ATX and setext), emphasis, links (including unsafe and reference links), images (the `alt` text as league's `getAltText` builds it), lists, quotes, code, HTML blocks and inline HTML, comments, hard breaks, entities, escapes, pipe tables (including a pipe inside a code span, which GFM splits on) |
| `inline` | 36 | `CssToInlineStyles::convert` of HTML with the default theme and other CSS: specificity, `!important`, existing `style` attributes, selectors, libxml2's re-serialization (void elements, entities, implied tags, whitespace) |
| `strip_tags` | 9 | PHP's `strip_tags` |
| `notifications` | 10 | A `MailMessage` rendered as `MailChannel` renders it: HTML, text and subject, in `en` and `pt`, with levels, actions, `mailto:` actions, special characters, multi-line lines and a salutation (`Htmlable` lines are tested in LaraNet only) |
| `mailables` | 5 | Three shared Markdown templates (`views/mail/*.blade.php` and `tests/LaraNet.Tests/Views/mail/*.blade.html`) with buttons, tables, panels, subcopy, `@if`/`@foreach`/`@isset` and translations: HTML and text |

### Differences that remain

1. **The templates are ported, not shared.** LaraNet's Blade dialect is not PHP Blade:
   - Expressions are C#, for example `:url="Model.Url"`.
   - Views declare `@model` or `@props`.
   - There are no conditional slots or attribute bags beyond M10's.
   The ported components produce the same output, but a Laravel app's custom `.blade.php` mail view must be rewritten.
2. **The newline after a component's closing tag.** PHP's `?>` eats it in Laravel; LaraNet's general Blade keeps it. LaraNet eats it only after `x-mail::` component tags, which is where it changes mail output. Changing it for every component would change M10's page output.
3. **libxml2 versions.** The inliner reproduces libxml 2.15's HTML parser and serializer. Laravel's own output can change with the libxml2 its PHP is built with, because the parser and serializer change between libxml2 releases. LaraNet matches 2.15 only.
4. **Markdown beyond the corpus.** Markdig is not league/commonmark. The 43 cases cover what mail templates use. Inputs outside them, such as deeply nested HTML blocks, link reference edge cases and league extensions that Laravel does not enable, may render differently. A new difference is fixed by adding a case.
5. **MIME layout is not byte-compared with Symfony Mime.** Boundaries, Message-IDs and dates differ by nature. The structure is checked by Mailpit, which parses every test message:
   - `multipart/alternative` for text and HTML.
   - `multipart/related` for embeds.
   - `multipart/mixed` for attachments.
   - Quoted-printable bodies and RFC 2047 encoded headers.
   Header order and line folding are LaraNet's own. Three known differences from Symfony:
   - In unstructured headers (Subject, custom headers) and display names, a word too long for a 998-octet line is written as RFC 2047 encoded words; Symfony writes it unfolded, over the limit. Addresses, Message-IDs and Content-IDs cannot be folded, so ones over 900 octets are refused, and MIME types over RFC 6838's 127 characters a part are refused.
   - A long RFC 2231 parameter is split between text elements (whole characters); Symfony splits by groups of characters. Both decode to the same name.
   - A non-ASCII parameter has no RFC 2047 `name="=?utf-8?..."` fallback, as in Symfony.
6. **The log mailer** logs the message as sent, without Laravel's decoding of quoted-printable parts.

## Tests

| Area | Tests |
|---|---|
| Rendering against Laravel | `MailConformanceM18Tests` (104 cases) |
| Mailables, mailers, MIME | `Mail/MailM18Tests`: Markdown mailable with attachment, `Build()` style, default subject, browser preview, global `to`, cancelling `MessageSending`, raw and HTML sends, embeds, MIME encoding, failover, round robin, log, queued payload round trip |
| SMTP against Mailpit | `Mail/MailpitM18Tests`: a Markdown mailable with both parts and an attachment, one connection for several messages with AUTH, dot-stuffing, a refused connection, a mail notification, an on-demand notification |
| Notifications | `Mail/NotificationsM18Tests`, on PostgreSQL: the mail channel, default subject, locale order, the database row read back read and unread, ids, `ShouldSend` and `NotificationSending`, `NotificationFailed`, unknown channel, on-demand, no mail route, queued notifications (one job per channel), queued on-demand, PHP `json_encode` |
| Broadcast channel | `Mail/BroadcastNotificationsM18Tests`: a WebSocket client subscribed to the user's private channel on M12's server receives `BroadcastNotificationCreated` |
| Generator | `Mail/MailGeneratorM18Tests`: registration, LN280 to LN288 |
| Worker crash | `Mail/MailCrashM18Tests`: `kill -9` mid-send, after acceptance, and several mails through a worker process |
| Publishing app | `Mail/PublishingNotificationM18Tests`: publishing a post sends the author a mail (Mailpit) and a database row, a retry stores one row, and the author's inbox API lists it and marks it as read |
| Review fixes | `Mail/SmtpReviewM18Tests` (a scripted SMTP server: no bare CR or LF in DATA, the timeout per read, a cancelled send followed by a good one, AUTH order and fallback), `Mail/MailReviewM18Tests` (header injection through every header API, RFC 2231 names, addresses and IDN, fluent content on queued mailables, secured Markdown encoding, long header words, `MAIL_REQUIRE_TLS`, no use of Core's test seam), `Mail/NotificationsReviewM18Tests` (preset ids with several notifiables and retries, `[email => name]` on the queue, `initialDatabaseReadAtValue`), and on-demand broadcast routes in `Mail/BroadcastNotificationsM18Tests` |
| AOT | `tests/aot/LaraNet.Mail.AotProof` |

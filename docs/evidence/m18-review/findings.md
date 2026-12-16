# M18 review: findings

**2026-12-15 · Independent adversarial review of the uncommitted M18 work (mail and notifications), rebased on `ce521e0`.**

**Totals:** 0 critical, 7 major, 4 minor and 6 nits.

**Test runs:**

- The M18 tests: 156 of 156 pass in Release.
- The full Release suite: 3,467 of 3,467 pass, with nothing aborted. Every run used `taskset -c 0-7,10-31`.

**The probes** are outside the repository, under `/tmp/claude-1000/-home-pedrocoutinho-dev-laranet/9d5b72eb-8909-4101-862f-802916050745/scratchpad/`:

- `probe/`: a console app that references the worktree's `LaraNet.Mail` and the generator. Run it as `Probe <mode>`, where the mode is one of `mime`, `smuggle`, `mailpit`, `cancel`, `timeout`, `broadcast`, `dbid`, `routes`, `fluent`, `edge` or `views`.
- `edge/`: extra Markdown, inliner and Blade cases, with Laravel 12.77's answers on PHP 8.4.28 and libxml 2.15.4.

The scratchpad may be cleared. Each finding below repeats its reproduction in short.

## Major

### M1. Header injection through the attachment MIME type and `Headers().MessageId`, which lets a bare LF slip past the dot-stuffing

**Verdict:** CONFIRMED.

**Where:**
- `src/LaraNet.Mail/Mime/MimeWriter.cs:145` writes `part.ContentType` raw.
- `src/LaraNet.Mail/Mime/MimeWriter.cs:49` writes `message.MessageId` raw.
- `src/LaraNet.Mail/Mailables.cs:103` (`Attachment.WithMime`) accepts any string.
- `src/LaraNet.Mail/Mailable.cs:346` copies `Headers().MessageId` in.
- `src/LaraNet.Mail/Transport/SmtpTransport.cs:160` stuffs only `"\r\n."`.

**Reproduction:** `Probe mime` and `Probe smuggle`.

1. `Attachment.FromData(bytes, "f.bin").WithMime("application/pdf\r\nX-Injected: yes")` gives a top-level line `X-Injected: yes; name=f.bin` in the part's headers.
2. `MessageId = "abc@x>\r\nBcc: victim2@evil.test\r\nX-Z: <y"` gives these lines:

   ```
   Message-ID: <abc@x>
   Bcc: victim2@evil.test
   X-Z: <y>
   ```

   The injected text is in the top-level headers, so a blank line in it can replace the whole body.
3. **SMTP smuggling.** Send `WithMime("application/pdf\n.\r\nMAIL FROM:<ceo@bank.example>\r\nRCPT TO:<victim@example.org>\r\nDATA\r\n...")` through `SmtpTransport` to a capturing server. The DATA stream then contains `<LF>.<CR><LF>MAIL FROM:<ceo@bank.example>…`. Only `\r\n.` was stuffed, and the bare-LF end-of-data sequence went out unchanged.

   Some servers treat `<LF>.<CR><LF>` as the end of the data: Postfix before `smtpd_forbid_bare_newline`, Sendmail, and Exim (CVE-2023-51764/5/6). On those, the smuggled transaction is sent from the app's authenticated, SPF-aligned relay.

**Actual vs expected:**
- Symfony Mime, which Laravel uses, does not let either value through:
  - `IdentificationHeader` validates every id as an addr-spec and throws `RfcComplianceException`.
  - The parameterized `Content-Type` header encodes any token that contains CR, LF or control characters.
- RFC 5322 §2.2 says: "A field body … MUST NOT include CR and LF except when used in folding."
- RFC 5321 §4.5.2 assumes the message is lines ending in CRLF. A bare LF must not reach DATA.

The risk is real whenever an app passes an upload's content type (`IFormFile.ContentType`, or a JSON field) to `WithMime`, or passes an inbound message's id to `Headers.MessageId`. Both are ordinary patterns.

**Fix:**
- Validate `MimePart.ContentType` as `type/subtype` tokens, and `ContentId` and `MessageId` as `id-left@id-right` with no CR, LF, `<`, `>` or spaces. Throw `ArgumentException` otherwise.
- In `SmtpTransport.DeliverAsync`, turn every bare CR or LF into CRLF before dot-stuffing (as Symfony's `AbstractStream::replace` and MailKit do), or reject the message.
- Make `MimeMessage.Headers` read-only, so that every write goes through `SetHeader`/`AddHeader` (see N3).

### M2. Non-ASCII attachment names arrive as `utf-8''relat%C3%B3rio%20%C3%A7.pdf`

**Verdict:** CONFIRMED in Mailpit.

**Where:** `src/LaraNet.Mail/Mime/MimeWriter.cs:157-171` (`ParameterValue`), used at lines 145 and 147.

**Reproduction:** `Probe mailpit` sends `relatório ç.pdf` to Mailpit. The API's `Attachments[].FileName` comes back as `utf-8''relat%C3%B3rio%20%C3%A7.pdf`. The ASCII name `plain name.pdf` arrives correctly. The message carries:

```
Content-Disposition: attachment; name=utf-8''relat%C3%B3rio%20%C3%A7.pdf;
 filename=utf-8''relat%C3%B3rio%20%C3%A7.pdf
```

**Actual vs expected:**
- RFC 2231 §4 needs the asterisk: `filename*=utf-8''relat%C3%B3rio%20%C3%A7.pdf`. Without it the value is an ordinary token, and every client shows the literal text.
- Symfony's `ParameterizedHeader` writes `name*=` and `filename*=`.
- Any `pt` file name with an accent is mangled for every recipient. The PoC is localized to `pt`, and the existing tests only use ASCII names.

**Fix:** in the third branch of `ParameterValue`, return the name with a `*` suffix, so the parameter is written as `filename*=utf-8''…`. Optionally also write an RFC 2047 `name="=?utf-8?Q?…?="` for old clients, as Symfony does. Add a Mailpit test with a non-ASCII file name.

### M3. `SmtpOptions.Timeout` is a deadline for the whole send, not a per-read timeout

**Verdict:** CONFIRMED.

**Where:** `src/LaraNet.Mail/Transport/SmtpTransport.cs:120-121`, where `CancelAfter(Timeout)` covers the connect, the EHLO, AUTH, every RCPT, the whole body and the final reply.

**Reproduction:** `Probe timeout`. The fake server answers each command after 700 ms, and `Timeout = 2`. The send fails after 2,042 ms with `Connection could not be established with host … The operation was canceled.`, although no single wait came close to 2 s.

**Actual vs expected:**
- Symfony's `timeout` (`SocketStream::setTimeout`, which is `stream_set_timeout`) limits each read and write. Laravel's `mailers.smtp.timeout` means the same.
- Here, with the default of 60 s, these sends always fail:
  - a large attachment on a slow uplink (25 MB at 2 Mbit/s takes about 100 s);
  - a server that tarpits its greeting and DATA replies.
- The failure comes before the final `.`, so the queue retries forever and the mail never goes.
- The error message also blames the connection.

**Fix:** apply the timeout to each `ReadLineAsync` and `WriteAsync`, with a fresh `CancelAfter` per I/O call or the socket's `ReceiveTimeout`/`SendTimeout`. Keep the caller's token only for cancellation. Report a timeout as a timeout. Correct the `parity.md` row (see m4).

### M4. A cancelled send leaves the shared SMTP connection mid-transaction, and the next, unrelated message fails

**Verdict:** CONFIRMED.

**Where:** `src/LaraNet.Mail/Transport/SmtpTransport.cs:132`. When the caller's token is cancelled, the `catch` filter skips `Close()`, so `_stream` and `_reader` stay open in whatever SMTP state they reached.

**Reproduction:** `Probe cancel`. The fake server delays its reply to the end of DATA, and the token is cancelled after 500 ms.

1. Message 1 throws `OperationCanceledException`. The server then accepts it (`250 queued #1`).
2. Message 2 goes out on the same transport to a recipient the server rejects. The client sends `NOOP`, `MAIL`, `RCPT` and `DATA`, but every reply is read one command late:
   - `NOOP` reads the stale `250 queued #1`;
   - `MAIL` reads NOOP's `250`;
   - `RCPT` reads MAIL's `250`;
   - `DATA` reads RCPT's `550` and throws `Expected response code "354" but got code "550"`.

**What this means:**
- If the cancellation lands while the body is being written, the next command goes into the half-written DATA. The next send then hangs for the full timeout.
- `SmtpTransport` is one per mailer and a singleton, so one aborted request that passed `RequestAborted` breaks mail for another request.
- Message 2 fails, and a send made inside a request has no retry.

**Expected:** Symfony's `SmtpTransport` cannot be cancelled mid-command. On any `TransportExceptionInterface` it calls `$this->stream->terminate()` and starts a new connection.

**Fix:** call `Close()` in a `finally` (or in the cancellation path too) whenever `DeliverAsync` or `EnsureConnectedAsync` did not finish. A cancelled transaction must never leave the connection open for reuse.

### M5. A notification id set in advance is shared by every notifiable, and `ON CONFLICT (id) DO NOTHING` then silently drops their database rows

**Verdict:** CONFIRMED (on `laranet-pg`, in a throwaway table that was dropped afterwards).

**Where:**
- `src/LaraNet.Mail/Notifications/NotificationSender.cs:161,178` (send now) and `217,221` (queued), where `Id ??= id` keeps the caller's id for every notifiable.
- `src/LaraNet.Mail/Notifications/DatabaseNotifications.cs:98`, `ON CONFLICT (id) DO NOTHING`.

**Reproduction:** `PG=… Probe dbid`. Run `SendNowAsync([user1, user2], new Ping { Id = <guid> })` on the database channel. It prints `user 1 rows: 1, user 2 rows: 0`, and nothing fails or is logged.

**Actual vs expected:**
- Laravel also keeps an id that is already set, in `NotificationSender::sendToNotifiable` (`if (! $notification->id) …`). The second insert then fails loudly with a duplicate primary key.
- LaraNet turns that into silent data loss.
- The decision record recommends setting `Id` in advance as an idempotency key, which is the pattern that triggers this. The PoC is safe only because it notifies one author.
- The `parity.md` `$id` row says "Same".

**Fix:**
- Either derive the id per notifiable from the given key (for example a UUIDv5 of the key and the notifiable's type and key), or throw when an id set in advance is used with more than one notifiable.
- Make `ON CONFLICT` conditional on the same notifiable, for example `ON CONFLICT (id) DO UPDATE SET id = EXCLUDED.id WHERE notifications.notifiable_id = EXCLUDED.notifiable_id …`, or check the result row count and throw on a mismatch. A duplicate row for another notifiable then still fails.

### M6. A queued on-demand notification with Laravel's `[email => name]` mail route fails on every attempt

**Verdict:** CONFIRMED.

**Where:** `src/LaraNet.Mail/Notifications/SendQueuedNotifications.cs:193-225` (`WriteRoute`). Its `default:` writes `Convert.ToString(route)`. Sending now accepts this route, through `NotificationSender.cs` `MailRecipients`, which handles `IEnumerable<KeyValuePair<string,string?>>`.

**Reproduction:** `Probe routes`, on the sync queue, which round-trips the payload:

```
string: queued+sent to ana@example.com
Address: queued+sent to Ana <ana@example.com>
dictionary email=>name: FAILED ArgumentException: Email "System.Collections.Generic.Dictionary`2[System.String,System.String]" does not comply with addr-spec of RFC 2822.
dictionary email=>name: now -> Ana <ana@example.com>
```

On a real queue, the dispatch succeeds, and the error appears only on the worker, on every retry. The mail is never delivered.

**Actual vs expected:**
- The Laravel docs show `Notification::route('mail', ['barrett@example.com' => 'Barrett Blair'])`. It works both queued and sent now, because the route is serialized as a PHP array.
- Any other route object used by a custom channel is also turned into its type name.

**Fix:**
- Write `IEnumerable<KeyValuePair<string,string?>>` as an array of `{address, name}`.
- For any other type, throw at dispatch time (an LN-style error or `InvalidOperationException`) instead of writing `ToString()`.
- Add a queued test for every route shape that `MailRecipients` accepts.

### M7. On-demand broadcast notifications ignore the `broadcast` route and go to `private-LaraNet.Notifications.AnonymousNotifiable.`

**Verdict:** CONFIRMED.

**Where:** `src/LaraNet.Mail/Notifications/Channels.cs:98-109` (`NotificationBroadcastCreated.BroadcastOn` and `ChannelName`).

**Reproduction:** `Probe broadcast`. Broadcasting through `new AnonymousNotifiable().Route("broadcast", "orders.42")` prints `anonymous broadcast channels: private-LaraNet.Notifications.AnonymousNotifiable.`, with an empty key at the end.

**Actual vs expected:** Laravel 12's `BroadcastNotificationCreated::broadcastOn()` starts with this:

```php
if ($this->notifiable instanceof AnonymousNotifiable && $this->notifiable->routeNotificationFor('broadcast')) {
    $channels = Arr::wrap($this->notifiable->routeNotificationFor('broadcast'));
} ...
if (! empty($channels)) { return $channels; }
```

So the event goes to `orders.42`, returned as is. In LaraNet no client ever receives it.

**Fix:** for an `AnonymousNotifiable` with a `broadcast` route, use the route:
- a string as the channel name, as Laravel returns it;
- a `Channel` or a list as given.

Add the case to `BroadcastNotificationsM18Tests`.

## Minor

### m1. A queued mailable loses content set fluently outside `Build()`/`Content()`

**Verdict:** CONFIRMED.

**Where:** `src/LaraNet.Mail/SendQueuedMailable.cs:76` (`WriteState`). It writes the addresses, subject, locale, theme, priority, tags, metadata and attachments. It does not write `_html`, `_view`, `_textView` or `_markdown`.

**Reproduction:** `Probe fluent`:

- `SendNowAsync(new Generic().Html("<p>now</p>"))` sends.
- The same mailable with `IShouldQueue` through `SendAsync` fails on the worker with `Invalid view: the mailable Generic has no content`.

**Expected:** Laravel serializes `$html`, `$view`, `$textView` and `$markdown` with the mailable (`Mail::to($u)->queue((new Generic)->html('…'))` works).

**Fix:**
- Write the HTML string. Views are template instances, so either write them through the generator, or throw at queue time with a clear message.
- Do not let the dispatch succeed when the payload cannot rebuild the mail.

### m2. `Address` accepts control characters and malformed addresses

**Verdict:** CONFIRMED.

**Where:** `src/LaraNet.Mail/Address.cs:12`, which rejects only CR, LF, `<`, `>`, `,` and space.

**Reproduction:** `Probe mime` accepts `new Address("a\t\0@b.c")`, and the NUL and the tab then go into `RCPT TO:<…>`. A non-ASCII domain such as `a@exämple.com` is sent as raw UTF-8, which needs SMTPUTF8, instead of being IDN-encoded.

**Expected:** Symfony's `Address` validates with egulias `RFCValidation` and IDN-encodes the domain. Invalid addresses throw `RfcComplianceException`.

**Fix:**
- Reject C0 and C1 controls, DEL and unquoted specials.
- Punycode the domain, using `IdnMapping`.

### m3. No equivalent of `Markdown::withSecuredEncoding()`, so user data can inject Markdown links

**Verdict:** CONFIRMED. The default is the same as Laravel's.

**Where:** `src/LaraNet.Mail/Mailer.cs:441` (`RenderMarkdownHtml`).

**Reproduction:** in `edge/my-cases.json`, the case `hostile-data` uses the name `Ana <b>&amp;</b> [click](https://evil.example)`.

- Laravel and LaraNet produce byte-identical output: `<a href="https://evil.example" …>click</a>` inside the mail.
- The HTML is escaped correctly, and so is `<script>`.

**Expected:**
- Laravel 12 offers the opt-in `Markdown::withSecuredEncoding()`, which escapes `\`, `[` and `]` in every `{{ }}` echo (`Illuminate/Mail/Markdown.php:87-96`).
- LaraNet has no switch for it, and `parity.md` does not mention it.

**Fix:** add `MarkdownOptions.SecuredEncoding`. Apply it in the Blade echo of mail views, or as an escape step on slot capture. Recommend it in the PoC, where `PostPublished` puts the author's name and the post title into Markdown.

### m4. "Same" rows in `parity.md` that the code contradicts, and rows that are missing

**Verdict:** CONFIRMED.

**Rows marked "Same" that are not:**
- **`smtp … timeout`**: see M3.
- **"`NOOP` after 100 messages"**:
  - The code sends `NOOP` after 100 *seconds* idle (`SmtpTransport.cs:173`), as Symfony's `ping_threshold` does.
  - Symfony's `restart_threshold`, which reconnects after 100 messages, is not implemented.
  - The decision record repeats the wrong claim.
- **`Headers(messageId, …)` and `Attachment::withMime`**: no validation, see M1.
- **`$id`**: see M5.
- **`Notification::route`** and the notifiable `route()`/`notify`: queued routes, see M6.
- **`broadcastOn()`**: anonymous notifiables, see M7.

**Missing rows:**
- The notification's own `broadcastWith()` and `broadcastAs()`, which Laravel's `BroadcastNotificationCreated` honours. LaraNet always uses the default name and payload.
- `initialDatabaseReadAtValue()`.
- `Markdown::withSecuredEncoding()`.

**Fix:** correct the rows, and add the missing ones as "Left out" or implement them.

## Nits

### N1. Two Markdown cases differ from league/commonmark

**Verdict:** CONFIRMED.

**Reproduction:** `Probe edge ../edge/edge.json ../edge/php.json` reports 27 of 29 the same. The two that differ:
- **`table-edge`:** in `` | `|` | \| | ``, league splits on the pipe inside the code span (`` <td>`</td><td>`</td> ``). LaraNet keeps `<code>|</code>`.
- **`images-unsafe`:** `![z <b>](a.png)` gives `alt="z &lt;b&gt;"` in Laravel and `alt="z "` in LaraNet.

Neither is a security issue. Either add them to the corpus, or record them under "Differences that remain".

### N2. Long ASCII header words are not folded

**Verdict:** CONFIRMED for LaraNet; PLAUSIBLE that Symfony behaves the same.

A 1,200-character subject with no spaces gives a 1,209-octet line. RFC 5322 §2.1.1 allows at most 998. Encode such words as RFC 2047 encoded words, or split them.

### N3. `MimeMessage.Headers` is a public `List`

**Verdict:** CONFIRMED.

**Where:** `src/LaraNet.Mail/Mime/MimeMessage.cs:60`.

`m.Headers.Add(new("X-A: v\r\nBcc", "e@x"))`, for example from a `WithMessage` callback, bypasses the name validation in `SetHeader`/`AddHeader` and writes a `Bcc:` line. Expose it as `IReadOnlyList`.

### N4. AUTH order and fallback differ from Symfony

**Verdict:** PLAUSIBLE.

**Where:** `src/LaraNet.Mail/Transport/SmtpTransport.cs:255`.

LaraNet picks PLAIN first and throws on the first `535`. Symfony tries CRAM-MD5, then LOGIN, then PLAIN, then XOAUTH2, sending `RSET` and moving to the next mechanism after each failure.

### N5. The PoC cannot require TLS

The PoC's `AppNotifications` exposes `MAIL_SCHEME` but not `RequireTls` (and has no `MAIL_URL`). With the default `AutoTls`, an attacker on the network path who strips `STARTTLS` from the EHLO gets the AUTH credentials in plaintext.

This is the same default as Symfony and Laravel, but production should set `RequireTls` or `smtps`. Expose `MAIL_REQUIRE_TLS`, or honour `MAIL_URL`'s `require_tls`, which `SmtpOptions.Resolve` already parses.

### N6. Merge risk and the `InternalsVisibleTo` guard

- **Merge risk:** `main` is now at `57fd599` (docs only: the M20 plan). It changes `ROADMAP.md` and `docs/parity/overview.md`, which M18 also edits, so expect a conflict on the rebase.
- **`InternalsVisibleTo`:**
  - The `InternalsVisibleTo LaraNet.Mail` change adds no runtime path: `LaraNet.Mail` never references `TestingHooks`, as a grep of the sources shows.
  - `TheSkipSeam_IsNotPublic` only checks the attribute list, so it would not catch a later use.
  - Add an assertion that `LaraNet.Mail`'s referenced members do not include `LaraNet.Core.Http.TestingHooks`, by scanning the assembly's member references with `System.Reflection.Metadata`.
  - The assemblies are not strong-named, so any assembly called `LaraNet.Mail` gets Core's internals. That was already true of `LaraNet.Testing`.

## Delivery and crash semantics: checked

- **Kill tests:** `MailCrashM18Tests` passes in both the M18 run and the full run.
  - **Killed mid-send:** the proxy holds the body after `354`, so the server never sees the final `.`. RFC 5321 §4.1.1.4 requires the server to discard an unterminated transaction, so exactly once is correct, and it is not a timing artifact.
  - **Killed after the server's `250`:** the mail arrives twice. That matches Laravel, which deletes the job after `handle()` returns.
- **A cancelled send:** my probe shows the same at-least-once edge. The caller sees `OperationCanceledException`, yet the server accepted the message. M4 is the connection damage this leaves behind.
- **Killed during failover:**
  - A failover only happens after the transport threw. A message the primary accepted but whose `250` was not read (a timeout) goes out again on the next transport. That is the same as Symfony's `FailoverTransport`, so at least once holds.
  - The PoC's `failover = [smtp, log]` (Laravel's default) turns an SMTP outage into a log entry, and the job succeeds. That is parity, but production should not use `log` as the fallback.
- **Database notifications on retry:**
  - The PoC's notification id is the outbox `EventId` (a `Guid`), and there is one notifiable. A retry inserts the row once, as `PublishingNotificationM18Tests` checks.
  - It still re-sends the mail, because mail is the first channel in `Via`. That is at least once, as documented.
  - M5 covers the case with several notifiables.
- **Queued fan-out:**
  - `NotificationSender.QueueAsync` dispatches one `SendQueuedNotifications` per notifiable and channel. The worker passes `channels: [channel]`.
  - A failing database channel therefore does not re-send the mail. This matches Laravel 12's `queueNotification` loop.

## Checked and found sound

- **Header encoding:**
  - A subject with CR or LF becomes an encoded word (`=?utf-8?Q?a=0D=0ABcc=3A_e=40x?=`), and no header line is injected.
  - A display name or an email with CR or LF throws.
  - `AddHeader`/`SetHeader` reject CR or LF in a value and control characters or `:` in a name.
  - Tags, metadata and `References` go through those checks.
  - A file name with CR or LF goes down the RFC 2231 path, which gives no injection (see M2 for its form).
  - `../../etc/passwd` as a file name is only a quoted header value. Laravel's `Attachment::fromPath` likewise uses `basename` by default (`Path.GetFileName` here).
- **Quoted-printable bodies:**
  - Every line is at most 76 characters, bare CR and LF are normalized, and there is no bare LF in the output.
  - A lone `.` and `..` at the start of a line are dot-stuffed (`Probe mime`, and `MailpitM18Tests`).
  - Base64 lines never start with `.`.
- **MIME structure:**
  - `mixed`, then `related`, then `alternative`, each only when needed.
  - Boundaries are random, Bcc is never written, and the envelope dedupes recipients.
  - The `Date` format is RFC 5322, and the `Message-ID` is a random value at the sender's domain.
  - Mailpit parsed every message the tests sent.
- **SMTP client:**
  - Multi-line replies, the EHLO capabilities, the HELO fallback, and `AUTH PLAIN`/`LOGIN` with the credentials hidden in `Debug`.
  - A server that closes mid-transaction gives `TransportException`, and the connection is closed.
  - After `STARTTLS` a new `StreamReader` is created, so plaintext injected after `220` is discarded (the CVE-2011-0411 class).
  - The certificate is validated by default, and `TargetHost` is the configured host.
  - Implicit TLS is used for `smtps` or port 465.
  - It does not pipeline, which is safe.
- **XSS:**
  - The Blade escaping in the mail components and in `notifications::email` matches Laravel, and `<script>` in user data is escaped (`hostile-data`).
  - Unsafe Markdown link schemes are dropped as league drops them.
  - `javascript:` in a button `url` passes through, as it does in Laravel.
  - The browser preview exists only when an app maps `MailPreview.Response` to a route itself. Nothing is registered by default, as in Laravel.
- **Inbox API (`NotificationInbox`):**
  - `Index` is scoped to the signed-in author's type and key.
  - `MarkAsRead` loads the row and returns 404 unless its `notifiable_type` and `notifiable_id` are the caller's.
  - Both routes are inside the `authored` group, behind author authentication.
  - Ids that are not UUIDs give 404 or no rows. The SQL takes parameters, and the table name is checked as an identifier.
- **Queued payloads:**
  - Mailables and notifications are read through M16's `QueueJson.ReadDescribedValueAsync`, which uses the generator's registry.
  - Notifiables are resolved only through `NotifiableTypes`, which the generator fills.
  - No type name from the payload is ever loaded by reflection.
- **Rendering parity:**
  - The corpus gives 102 of 102.
  - My own Blade template (`edge/views/mail/edge.blade.*`) goes beyond it: a panel containing a table, two buttons, an ordered list, a subcopy link, `pt` lines and a `€` price. All 5 cases (pt, en, hostile data, odd URLs with spaces, quotes, `<>`, `ç` and `javascript:`, and no items) are byte-identical to Laravel 12.77 in both HTML and text.
  - The inliner cases also match: specificity, `!important` (including two important rules), `@media` in the theme and in `<style>`, pseudo-classes, attribute selectors, invalid selectors, entities and UTF-8, nested tables, unclosed tags, a `base64` URL in a declaration, comments, and uppercase tags.
  - Of 29 extra Markdown and inliner cases, 27 match; the two that differ are in N1.
  - The inliner logic (`calculatePropertiesToBeApplied`, the specificity regexes, the stable sort and the inline merge) is a faithful port of `tijsverkoyen/css-to-inline-styles` 2.x.
- **Notifications:**
  - `Via` and `ShouldSend` are checked on the worker.
  - The locale order is the notification's, then the sender's, then the notifiable's.
  - The database channel is skipped for `AnonymousNotifiable`, and `Route("database")` throws, as in Laravel.
  - The database row's `type` has backslashes, and `data` matches PHP's `json_encode` (including `\/`, `\uXXXX` and `[]`).
  - Read and unread state: `MarkAsRead` sets `read_at` only when it is null.
  - The broadcast event name and the payload's `id` and `type` match Laravel, for notifiables that are not anonymous.
- **AOT:**
  - `dotnet publish tests/LaraNet.Mail.AotProof -c Release -r linux-x64 -p:TrimmerSingleWarn=false` (under `nix shell nixpkgs#clang nixpkgs#lld nixpkgs#zlib`) gives no warnings and exits 0.
  - The binary prints `OK: Markdown mailable, queued mailable and mail notification through the array mailer`.

## Flaky tests

- **`ReviewFindingsM13Tests.F9_RememberAsyncHits_DoNotAllocate` in Debug: not caused by M18.**
  - It fails the same way on the `main` checkout (`57fd599`, docs only beyond `ce521e0`), at 328.0 bytes per hit.
  - Debug builds compile async state machines as classes, so a zero-allocation assertion cannot hold there. M18 does not touch the cache code.
  - Fix: skip the test outside Release, or make it conditional on `Debugger`/optimization.
- **`DatabaseQueueM16Tests.A_reservation_past_retry_after_is_taken_again…`: not caused by M18's code (PLAUSIBLE that M18's load makes it more likely).**
  - The whole class passed 8 times out of 8 on the M18 Release build, and the test passed in the full run.
  - M18 changes neither `DatabaseQueue` nor `Worker`.
  - The test relies on a 1 s reservation and a fixed `Task.Delay(2100)`, so it is sensitive to load.
  - M18 adds tests that start processes and run in parallel (`MailCrashM18Tests` starts 2 or 3 `dotnet` processes each), which plausibly makes that flake more likely, but does not cause it.
  - Fix: give the test a margin larger than one tick of the reservation clock, or wait until the job's reservation has expired.

## Verification 1

Checked on 2026-12-15 against the uncommitted diff, rebased onto `f77290f`. I reran every round-1 probe, fuzzed every header API, reverted fixes in a scratch copy, ran scripted SMTP servers that drip and drop replies, parsed DSNs, ran the full suite and published the ten AOT proofs. All probes were written outside the repository. This section is the only edit.

**Verdict: PASS.** All 17 findings and both flaky tests are fixed. Nothing new is critical or major. There are 2 new minors (V1, V2) and 7 new nits (V3–V9). None of them blocks M18.

### Findings

| Finding | Verdict | Evidence |
|---|---|---|
| M1 | Fixed | The round-1 `smuggle` and `mime` probes now throw `ArgumentException` on their first case. A fuzzer sent 27 payloads to every header API: subject, from/to/cc/bcc/reply-to addresses and names, attachment names and MIME types, `MimePart`, Message-ID, References, Content-ID, custom header names and values, and a mail notification. The payloads included CR, LF, CRLF, NUL, U+0085, U+2028, U+2029, VT, FF, `\r\n.\r\n`, `\n.\r\n`, `\r\n.\n`, `\n.\n` and `\r.\r`. Of 1,053 cases, 458 were accepted and 595 refused. No case injected a header, and none put a bare CR or LF on the wire. `DataBody` was also fed bodies with bare CR, bare LF, `<CR><LF>.<LF>`, `<LF>.<CR><LF>`, dots at the 8 KB chunk boundary, and 100 KB lines. No body ended DATA early, and every line that starts with a dot is stuffed. The end-to-end path through the mailable had 0 violations (16 accepted, 11 refused). See V4 for one test that does not guard the fix. |
| M2 | Fixed | Mailpit receives `relatório ç.pdf` and a 200-character name whole. |
| M3 | Fixed | The `timeout` probe (one reply every 700 ms, 2 s timeout) succeeded in 3,547 ms. A drip within one reply line times out after 1,052 ms with `TransportException("Connection to … timed out.")`. See V5 for multi-line replies. |
| M4 | Fixed | The `cancel` probe: the next send opens a new connection (EHLO) and gets its own 550. Two more cases also leave the next send on a fresh EHLO: a server that sends `25` and then closes (reported as "Unexpected SMTP reply"), and a server that drops in the middle of a multi-line RCPT reply ("Connection lost"). A send cancelled while writing 30 MB of DATA to a server that stops reading raises `OperationCanceledException` after 1.5 s, and the next send also reconnects. |
| M5 | Fixed | The `dbid` probe stores one row each for user 1 and user 2. UUIDv5 ids cannot collide in practice: they are SHA-1 over distinct names (type, `\0`, key, or `#index`), with the preset id as the namespace. The conditional upsert cannot overwrite another notifiable's row: 0 rows affected makes it throw. A retry leaves `read_at` and `data` unchanged. In Laravel a retry hits a duplicate-key error. LaraNet's retry is idempotent instead, which is still at-least-once and strictly safer. See V2 and V8. |
| M6 | Fixed | `routes`: an `[email => name]` route works both queued and sent now. `WriteRoute`/`ReadRoute` round-trip strings, `Address`, maps, `Channel` and lists of each. An unsupported route throws at dispatch, not on every attempt. |
| M7 | Fixed | `broadcast`: the message goes to `orders.42`. `BroadcastOn` matches Laravel's `BroadcastNotificationCreated::broadcastOn`. The anonymous route wins, wrapped as `Arr::wrap` does (channel, name, or a list of either). Otherwise the order is the notification's own `broadcastOn`, then `receivesBroadcastNotificationsOn`, then the default private channel. |
| m1 | Fixed | `fluent`: a queued mailable built with `Html()` arrives. `View`/`Markdown`/`Text` set outside `Build()` make dispatch throw. |
| m2 | Fixed | `Address` refuses CR/LF and malformed addr-specs, and punycodes IDN domains. See V9 for quoted local parts. |
| m3 | Fixed | `SecuredEncoding` is set and restored around a synchronous render. The `[ThreadStatic]` flag is read once when the writer is created, so no async hop can leak it. The app turns it on. The tests cover `\`, `[` and `]`. |
| m4 | Fixed | The rows are corrected and the missing ones added. One claim is too broad: `parity.md` line 271 says long header words become encoded words, which is only true for unstructured headers (see V1). |
| N1 | Fixed | 104 of 104 rendering cases match, including the two new ones. |
| N2 | Partly fixed | Fixed for unstructured headers (Subject, custom headers). Address headers and ids are not folded (V1). |
| N3 | Fixed | `Headers` is read-only. The round-1 probe no longer compiles without a cast, and the cast fails at run time. |
| N4 | Fixed | A scripted server sees the order CRAM-MD5, LOGIN, PLAIN, XOAUTH2, `RSET` after each refusal, and PLAIN as `user\0user\0pass`. |
| N5 | Fixed | `MAIL_REQUIRE_TLS=true` against a plaintext server that offers AUTH throws "TLS required…" straight after EHLO, and AUTH is never sent, also with `auto_tls=false`. In the DSN probe, percent-encoded passwords parse correctly. Malformed DSNs raise `UriFormatException` without the secret. `ToString()`, send errors and the debug output show host and port only, never the password. |
| N6 | Fixed | Rebased onto `f77290f`. `main` has since moved to `1d623c1`, which is docs only. The guard test exists. |
| Flaky F9 | Fixed | `[ReleaseOnlyFact]`. |
| Flaky reservation | Fixed | Polls until the reservation has expired. |

### Reverting fixes (scratch copy)

In a scratch copy, I reverted five fixes:

- `DataBody` normalization;
- `MimeRules.ContentType` and `Identifier`;
- `Close()` on cancellation;
- the `count == 1` branch of `NotificationIds` (every notifiable keeps the preset id);
- the upsert, back to `ON CONFLICT DO NOTHING` without the throw.

Then I ran `ReviewM18` and Mailpit: 20 of 61 tests failed. Each reverted fix is guarded:

- **M1:** the `WithMime`, `MimePart`, header-id and `DataBody_*` tests;
- **M4:** the cancelled-send test;
- **M5:** all 4 tests.

The exception is V4.

### Reruns

- **Full suite** (Release, `taskset -c 0-7,10-31`): 3,527 total, 3,526 passed, 1 failed, 0 skipped, and nothing aborted. The failure is `ValidationM15Tests.RegexRule_ConvertsPatternsAsPhpMatchesThem("/^(?P<y>\\d{4})-(?P=y)$/", "2024-2024", true)`. That class then passed 42 of 42 three times. M18 does not touch Validation, so this is a flake there, not an M18 issue (V7).
- **AOT:** all 10 proofs publish with exit 0 and no IL or AOT warnings: Auth, Broadcasting, Cache, Cache.Redis, Inertia, Mail, Queue, Testing, Validation and Views. Every binary except Redis was run, and each printed its OK line. The Mail proof prints `OK: Markdown mailable, queued mailable and mail notification through the array mailer`.

### New findings

- **V1 (minor). Address headers and ids can still exceed 998 octets.**
  - These are written raw, on one line:
    - a 2,000-character ASCII display name;
    - a 2,000-character email or domain;
    - a 2,000-character MIME type;
    - a 2,000-character Message-ID or Content-ID.
  - A long non-ASCII display name is turned into encoded words, but `Phrase` joins them with spaces and never with CRLF SP. About 600 `é` give a line of about 4,400 octets.
  - Symfony does fold encoded-word display names. No input led to injection, and strict MTAs reject the message rather than misread it.
  - `parity.md` line 271 overstates the N2 fix (m4).
  - Fix: fold the `Phrase` encoded words with CRLF SP, and either refuse addresses and ids over 998 octets or record the difference.
- **V2 (minor). The M5 upsert ignores `type`.**
  - The `WHERE` compares only `notifiable_type` and `notifiable_id`. A preset id reused for a different notification class to the same notifiable is therefore taken as a retry, and the second notification is silently not stored.
  - Laravel raises a duplicate-key error here. This needs a developer to reuse an id across classes, so it is unlikely.
  - Fix: add `AND {Table}.type = EXCLUDED.type` so this case throws.
- **V3 (nit). `local_domain` from the DSN is not checked.**
  - `?local_domain=x%0D%0AMAIL%20FROM:...` reaches EHLO as an extra command. The value comes from configuration, which is trusted.
  - Fix: apply the `MimeRules` domain or literal check.
- **V4 (nit). One M1 test does not guard the DATA fix.**
  - `SmtpReviewM18Tests.M1_a_body_with_a_bare_lf_dot_crlf_cannot_end_the_data_early` puts the payload in the text body. Quoted-printable has already normalized it, so the test passes with `DataBody` reverted. Only `DataBody_*` guards the normalization.
  - Fix: send the payload in a raw or 8-bit part, or drop the claim.
- **V5 (nit). An endless multi-line reply hangs.**
  - With one `250-` line every 500 ms, each line resets the per-read timeout. The send was still waiting after 15 s, and the list of reply lines grows without limit. Symfony behaves the same way.
  - Fix: cap the number of reply lines or the total reply time.
- **V6 (nit). `MAIL_REQUIRE_TLS` only accepts exactly `true` or `1`.** `TRUE` or `yes` silently means false, while Laravel's `env()` casting is case-insensitive.
- **V7 (nit, not M18). Flaky Validation test.** `ValidationM15Tests.RegexRule…(?P=y)` failed once in the full run and passed in 3 reruns of its class.
- **V8 (nit). A notifiable's id depends on who else was in the batch.** Sending to `[A, B]` and later to `[A]` alone with the same preset id gives A two different ids (the v5 id, then the preset id). Retries keep the batch, so this only matters for an application that re-sends deliberately.
- **V9 (nit). Quoted local parts are lenient.** They accept `"`, `\` and `>` unescaped, which can produce a malformed (but not injected) address header or RCPT line. `AddHeader` also accepts names such as `Bcc` or `Content-Type`, as Symfony does.

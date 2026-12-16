# M19 phase 2b review: Mail and Notification fakes, mailable assertions, M18 seams

**Scope.** The uncommitted phase 2b work in `m19-testing`, on `1206e7c` (M18 on top of phase 2a, `ce521e0`).

- `LaraNet.Testing/Fakes/MailFake.cs`, `NotificationFake.cs` and `MailableAssertions.cs`.
- The seams in `LaraNet.Mail`: `FakeSeams.cs`, `Mailer.cs`, `Notifications/NotificationSender.cs` and
  `Notifications/Channels.cs`.
- M18's `Envelope()` recipient fix in `Mailable.cs`.
- The narrowed N6 guard in `MailReviewM18Tests`.

**Reference.** Laravel 12.77.0: illuminate's `MailFake`, `PendingMailFake`, `NotificationFake`, `Mailable` and
`Mailer`, run with PHP 8.5 where it helped.

**Method.**

- I read every new file and every changed line against the Laravel source.
- Seven probes and 46 mutants of my own ran on a copy of the worktree outside the repository. The probes are Q1–Q7;
  the mutants are listed below and do not repeat the implementer's 61.
- I reran the full suite and the ten AOT proofs.
- Nothing in the worktree was edited except this file.

## Summary

| Severity | Count |
|---|---|
| Critical | 0 |
| Major | 0 |
| Minor | 4 |
| Nit | 3 |

The fakes are a close and careful port. The assertions, the failure messages, queued versus sent, `ShouldQueue`,
`AssertSentOnDemand`, the channels, the locale order and the after-commit behaviour match Laravel. Two exceptions are
listed below: `Mail::html` and `Mail::plain`, which the gap list gets wrong, and some API overloads that are missing
without being listed.

The seams are safe:

- Production code cannot reach them.
- They are trimmed out of every production AOT output, including the Mail proof's.
- The narrowed N6 guard still fails on any other use of `TestingHooks`.
- No fake outlives its `TestApplication`, including after an exception.

The `Envelope()` recipient fix does not change real sending.

The main findings are:

1. The parity table says `Mail::html` and `Mail::plain` are dropped as in Laravel, but Laravel's fake sends them through the real mailer.
2. The new refusal of a second `TestApplication`'s fake has a race, so tests that fake at the same moment can still cross-record.
3. 16 of my 46 lenient mutants survive.
4. A few Laravel call forms are missing without being in the gap list.

## Minor

### 1. `Mail::html` and `Mail::plain` are not dropped by Laravel's fake; the parity row says they are

The testing parity table's row "`Mail::raw`, `Mail::html`, `Mail::send($view, ...)`, a notification's mail channel ->
Dropped -> Yes" is wrong for `html` and `plain`.

- Laravel 12's `MailFake` has `raw()` (an empty body) and `send()` (drops a non-mailable). It has no `html()` or
  `plain()`.
- Both calls fall through `MailFake::__call` to the real `MailManager`, whose `__call` hands them to the default
  mailer, and that mailer sends them.
- PHP probe (`MailFake` over a stub manager):
  - `$fake->raw(...)` returns `NULL`.
  - `$fake->html(...)` returns `'real-html'`, and the stub's real mailer records the call `html`.
  - `Mailer::plain` is `send(['text' => $view], ...)` on the real mailer, reached the same way.

LaraNet's `HtmlAsync` and `PlainAsync` (through `SendAsync(Template?, Template?, ...)`) are dropped under the fake.
That is arguably the safer behaviour for a test, but it is a difference, not parity. It is also not in the decision
record's gap list.

**Fix:** split the row. `raw` and `send($view)` are dropped, as in Laravel. `html` and `plain` are "Different: Laravel's
fake sends them through the real default mailer (in tests usually the array mailer); LaraNet drops them". Add a line
to the gap list.

### 2. The refusal of a second `TestApplication`'s fake is racy, so simultaneous fakes still cross-record

`TestApplication.Track` checks the chain below the new fake after the fake's constructor has already read and replaced
the slot (`_previous = manager.Fake; manager.Fake = this;`). Two fakes made at the same moment can both read the same
`_previous` (null, say). Neither then sees the other below it, both are accepted, and the slot holds whichever wrote
last.

**Probe Q1:**

- Setup: one shared application, and two `TestApplication.For(shared)` per round. Each calls `Mail.Fake` behind a
  `Barrier`, for 2,000 rounds.
- Result: in **91 rounds both fakes were live** and neither call threw. The other 1,909 rounds refused one of them.
- Afterwards the real mailer sent (1 message). Nothing leaks once both are disposed.

The guard was added for phase 2a's V4: tests that fake on a shared application in parallel record each other's events.
It catches tests that fake one after the other while the first is still live. It misses the case of tests that start
faking at the same moment, and then V4's cross-recording happens silently.

The race is in the shared `Track`, so it applies to all five fakes: Event, Queue, Bus, Mail and Notification.

**Fix:** make the check and the install atomic. For example, take a per-slot lock (or `Interlocked.CompareExchange` on
the slot) around reading `_previous`, the owner check and the install. Alternatively, after `Track` accepts, re-read the
chain and refuse if another owner's live fake appeared. At least, say in the README that the refusal is best effort.

### 3. 16 of my 46 lenient mutants survive

My mutants target rules the implementer's 61 did not: the address loops, the envelope's other recipients, the locale
and channel order, the key comparison, the callbacks of the inspection methods, and the in-order and attachment
assertions.

- **Run:** each mutant was applied alone, then built and tested with the M19 fake tests and the `LaraNet.Tests.Mail`
  tests (191 tests).
- **Reruns:** Z1, Z28, Z39 and Z45 were first killed while an AOT publish was competing for the CPU, and some M18
  SMTP tests failed then. I reran all four with nothing else running, and each was killed by a relevant test.

| Mutant | Result |
|---|---|
| Z1 `send` of a `ShouldQueue` mailable recorded as sent | Killed |
| Z2 `later` recorded as sent | Killed |
| Z3 `queue` recorded as sent | Killed |
| Z4 `sendNow` recorded as queued | Killed |
| **Z5 `AssertSent<T>(address)` also accepts a Cc address** | **Survived** |
| Z6 `AssertSent<T>(addresses)` checks only the first | Killed |
| **Z7 `AssertNotSent<T>(addresses)` checks only the first** | **Survived** |
| **Z8 `AssertQueued<T>(addresses)` checks only the first** | **Survived** |
| **Z8b `AssertNotQueued<T>(addresses)` checks only the first** | **Survived** |
| Z9 `AssertNotOutgoing` skips the queued list | Killed |
| Z10 `AssertNothingOutgoing` skips the queued list | Killed |
| Z11 `AssertOutgoingCount` counts only sent | Killed |
| Z12 the "Did you mean assertQueued()" suggestion read from the sent list | Killed |
| Z13 the recipient name ignored in `HasRecipient` | Killed |
| Z14 `HasCc` ignores the envelope | Killed |
| **Z15 `HasFrom` ignores the envelope** | **Survived** |
| **Z16 `HasBcc` ignores the envelope** | **Survived** |
| **Z17 `HasReplyTo` ignores the envelope** | **Survived** |
| Z18 the given channels ignored (always `Via`) | Killed |
| **Z19 the fake's `Locale` before the dispatcher's `Locale(...)`** | **Survived** |
| Z20 the notification's own locale ignored | Killed |
| Z21 a notifiable left with no channel still recorded | Killed |
| **Z22 the channels recorded before `ShouldSend` filtered them** | **Survived** |
| **Z23 `AssertNothingSentTo` compares by reference, not class and key** | **Survived** |
| **Z24 `Sent<T>(notifiable, callback)` ignores the callback** | **Survived** |
| Z25–Z28 the list forms of `AssertSentTo`, `AssertNotSentTo`, `AssertNothingSentTo` and `AssertSentTo(list, times)` check only the first | Killed (all four) |
| Z30 the four-argument callback gets a null locale | Killed |
| Z31, Z31b `AssertSentOnDemand` ignores its callback (three-argument and one-argument forms) | Killed |
| Z32 `AssertSentOnDemandTimes` counts every notifiable | Killed |
| Z33 the fake's own locale ignored | Killed |
| **Z34 the in-order assertions do not advance past a match** (`["Total", "Total"]` passes on one "Total") | **Survived** |
| **Z35 `AssertHasAttachedData` ignores the MIME type** | **Survived** |
| Z37 `AssertSeeInText` also searches the HTML | Killed |
| Z38 `AssertDontSeeInHtml` ignores `escape` | Killed |
| Z39 `AssertSeeInOrderInHtml` ignores `escape` | Killed |
| **Z41 `AssertTo` without preparing the mailable** | **Survived** |
| **Z41b `AssertHasCc` without preparing the mailable** | **Survived** |
| Z42 the shared-application refusal disabled | Killed |
| Z44 the N6 guard, with LaraNet.Mail reading `TestingHooks.Active` | Killed (N6 fails) |
| Z45 the N6 guard, with LaraNet.Mail reading `TestingHooks.Supported` | Killed (N6 fails) |
| **Z48 the recorded mailer ignores the mailable's own `Mailer(...)`** (the documented "mailer actually used") | **Survived** |
| Z50 the `SendNowAsync` seam drops the given channels | Killed |

The code is right in each of these cases: I checked Z19 with probe Q7 and the others by reading the code. But the
tests would not notice the regressions.

Z41 and Z41b matter most. An `AssertHasCc` on a recorded mailable whose Cc is set in `Build()` depends on `Prepare`,
and no test covers that path from the fake.

**Fix:** add the missing negative cases. They are:

- an address that is only in Cc, and a second address that was not sent, for the three list forms;
- envelope From, Bcc and ReplyTo;
- `fake.Locale("de")` together with `dispatcher.Locale("fr")`;
- `ShouldSend` refusing one channel of two;
- another instance with the same key;
- a `Sent<T>` callback;
- a repeated in-order value;
- a wrong MIME type on attached data;
- `AssertTo` and `AssertHasCc` on a recorded, unprepared mailable built in `Build()`;
- a mailable naming "second" sent through the default mailer.

### 4. Some Laravel call forms are missing and not in the gap list

Each item below is a Laravel call form that does not compile in LaraNet:

- **`Mail::assertNotOutgoing($mailable, 'a@b.c')` or `[...]`.** Laravel passes the address on to `assertNotSent` and
  `assertNotQueued`, which take addresses. LaraNet's `AssertNotOutgoing<T>` takes only a callback.
- **`assertNotSentTo($n, X::class, fn ($n, $channels, $notifiable[, $locale]) => ...)`.** LaraNet's `AssertNotSentTo`
  has callbacks of one and two arguments only. Laravel spreads all four values into any closure.
- **`assertSentOnDemand(X::class, fn ($n, $channels) => ...)` and the four-argument form.** LaraNet has the one- and
  three-argument forms only.
- **`assertSentTo([$a, $b], X::class, fn ($n, $channels...) => ...)` and the list form of `assertNotSentTo` with more
  than one argument.** LaraNet's list overloads take only a one-argument callback.
- **`sent($notifiable, X::class, fn ($n, $channels) => ...)` and the three-argument form.** LaraNet has the one- and
  four-argument forms only.

Each has a workaround: `Sent<T>` with the four-argument callback, or two calls. Still, the parity table marks these
families "Yes".

**Fix:** add the overloads (they are one-liners over the existing `Wrap`), or list them in the gap list.

## Nits

### 5. `AssertSeeInHtml` on a text-only mailable searches an empty body; Laravel searches the rendered text

Laravel's `renderForAssertions` renders the HTML with `Mailer::render`, which renders `$view ?: $plain`. So a mailable
with only a text view has its text as the "HTML" for the assertions. LaraNet's `RenderBody` returns null HTML, and the
assertion searches "".

Probe Q4: on a text-only mailable, `AssertSeeInText(..., "Zelda")` passes and `AssertSeeInHtml(..., "Zelda")` fails.

**Fix:** document the difference, or fall back to the text body as Laravel does.

### 6. Under `Mail.Fake`, a notification's `ToMail` is never called; Laravel calls it

`MailChannel.SendAsync` returns before building the message when the mail fake is live. Laravel's `MailChannel::send`
first calls `$notification->toMail($notifiable)`. For a mailable it then calls `Mailable::send`, which prepares the
mailable (`build()`, `envelope()`), before the fake drops the view.

Probe Q3: a notification whose `ToMail` throws is sent under `Mail.Fake` with no error and 0 calls to `ToMail`. In
Laravel the same test throws.

The difference hides `ToMail` and `Build` errors in tests that fake mail but send real notifications, which is the
adoption test's second scenario. **Fix:** document it, or build the message (and prepare a mailable) before dropping it.

### 7. Small PHP-isms

- `SeeInOrder` skips null and empty values. PHP's `empty()` also skips `"0"`.
- `NotificationFake` sets the id with `??=`. Laravel's `! $notification->id` also replaces an empty string.

Neither is likely to matter.

## Seam safety and leaks (focus 3): sound

- **Reachability.**
  - `IMailFakeSeam`, `INotificationFakeSeam`, `MailManager.Fake`, `NotificationDispatcher.Fake` and `Mailer.Manager` are
    internal.
  - `LaraNet.Mail` exposes its internals only to `LaraNet.Tests` and `LaraNet.Testing`.
  - Every read of a fake is behind `TestingHooks.On`, tested first and alone: in `Mailer.Faked`, `Mailer.Dropped`,
    `MailChannel` and `NotificationDispatcher.Faked`.
  - A fake can only be installed by `Mail.Fake` or `Notification.Fake`, which call `Seams.SwitchOn`. That refuses when
    the feature switch is off.
- **AOT maps.** I published all ten proofs with map files.
  - The Mail proof's map contains `Mailer.SendAsync` and `Mailer.QueueAsync` but not `Mailer.Faked`.
  - The Testing proof's map contains `Mailer.Faked`.
  - No production map (Mail, Queue, Auth, Views, Inertia, Cache, Cache.Redis, Broadcasting, Validation) has any seam
    symbol: `FakeSeam`, `Mailer.Faked`, `Mailer.get_Dropped`, `MailManager.get_Fake`/`set_Fake`,
    `NotificationDispatcher.Faked`/`get_Fake`/`set_Fake`, `TestingHooks`, `LaraNet_Testing`, or phase 2a's symbols.
  - None of the nine production binaries has a "LaraNet.Testing" string.
- **The narrowed N6 guard** still does its job:
  - Mutants Z44 (Mail reads `TestingHooks.Active`) and Z45 (Mail reads `TestingHooks.Supported`) each fail N6.
  - It inspects member references, so a `const` from `TestingHooks` would be inlined and not seen. That blind spot was
    in the original guard too.
- **Leaks.**
  - Probe Q5: after a test throws with `Mail.Fake` and `Notification.Fake` live on a shared application, the
    `TestApplication`'s disposal restores both, and the real mail and notification send (2 messages).
  - Nested and out-of-order disposal is tested and was killed by the implementer's mutants.
  - The remaining gap is the race in finding 2. It cross-records only while both tests are live.
- **One dispatcher per application.** `AddNotifications` registers one `INotificationDispatcher` singleton. The
  dispatchers that `Locale(...)` returns share the root's fake. `AnonymousNotifiable` keeps the dispatcher that made
  it, so on-demand notifications reach the fake of the right application.

## The M18 `Envelope()` recipient fix (focus 4): no regression

- No production code calls `HasTo`, `HasCc`, `HasBcc`, `HasReplyTo` or `HasFrom`; only `LaraNet.Testing` and the
  tests do. Sending copies the envelope in `Prepare()` and is unchanged.
- **Probe Q2:** I sent the same envelope-addressed mailable twice through the array mailer.
  - Each message has `To: Env <envelope@example.com>` and `Cc: envelope-cc@example.com` once.
  - The mailable's own To and Cc lists each hold the address once, because `Prepare` is cached.
  - The name match works: `HasTo(addr, "Env")` is true and `HasTo(addr, "Other")` is false. `HasCc` ignores case.
- It matches Laravel's `hasRecipient`, which consults `hasEnvelopeRecipient` first. The case-insensitive address
  comparison is M18's, and the gap list records it.
- All M18 tests pass in the full run.

## Parity checked and sound (focus 1)

These match Laravel 12.77, including the exact messages:

- **`MailFake`:**
  - `send` of a `ShouldQueue` mailable is queued; `sendNow` is sent; `queue` and `later` are queued; `PendingMail`
    fills the recipients. Probe Q6 checks all four paths.
  - Matching is by `instanceof`.
  - Every assert, its count and address forms, and its message match, including the suggestion, which is added only to
    the sent assertions (probe Q6).
  - `raw` and `send($view)` are dropped.
  - The documented differences are honest: the stamped mailer, `$mailable->send($mailer)`, and no partial fake.
- **`NotificationFake`:**
  - `send` is `sendNow`.
  - The id is set once; the channels are the given ones or `Via`, filtered by `ShouldSend`; a notifiable with no
    channel is skipped.
  - Keys are the notifiable's class and key and the notification's exact class; on-demand notifiables share the empty
    key.
  - Locale: the notification's, then the dispatcher's, then the fake's, then the preferred one. Probe Q7 shows de, fr,
    es and de for the four cases.
  - The messages match: "times" is never singular in `assertSentToTimes`, `Str::plural` is used in `assertSentTimes`,
    and `assertNothingSent` lists each class once per key.
  - Queued and after-commit notifications are recorded at once.
- **Mailable assertions:**
  - Each prepares the mailable as `renderForAssertions` does.
  - The formats match: `formatAssertionRecipient` and `formatActualRecipients`, with "none".
  - The fallbacks match: the subject falls back to the class name; tags and metadata merge with the envelope's,
    including the duplicate tag.
  - Attachment options are compared exactly, as Laravel's `array_filter(...) ===`.
  - `escape` uses Blade's `e()`. LaraNet writes `&#39;` where PHP writes `&#039;`, but body and needle share the
    encoder.
  - `SeeInOrder` decodes entities on both sides.
  - Rendering uses the mailable's locale and mailer.
- **The gap list** is honest, except for finding 1 (`html` and `plain`) and finding 4 (missing overloads).

## Reruns (focus 5)

- **Full suite on the worktree:**
  - Commands: `taskset -c 0-7,10-31 dotnet build LaraNet.PoC.sln -c Release`, then
    `dotnet test LaraNet.PoC.sln -c Release --no-build`.
  - Build: 0 warnings, 0 errors.
  - Tests: **3580 passed, 0 failed, 0 skipped, total 3580.** No test host aborted. This matches the implementer's
    3580.
- **Native AOT:** all ten proofs publish with no warnings with `-p:IlcGenerateMapFile=true`, and each binary exits 0.
  The proofs are Mail, Testing, Queue, Auth, Views, Inertia, Cache, Cache.Redis, Broadcasting and Validation. See
  "Seam safety" for the maps.
- **The implementer's 61 mutants:** I did not rerun them. Their log is consistent with the tests, and my own 46 cover
  other rules (finding 3).

**Note, not a phase 2b finding:** while an AOT publish ran alongside, some M18 SMTP tests failed transiently, for
example `M1_a_body_with_a_bare_lf_dot_crlf_cannot_end_the_data_early` and `N4_auth_follows_symfony_order_...`. Each
passed when rerun quietly. They look timing-sensitive under CPU load.

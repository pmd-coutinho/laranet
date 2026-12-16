# M17 phase 2 review: findings

Reviewed: the uncommitted M17 phase 2 diff in the `m17-auth` worktree (branch `pmd-coutinho/m17-phase2`, based on
`1206e7c`), as a frozen copy taken at the start of the review. The work was adversarial: the code was read against
vendored Laravel 12.77 (`conformance/m17-laravel/vendor`), and the PoC app was attacked live with its PostgreSQL account
provider, SMTP to Mailpit and a throwaway schema in `laranet_test`. Throwaway probes and an xUnit probe were written
outside the worktree, and the schema was dropped afterwards.

## Summary

| Severity | Count |
|---|---|
| Critical | 0 |
| Major | 0 |
| Minor | 2 |
| Nit | 5 |

No critical or major issue was found. The security-relevant code (the broker, both token repositories, the
verification request, the `verified` middleware, the starter pages) is a faithful port of Laravel 12.77 and Breeze.
Where it differs, it is stricter: reset links always use `APP_URL`, never the request's `Host`, and a token row with a
NULL `created_at` is refused.

Two minor findings:

- **m1.** Two concurrent resets with the same token all succeed.
- **m2.** The docs claim the 200 ms timebox hides whether an address has an account. It does not when a link is
  actually sent.

Laravel has both behaviours.

Reruns:

- Full suite: **3613/3613 passed**, nothing aborted.
- M17 browser suite: **12/12 passed**.
- M11 browser suite: **14+14 passed** (CSR and SSR).
- M12 browser suite: **5+5 passed** (CSR and SSR).
- AOT proofs: all **10 publish with 0 warnings and print `OK`**.
- Laravel recording: reproduces exactly, except the random token.

## Minor

### m1. Two concurrent resets with the same token all succeed; the token is single-use only sequentially — CONFIRMED

**Where:**
- `src/LaraNet.Core/Auth/Passwords.cs:390-399` (`PasswordBroker.ResetAsync`): validate, callback, then
  `Repository.DeleteAsync`.
- `Passwords.cs:191-198` (`DatabaseTokenRepository.ExistsAsync`): a plain `SELECT`, no lock, nothing consumed.
- `Passwords.cs:283-290` (`CacheTokenRepository.ExistsAsync`): the same.

**Reproduction** (live PoC, PostgreSQL, `/reset-password`):
1. Request a link for an account.
2. Send 4 `POST /reset-password` requests at once with the same token, each with a different password.

**Actual:**
- All four answer `302 /login` with "Your password has been reset."
- Each runs the reset callback: the password hash is written 4 times, the remember token is rotated 4 times, and
  `PasswordReset` is dispatched 4 times.
- The last write wins: only `race-pass-3xxxx` signs in afterwards. Sequentially, a reused token is refused
  (`passwords.token`).

**Expected:** a reset token is spent by the first reset that uses it.

**Laravel:** `PasswordBroker::reset` has the same check-then-act window:

> `$user = $this->validateReset($credentials); … $callback($user, $password); $this->tokens->delete($user);`

So this is parity, not a regression. The impact is small: whoever holds the token can already reset the password once.
But the single-use property, and listeners on `PasswordReset` (mail "your password was changed", audit), see N resets.

**Fix:** consume the token atomically before the callback:
- Database repository: `DELETE FROM password_reset_tokens WHERE email = @email RETURNING token, created_at`. Check
  expiry and the hash on the returned row, so only one request gets it. Alternatively, `SELECT … FOR UPDATE` in a
  transaction around the callback.
- Cache repository: an M13 lock on the cache key around validate, callback and delete.

Either way it is a documented deviation that only removes the race. Add a concurrent test to
`TokenRepositoryM17Tests`.

### m2. "The response time does not tell a missing user from a throttled or sent one" is not true when a link is sent — CONFIRMED

**Where:**
- `docs/auth/parity.md:175`: "So the response time does not tell a missing user from a throttled or sent one".
- `docs/auth/parity.md:227-231`: "a missing user, a throttled one and a sent link take the same time … An application
  that must not reveal accounts maps `passwords.user` and `passwords.throttled` to the `passwords.sent` message".

**Reproduction:** the live PoC, bcrypt 12, SMTP to Mailpit. Each of 16 registered addresses and 16 unknown ones got
one `POST /forgot-password`, interleaved.

| Answer | Median | Min | Max |
|---|---|---|---|
| Sent (known address) | 223.0 ms | 211.1 ms | 259.3 ms |
| Unknown address | 208.0 ms | 205.9 ms | 211.5 ms |
| Throttled | 211.6 ms | | |

The two distributions barely overlap: a threshold at about 211 ms separates them. The sent path does `Hash::make` of
the token (bcrypt 12, about 180 ms here) and the synchronous SMTP send inside the timebox, and together they outlast
200 ms. On a slower host or a slower mail server the gap grows (see phase 1's m4).

**Expected:** the docs should not promise more than the timebox gives. The recommended mitigation (map the statuses
to `passwords.sent`) still leaks through timing.

**Laravel:** identical. `ResetPassword` is not queued by default, and Laravel's `Timebox` only pads, so it leaks the
same way. This is a documentation overclaim, not a code regression.

**Fix:**
- Reword `parity.md:175` and `:227-231`: the timebox equalises a missing user and a throttled one, but a sent link can
  take longer (token hash plus mail).
- For applications that hide accounts, add: queue the notification (M16 queue, `ShouldQueue` on a `ResetPassword`
  subclass), or raise `AuthOptions.TimeboxDuration` above the token-hash plus mail cost.
- Optionally hash the token with a cheaper hasher. Laravel uses the app hasher, so keep it for parity.

## Nit

### n1. Concurrent forgot-password requests for one address return 500 (duplicate key) — CONFIRMED

**Where:** `Passwords.cs:177-189` (`DatabaseTokenRepository.CreateAsync`): `DELETE`, then `INSERT`, not atomic.

**Reproduction:** 10 concurrent `POST /forgot-password` for one address whose throttle has passed.

**Actual:**
- 9 answer **500**, from `Npgsql.PostgresException 23505: duplicate key value violates unique constraint
  "password_reset_tokens_pkey"`.
- 1 answer 302 and one mail is sent. The throttle holds and no extra mail is sent.

**Laravel:** the same (`DatabaseTokenRepository::create` is `deleteExisting` then `insert`, giving a
`QueryException`). Parity.

**Fix:** `INSERT … ON CONFLICT (email) DO UPDATE SET token = EXCLUDED.token, created_at = EXCLUDED.created_at`. Or
catch the unique violation and answer `passwords.throttled`, which is what the losing request should see.

### n2. Laravel's `ForgotPasswordWithoutDefaultRoutesTest` is not ported, and the missing-route message differs — CONFIRMED

**Where:**
- `tests/LaraNet.Tests/Auth/EmailVerificationM17Tests.cs`, which ports `ForgotPasswordTest` only.
- `parity.md`'s test table does not mention the other file.

**Reproduction:** an xUnit probe (run outside the worktree). The app has no route named `password.reset`, and
`PasswordBrokerManager.SendResetLinkAsync` is called for an existing user.

**Actual:** `InvalidOperationException: No route is named 'password.reset'. Name it with .Name("password.reset") where
it is mapped.` The token is stored and no mail is sent.

**Laravel:** `testItCannotSendForgotPasswordEmail` expects
`RouteNotFoundException` with "Route [password.reset] not defined.". The behaviour is the same, an exception after the
token is stored; only the message differs.

**Fix:** port the file's three tests (`testItCannotSendForgotPasswordEmail`, `…ViaCreateUrlUsing`, `…ViaToMailUsing`),
asserting LaraNet's message, and list the message difference in `parity.md`.

### n3. `AuthorAccount` is a `record`, so its synthesized `ToString()` prints the password hash and the remember token — CONFIRMED (code)

**Where:** `src/PoC.App/App/Models/AuthorAccount.cs:122-132`. `AuthenticatedAuthor` became an unsealed `record`
(`src/PoC.Data/AuthorAuth.cs`) so that `AuthorAccount` can derive from it. A derived record's `PrintMembers` prints
every public property, including `PasswordHash` and `RememberToken`.

**Actual:** nothing logs or serialises it today. Pages, Inertia props and JSON for a signed-in account contain no
`$2y$`, `PasswordHash` or `remember_token` (checked on `/`, `/posts`, `/dashboard`, `/verify-email` and the `/inertia`
equivalents, HTML and `X-Inertia` JSON), and the app log has none. But any `logger.LogInformation("{User}", user)`, any
exception message that interpolates the user, or any `object`-typed serialisation would leak both. The class comment
says the pages "never see the password hash or the remember token". That holds only by construction of today's
callers.

**Fix:** override `PrintMembers` (or `ToString`) in `AuthorAccount` to leave out the two columns, or make the account
type a class. Mark both properties `[JsonIgnore]` as a second guard.

### n4. A token row with a NULL `created_at` is treated differently from Laravel (stricter), without a note — CONFIRMED (code)

**Where:** `Passwords.cs:196` (`ExistsAsync`: NULL means expired) and `:204` (`RecentlyCreatedTokenAsync`: NULL means not
throttled).

**Laravel:** `tokenExpired($createdAt)` is `Carbon::parse($createdAt)->addSeconds($this->expires)->isPast()`, and
`Carbon::parse(null)` is now. So a NULL row never expires and is always "recently created" (throttled).

LaraNet refuses the token and lets a new one be made. That is the safer choice: only a hand-written or foreign row can
be NULL, since both repositories always write it. But `parity.md` says "A row Laravel wrote is accepted" without this
exception.

**Fix:** one sentence in the `DatabaseTokenRepository` row of `parity.md`.

### n5. `GuardCurrentPasswordVerifier.Check` blocks on an async user lookup — PLAUSIBLE

**Where:** `src/LaraNet.Core/Auth/EmailVerification.cs:215-216`:
`pending.AsTask().GetAwaiter().GetResult()` when the guard has not resolved its user yet.

The `auth` middleware resolves the user first, so on the PoC's routes the fast path (`IsCompletedSuccessfully`) is
taken. A `current_password` rule on a route without `auth` would block a thread-pool thread on a database query for each
validation. There is no deadlock under Kestrel, but there is thread-pool pressure under load. The parity table
documents the synchronous load.

**Fix:** keep it, but say "on a route without `auth` this blocks a thread" in the doc comment. Alternatively resolve the
user in `AuthManager` before validation runs, since M15's async validation could await it.

## Checked and found sound

### Password reset

- **Token entropy and storage:**
  - The token is `hash_hmac('sha256', Str::random(40), key)`, and `Str.Random` uses `RandomNumberGenerator.GetString`.
    That gives 62⁴⁰ (about 238 bits) of input and 64 hexadecimal digits out.
  - The key is `APP_KEY`, base64-decoded, as in Laravel's `PasswordBrokerManager::createTokenRepository`. The
    conformance test reproduces Laravel's HMAC from a fixed random string.
  - Only `IHasher.Make(token)` (bcrypt, the app's cost) is stored, and it is compared with `IHasher.Check` (fixed-time
    bcrypt compare, with phase 1's cost caps).
- **Line-by-line parity** with `DatabaseTokenRepository` and `CacheTokenRepository` (vendored 12.77):
  - one row per email;
  - expiry `created_at + expire` in the past;
  - throttle `created_at + throttle` in the future, never when 0;
  - `deleteExisting` before `create`;
  - the cache key `sha256(email)`, the value `[hash, Y-m-d H:i:s]`, and the TTL `expire`.
- **The broker** follows `sendResetLink` and `reset` statement by statement, including the timebox, `returnEarly` on
  success, the callback's result, and `PasswordResetLinkSent` only without a callback.
- **Single use (sequential) and binding:**
  - A used token is refused (`passwords.token`).
  - A token is bound to its email: one user's token with another's email is refused.
  - An expired token is refused (`An_expired_reset_token_is_refused`).
- **Throttle:**
  - A second request within 60 s answers "Please wait before retrying." with no mail.
  - 10 concurrent requests send at most 1 mail (see n1 for the 500s).
- **Host header injection:**
  - `POST /forgot-password` with `Host: evil.example` and `X-Forwarded-Host: evil.example` mails
    `http://127.0.0.1:19481/reset-password/<token>?email=…`, which is `APP_URL`.
  - The link comes from `UrlSigner.Root` or `MailOptions.AppUrl`, never from the request.
  - Laravel's `url()` uses the request root unless `TrustHosts` or `URL::forceRootUrl` is set, so LaraNet is stricter,
    and `parity.md` says so.
- **Mail is sent to the stored address:** `GetEmailForPasswordReset()` returns the row's `email`, not the address typed
  into the form. The PoC lookup is trimmed and case-insensitive, so `ADA@…` reaches Ada's stored address, but never an
  attacker's spelling.
- **Sessions and remember-me after a reset:**
  - Breeze's callback sets a new 60-character `remember_token`.
  - A remember cookie issued before the reset, replayed alone in a fresh cookie jar, is refused (`302 /login`).
  - Another session that was already signed in stays signed in, exactly as in Laravel Breeze, whose web group does not
    use `auth.session`. LaraNet offers it (`Requires.Session()`, `AuthenticateSessionPassword`) for applications that
    want other sessions to end.
  - The old password no longer signs in; the new one does.
- **User enumeration:** the statuses and lines are Laravel's.
  - Unknown address: "We can't find a user with that email address.", with the address echoed back as old input.
  - Throttled: "Please wait before retrying.".
  - Taken address at registration: `unique`.
  - So the PoC reveals what Breeze reveals, no more (see m2 for timing).
- **CSRF:** all 15 state-changing account routes, Blade and `/inertia`, as form posts and as Inertia JSON, answer
  **419** without a token: `POST /register`, `/forgot-password`, `/reset-password`, `/email/verification-notification`,
  `/confirm-password`, `PUT /password`, `PATCH /profile` and `DELETE /profile`, plus the six `/inertia` equivalents.

### Email verification

- **The id and hash checks:** `EmailVerification.Authorize` uses fixed-time comparisons of the key and of
  `sha1(email)`, as `EmailVerificationRequest::authorize` does (`hash_equals` twice).
- **Live checks on the PoC:**
  - Another user's valid link: **403**.
  - Another user's id in a valid link: **403**.
  - `expires` changed: **403**.
  - No signature: **403**.
  - Signature in upper case: **403**.
  - Anonymous: `302 /login`.
  - Own link: `302 /dashboard?verified=1`.
  - Replay: harmless (`fulfill` is a no-op once verified, and `Verified` is not dispatched again).
  - An expired link is refused in `A_verification_link_is_refused_when_tampered_expired_or_someone_elses_and_needs_a_session`.
- **The `verified` middleware:**
  - An unverified user is redirected to `verification.notice` (Blade) or `inertia.verification.notice`, with the
    intended URL kept.
  - JSON gets **403** `{"message":"Your email address is not verified."}`, Laravel's `abort(403, …)` under
    `expectsJson()`.
  - On an API route without a `verification.notice` route, a non-JSON request fails, as in Laravel
    (`Route [verification.notice] not defined`).
- **Throttling:**
  - Resend (`throttle:6,1`): 6 × `302` then 429, and exactly 6 mails.
  - The link route counts after `signed`, as in Breeze (`['signed', 'throttle:6,1']`): bad signatures answer 403 and
    do not consume the throttle.
- **Email change:** changing the address clears `email_verified_at`, and older links stop matching because the
  `sha1` differs.

### The starter pages

- **Session fixation:** registration (and phase 1's login) gives a new session id, so `laranet_session` changes.
- **Open redirects through `intended`:**
  - Every `Redirect.Intended` goes through `Redirect.IsLocalUrl`, which refuses `//host`, `/\host`, backslashes,
    whitespace and control characters.
  - The intended URL is only ever written from the server's own `PathAndQuery` or `_previous.url`, never from input.
- **XSS:**
  - A name of `<script>alert(1)</script>"'><img src=x onerror=alert(2)>{{7*7}}` renders escaped on the Blade pages and
    in the Inertia pages.
  - `/reset-password/<script>…?email="><script>…` (Blade and Vue) reflects nothing raw.
  - No `{!! !!}` or `v-html` in the new Blade or Vue pages.
- **Mass assignment:**
  - `PATCH /profile` with `email_verified_at`, `id`, `password`, `remember_token` and `is_admin` changes only the name.
    The forms bind `Name` and `Email` only, and `SaveAsync` writes typed columns.
  - Changing the email to another author's (exact, upper case, or with a leading space) is refused with `unique`,
    `lowercase` or `email`.
  - `authors.email` has a unique index, so a registration race fails closed.
- **Password confirmation and deletion:**
  - `/profile` asks `password.confirm` (10800 s, Laravel's `password_timeout`): a wrong password goes back with
    `auth.password`, the right one goes to the intended `/profile`.
  - `DELETE /profile` without a password, or with a wrong one, is refused. With the right one (Inertia), the row is
    deleted and the session invalidated (new id and new CSRF token, `Session.Invalidate` → `Regenerate` →
    `RegenerateToken`).
  - `PUT /password` without `current_password`, or with a wrong one, does not change the password; with the right one
    it does.
  - `current_password` reads the request's own guard. `GuardCurrentPasswordVerifier` is registered scoped
    (`AuthServiceCollectionExtensions.cs:43-44`), and its `Auth` is set by that request's `request.Auth()`
    (`AuthManager.cs:260`). If it is unset, the rule fails closed. Live, the user's own password passes and a wrong
    one fails. A concurrent cross-user probe was inconclusive (both users had the same password) and is not counted
    as evidence.
- **Without a database** the account routes are not mapped (404), so the fixed demo accounts cannot reach a provider
  that cannot save.

### Parity and documentation

- **Laravel recording:** `passwords.php` rerun with PHP 8.4.28 against the vendored Laravel 12.77 reproduces
  `recorded/passwords.json` exactly, except `repository.token` and its bcrypt hash, which are random by design.
- **Byte-identical mail claim:** `PasswordsConformanceM17Tests.The_mail_matches_Laravels` asserts `Assert.Equal` on
  the subject, the link, `TextBody` and `HtmlBody`, for reset and verify, in `en` and `pt`, and for an address that
  needs encoding. It passes, so the claim is true.
- **Ported Laravel tests:** `AuthPasswordBrokerTest` (9), `AuthDatabaseTokenRepositoryTest` (10),
  `EnsureEmailIsVerifiedTest` (1, its only test), `AuthListenersSendEmailVerificationNotificationHandleFunctionTest`
  (3) and `ForgotPasswordTest` (4) are all ported. Only `ForgotPasswordWithoutDefaultRoutesTest` is missing (n2).
- **"Left out":** honest as far as it goes (other databases, `auth:clear-resets`, the extra facade methods, OAuth and
  2FA). It should also mention n2's message, n4's NULL rows and m2's timing caveat.

## Reruns

- **Full suite** (`taskset -c 0-7,10-31 dotnet test`, frozen copy): **3613/3613 passed**, 0 failed, nothing aborted.
- **M17 browser suite** (`scripts/run-m17-browser.sh`, Playwright and Mailpit): **12/12 passed**.
- **M11 browser suite:** **14/14 in CSR mode and 14/14 in SSR mode**, exit code 0.
- **M12 browser suite:** **5/5 in CSR mode and 5/5 in SSR mode**, exit code 0.
- **AOT proofs:** each was published with `dotnet publish -r linux-x64` under `nix-shell -p clang zlib openssl icu`, then
  its native binary was run. All 10 had **0 IL/AOT warnings** and printed their `OK` line: Auth (with the phase 2
  verification and reset), Broadcasting, Cache, Cache.Redis, Inertia, Mail, Queue, Testing, Validation and Views.
- Throwaway schemas: the scripts dropped their own, and the review's `m17_review_probe` schema was dropped.

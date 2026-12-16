# M17 phase 1 (authentication) — independent adversarial review

Reviewed: the uncommitted M17 phase 1 diff in the `m17-auth` worktree (rebased on `main` at `cc74679`), including
every untracked file under `src/LaraNet.Core/{Auth,Hashing}`, `src/LaraNet.Core/Web/SignedUrls.cs`,
`src/LaraNet.Core/Configuration/AppKey.cs`, `src/LaraNet.Data/Auth`, `src/LaraNet.Generators/Auth`,
`conformance/m17-laravel`, `tests/LaraNet.Tests/Auth` and `tests/LaraNet.Auth.AotProof`, plus the modified web
middleware, PoC controllers and `SessionAuthors`. Phase 2 (password reset, email verification, starter pages) is out
of scope.

References used: Laravel 12.77.0 and Sanctum 4.5.0 as vendored in `conformance/m17-laravel/vendor`; PHP 8.4.28
(`crypt`, `password_hash`, `password_verify`, `password_get_info`) and Python `bcrypt` 5.0.0 (OpenBSD-derived, Rust)
and `argon2-cffi` 25.1.0 (libargon2) from a throwaway nix environment; RFC 9106 test vectors.

All probes ran from a scratch directory outside the repository against the worktree's `LaraNet.Core` (a .NET probe
that calls `Bcrypt.Hash`, `Argon2.Hash`, `PasswordHashing.Verify`, `HashManager.Make`, and a small LaraNet app that
serves `UrlSigner.HasValidSignature` over real HTTP with the raw request target).

## Summary

| Severity | Count |
|---|---|
| Critical | 0 |
| Major | 1 |
| Minor | 5 |
| Nit | 7 |

No vulnerability was found in the cryptography. bcrypt and Argon2 match PHP's `crypt_blowfish` and libargon2 on every
reference and random vector tried (counts in "Checked and found sound"). The one major finding is a rate-limit key
that ignores the trusted-proxy configuration.

---

## Major

### M1. `LoginRateLimiter` keys on the TCP peer address, so behind a proxy one attacker can lock any account out for everyone — CONFIRMED (code)

**Where:** `src/LaraNet.Core/Auth/AuthMiddleware.cs:389-390` (`ThrottleKey`) and `:415-416` (`ClientIp`).

```csharp
private static string ClientIp(Request request)
    => request.Raw?.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";
```

**Scenario:** the app runs behind a reverse proxy or load balancer, configured in `WebOptions.TrustedProxies`, which
M9 already honours for the scheme and host (`WebRequests.ResolveOrigin`). Every login request then reaches Kestrel from
the proxy's address, so the throttle key for `victim@example.com` is `victim@example.com|<proxy ip>` for every client
in the world. An attacker sends five wrong passwords a minute for the victim's email, and the victim (and everyone
else) gets `auth.throttle` for that account indefinitely. The same per-proxy key also means one budget of five
attempts is shared by all clients, which hides the real attacker's address from the lockout.

**Expected (Laravel / Breeze):** `LoginRequest::throttleKey()` is `Str::transliterate(Str::lower($this->string('email')).'|'.$this->ip())`,
and `Request::ip()` is `getClientIp()`, which honours `TrustProxies` (`vendor/laravel/framework/src/Illuminate/Http/Request.php:341-344`).
Behind a configured proxy, Laravel keys on the real client address, so a lockout only affects the attacker's own IP.

**Actual:** the key ignores `TrustedProxies` entirely. Note that the opposite mistake would be worse: reading
`X-Forwarded-For` unconditionally would let anyone spoof the key, so the fix must use the trusted-proxy rules.
`ThrottleRequests.Signature` (`src/LaraNet.Core/Cache/ThrottleRequests.cs:182`, M13) has the same pattern for guests.

**Fix:** add one `request.ClientIp()` helper next to `ResolveOrigin` that takes the rightmost `X-Forwarded-For` entry
not in `TrustedProxies`, but only when the peer is a trusted proxy. Use it in `LoginRateLimiter` and in
`ThrottleRequests.Signature`. Add a test with a trusted proxy, two client addresses and one email.

---

## Minor

### m1. A stored hash's cost parameters are unbounded: one row can tie up a request thread for hours or allocate 4 GiB — CONFIRMED

**Where:** `src/LaraNet.Core/Hashing/Bcrypt.cs:24,62-64` (any cost 4..31 is accepted from the stored hash);
`src/LaraNet.Core/Hashing/Hashers.cs:382-383` (Argon2: `memory <= 4 GiB`, `time` up to 999,999,999, `threads` up to
524,288).

**Reproduction (measured with the worktree's code on this machine):**

| Stored hash | One `Check` |
|---|---|
| `$2y$12$…` (default) | 176 ms |
| `$2y$18$…` | 11,834 ms (so `$2y$31$` is 8192 times that, about 27 hours) |
| `$argon2id$v=19$m=1048576,t=1,p=1$…` | 918 ms, 1,024 MiB allocated (`m=4194304` is accepted: 4 GiB) |

**Scenario:** anyone who can write one `users.password` value (a SQL injection elsewhere, a compromised admin tool,
an import, a multi-tenant table) makes every login for that account burn a CPU core for hours or allocate gigabytes,
and the 200 ms timebox does not cap it. A few concurrent login attempts exhaust the thread pool or memory.

**Expected:** PHP accepts the same ranges, so this is parity, not a regression. libargon2's own limits are just as
loose. A framework can still refuse a stored hash far above its configuration before it computes anything.

**Fix:** in `Check` and `PasswordHashing.Verify`, refuse (return false and log) a stored hash whose bcrypt cost is above
`max(configured rounds + 2, 16)`, or whose Argon2 `m`, `t` or `p` is above a configurable ceiling, for example 4×
the configured value. `Make` keeps its current checks.

### m2. Token-authenticated API requests are throttled per IP address, not per user — CONFIRMED (code)

**Where:** `src/LaraNet.Core/Cache/ThrottleRequests.cs:21-22` (default `UserIdentifier`), together with M17's
`SessionAuth.UserId` fallback (`src/LaraNet.Core/Web/WebMiddleware.cs:310-311`).

```csharp
=> Web.SessionRequestExtensions.IsWeb(request) ? Web.SessionAuth.UserId(request) : null;
```

**Scenario:** an API route uses `Requires.Auth("sanctum")` (or the `token` guard) with `Throttle.With(60, 1)`. A user
with a valid token is keyed `sha1("|" + ip)`. They get a fresh 60 per minute for every address they rotate through,
and unrelated users behind one NAT share a budget.

**Expected:** `ThrottleRequests::resolveRequestSignature` uses `$request->user()->getAuthIdentifier()` whichever
guard authenticated the request (`vendor/.../Routing/Middleware/ThrottleRequests.php:222-231`).

**Fix:** with `AddAuth`, the default identifier should be the request's authenticated user, meaning the user that
`Authenticate` set (`request.GetItem(UserItemKey)`) read through the guard that authenticated it
(`auth.Guard(auth.DefaultGuardName).IdAsync()` after `ShouldUse`). Use the session key only as the fallback for
`request.Login` apps.

### m3. Signed URLs are not byte-identical to Laravel's when a route parameter contains `/`, or a query key is numeric — CONFIRMED

**Where:** `src/LaraNet.Core/Web/SignedUrls.cs:41` (ordinal sort), `:125` (`urls.Route`), and the parity claim at
`docs/auth/parity.md:136` ("the same URL string as Laravel").

**Reproduction:** 400 random `signedRoute` and `temporarySignedRoute` calls (keys and values with spaces, `&`, `=`,
`+`, `%`, `/`, `?`, `#`, emoji, Latin-1 and CJK, empty values, absolute and relative, with and without `expires`) made
by Laravel's `UrlGenerator` and by `UrlSigner`:

- 367 of 367 cases without a `/` in a path parameter are byte-identical.
- All 33 cases with `user => 'a/b'` differ. Laravel writes `/unsubscribe/a/b?...` (`RouteUrlGenerator::$dontEncode`
  maps `%2F` back to `/`, `vendor/.../Routing/RouteUrlGenerator.php:41`). LaraNet writes `/unsubscribe/a%2Fb?...`,
  so the signatures differ and Laravel's URL 404s on LaraNet's router.
- With numeric query keys (`'10' => ...`, `'9' => ...`), PHP turns the keys into integers. `ksort` then orders them
  numerically, and Laravel's `route()` treats them as positional values (it emits `&%27%22%3C%3E` with no key, after
  `signature`). LaraNet emits `10=...&2=...` first. 140 of the first 400-case run differed for this reason.

**Impact:** no security impact; both sides reject each other's URL. The parity claim is overstated, and a
LaraNet-signed link for a slug containing `/` cannot be checked by a Laravel app that shares the key.

**Fix:** state both exceptions in `parity.md`, or match Laravel's `/` handling in `UrlGenerator`, which is an M3-level
change that affects all route URLs. Refusing numeric keys in `SignedRoute` is acceptable.

### m4. The 200 ms timebox is shorter than the default hash cost on slower hosts, so it does not hide whether the email exists — PLAUSIBLE

**Where:** `src/LaraNet.Core/Auth/AuthOptions.cs:290`, and `docs/auth/parity.md:75` ("Hides whether the email exists").

**Reproduction:** a failed `Check` against the default bcrypt-12 hash takes 176 ms in LaraNet on this machine, while PHP
8.4's C `crypt_blowfish` takes 138 ms. The managed port is about 28% slower; Argon2id default is 153 ms against 111 ms.
`AttemptWhenAsync` waits out the remainder of 200 ms, so here an unknown email and a wrong password both take about
200 ms. On a host where bcrypt-12 takes more than 200 ms (smaller cloud vCPUs, or a higher configured cost), a wrong
password takes `hash time` and an unknown email takes 200 ms: the difference reveals which emails have accounts.

**Expected:** Laravel has the same 200 ms default and the same weakness (`SessionGuard::$timeboxDuration = 200000`).
Because LaraNet's hash is slower than PHP's, it crosses the line on more hardware than Laravel does.

**Fix:** for an unknown user, run one dummy `Hasher.Check` against a fixed hash of the configured algorithm and cost,
so both paths do the same work, and keep the timebox as a floor. Or make the timebox default
`max(200 ms, 1.5 × measured hash time)`. Reword the parity note in either case.

### m5. Without `APP_KEY`, `AddAuth` silently uses a per-process random key — CONFIRMED (code)

**Where:** `src/LaraNet.Core/Configuration/AppKey.cs:227-231` and `src/LaraNet.Core/Auth/AuthServiceCollectionExtensions.cs:34`.
`IsEphemeral` is set but nothing in `src` reads it (grep: no use outside `AppKey`).

**Scenario:** two instances behind a load balancer, or one instance that restarts, with no `APP_KEY`. Each process has
a different key. Remember cookies issued by one fail the password MAC on the other (`SessionGuard.cs:354`), so users
are silently signed out. `auth.session` (`AuthMiddleware.cs:249`) signs out every session that lands on the other
instance, and every signed URL (password-reset links in phase 2) breaks at the next deploy.

**Expected:** Laravel refuses to start without a key (`MissingAppKeyException`, "No application encryption key has been
specified.").

**Fix:** throw at startup when `IsEphemeral` and the environment is not Development or Testing, or at least log a
warning once at startup.

---

## Nit

### n1. `$2x$` is documented as verified the way PHP does, but LaraNet refuses it and PHP verifies it — CONFIRMED

`src/LaraNet.Core/Hashing/Bcrypt.cs:13` ("`$2x$` … is refused, as PHP refuses it"), `docs/auth/parity.md:62` and
decision record line 34 ("`$2a$`/`$2b$`/`$2x$` verified as PHP does"). PHP 8.4:

```
crypt("x", '$2x$04$abcdefghijklmnopqrstuu')  => $2x$04$abcdefghijklmnopqrstuuPp7HPfoAs8I2dCQCQ/fW7zEJv8I8C8e
password_verify("x", <that>)                 => true
```

In the 3,000-vector bcrypt run, all 751 `$2x$` settings returned null in LaraNet and a hash in PHP. With
Laravel's default `verify => true`, `Hash::check` throws for any non-`$2y$` hash, so this only matters with
`verify => false`. Refusing `$2x$` is the safer choice; fix the two documents and the comment rather than the code.

### n2. A signed URL with an empty query segment verifies in LaraNet but not in Laravel — CONFIRMED

`src/LaraNet.Core/Web/SignedUrls.cs:83-93`: an empty segment is "kept" but adds nothing, and the next segment is then
appended without its `&`. So `/download?&file=x&signature=S` verifies with the signature of `/download?file=x`.
Laravel joins the kept segments with `&`, so it signs `/download?&file=x` and rejects the URL. In the tamper run, 241
LaraNet URLs with `?` changed to `?&` verified in LaraNet and failed in Laravel. There is no security impact: the
parsed parameters are identical. Fix it by building the kept list with `string.Join('&', ...)` over every segment, as
Laravel does.

### n3. `parity.md:101` says the remember cookie lasts "five years (576000 minutes)"

576,000 minutes is 400 days, which is Laravel's `$rememberDuration` (`SessionGuard.php:62`) and what
`SessionGuard.DefaultRememberDuration` says. Five years was Laravel 5's value.

### n4. `parity.md:74` says regenerating the CSRF token at login is "stronger than Laravel"; Laravel 12 does the same

`vendor/.../Auth/SessionGuard.php:602-607`: `updateSession` calls `$this->session->regenerate(true)`, and
`Store::regenerate` calls `regenerateToken()` (`Session/Store.php:618-623`). This is parity, not an improvement.

### n5. bcrypt leaves the password's UTF-8 bytes in a heap array; Argon2 zeroes its copy

`src/LaraNet.Core/Hashing/Bcrypt.cs:39` and `:163` pass `Encoding.UTF8.GetBytes(password)` straight to `Hash` and never
clear it, while `PhpArgon2.Make` and `Verify` (`Hashers.cs:293,311`) zero theirs. The P-array, S-boxes and output are
cleared. The managed `string` survives in any case, so this is cosmetic; clear the bytes for consistency.

### n6. With `AddAuth`, `request.Login(...)` silently stops authenticating, and `request.UserId()` prefers its stale key

`src/LaraNet.Core/Web/WebMiddleware.cs:260-268` and `:310-311`. When the default guard is a session guard,
`AuthenticateSession` restores only the guard's `login_web_…` key. A leftover `request.Login(user, id)` call
authenticates that one request, and the user is a guest on the next. Session values survive `Regenerate`, so a session
that still holds `_auth_id` (set before the M17 deploy, or by such a call) keeps feeding that ID to `request.UserId()`
and to M13's throttle signature after the guard signs in a different user. Fix: have `SessionGuard.LoginAsync` and
`LogoutAsync` remove `_auth_id`, and have `request.Login` throw (or log) when the default guard is a session guard.

### n7. `login(user, remember: true)` for a user type without a remember token issues a cookie that can never work

`src/LaraNet.Core/Auth/SessionGuard.cs:194-198,380-385`. The generator emits a no-op `SetRememberToken` when there is no
`RememberToken` property (`AuthenticatableGenerator.cs:266-270`). The guard then queues `id||<mac>`, which
`Recaller.IsValid` rejects, so "remember me" silently does nothing. Laravel would fail on the missing column. Throw, or
log, when `remember` is requested and the provider returns no token after cycling.

---

## Recorded differences: judgement

| Difference | Verdict |
|---|---|
| Users are `object`; the provider reads identifier, hash and token | Acceptable. `UserProvider<TUser>.Typed` throws on a wrong type rather than misreading it. |
| Password keys stripped from `Attempting`/`Failed` | Acceptable and safer. The event filter is case-insensitive while the provider filter is case-sensitive (as Laravel's), but a capitalised `Password` key throws in the generated `WhereCredential`, so no plaintext reaches a query. |
| `tokenable_type` = provider name | Acceptable. Tokens cannot be shared with a Laravel app over one table; the guard checks the type against its provider, so a token for one provider never authenticates another. |
| Duplicate `signature` rejected | Acceptable and stricter. Laravel accepts `&signature=<valid>` appended twice; LaraNet rejects it (277 of 277 in the tamper run). |
| Cookies encrypted with Data Protection, not `APP_KEY` | Acceptable. The remember-cookie MAC still uses `APP_KEY` and matches Laravel. The key ring must be persisted and shared across instances, as the session cookie already requires (see m5 for `APP_KEY`). |
| Token guard does not read the form body | Acceptable; documented. |

## The in-house cryptography: recommendation

The implementations are correct. On every vector below they produced PHP's and libargon2's exact output. The
comparison is constant-time, the salt comes from `RandomNumberGenerator` with canonical encoding, and malformed
settings are refused. The decision record's reasons are accurate:

- BCrypt.Net-Next does not implement `crypt_blowfish`'s `$2a$` sign-extension countermeasure. 1 of 1,443 OpenBSD-checked
  vectors differs from PHP for exactly this reason, and LaraNet matches PHP there.
- libsodium is native, and its `crypto_pwhash` cannot verify `p > 1` hashes, which PHP can produce.
- Konscious and Isopoh are managed Argon2 only.

**Recommendation: keep the in-house code**, on three conditions before it ships beyond the PoC:

1. Cap the parameters (m1).
2. Commit a differential corpus as a regression test: a few thousand bcrypt `$2a$`/`$2b$`/`$2y$` vectors from PHP
   `crypt`, including 8-bit, NUL and over-72-byte inputs, and a thousand libargon2 vectors across d/i/id, v16/v19,
   p = 1..7, odd memory sizes and tag lengths up to 200. The current tests have 24 `crypt` cases and the 3 RFC 9106
   vectors. The generator scripts from this review take minutes to adapt.
3. A second reviewer reads the Argon2 indexing code (`IndexAlpha`, `FillSegment`) against `ref.c` once more after any
   performance work. The managed code is 28–38% slower than PHP's C, and optimising it is where regressions would
   come from.

If the project would rather not own crypto, BCrypt.Net-Next for `$2y$` only plus the in-house Argon2 is the fallback.
It loses only `$2a$` 8-bit parity, which Laravel's default `verify => true` already refuses.

## Checked and found sound

**bcrypt (`Bcrypt.cs`):**

- **3,000 random vectors against PHP 8.4 `crypt()`**, PHP's own `crypt_blowfish`. Passwords 0–120 bytes: ASCII,
  8-bit, all-high-bit runs (`\xff\xa3\x80…`), random UTF-8, random bytes with an embedded NUL, and lengths around 55,
  56, 64 and 70–74. Random salts, costs 4–6, prefixes `$2a$`/`$2b$`/`$2y$`/`$2x$`. **2,249 of 2,249**
  `$2a$`/`$2b$`/`$2y$` vectors are identical, including the `$2a$` countermeasure, NUL truncation, 72-byte truncation
  and non-canonical last salt characters. The 751 `$2x$` are refused (n1).
- **1,443 of the same vectors (≤72 bytes, no NUL) against Python `bcrypt` 5.0.0** (OpenBSD lineage, independent code):
  **1,442 identical**. The one difference is `$2a$` with `ffffaa`, where OpenBSD has no sign-extension countermeasure;
  LaraNet agrees with PHP there.
- **Cross-verification with PHP:** 300 random UTF-8 passwords, each hashed with `HashManager.Make` (bcrypt, argon2i or
  argon2id) and checked by PHP `password_verify`, then hashed by PHP `password_hash` and checked by LaraNet.
  **600 of 600** verify. With one byte appended, 263 are rejected; the 37 that still verify are exactly the bcrypt
  passwords of 72 or more bytes (PHP behaves the same).
- `password_verify("secret\0junk", hash("secret"))` is true in PHP and in LaraNet. `Make` refuses NUL with PHP 8.4's
  message.
- `Verify` compares the full 60 characters with `CryptographicOperations.FixedTimeEquals`. The salt comes from
  `RandomNumberGenerator.Fill` (16 bytes), and the Blowfish tables agree with PHP on every vector above, so a wrong
  table entry would have shown up.
- `NeedsRehash`: `$2y$` with a different cost, or any non-`$2y$` hash, needs a rehash, as `password_needs_rehash`.

**Argon2 (`Argon2.cs`, `Blake2b.cs`, `PhpArgon2`):**

- **RFC 9106** Argon2d, Argon2i and Argon2id vectors (with secret and associated data): **3 of 3**.
- **1,000 random vectors against libargon2** (`argon2-cffi` `hash_secret_raw`): types d/i/id, versions 16 and 19,
  lanes 1, 2, 3, 4 and 7, memory `8p..8p+300` KiB (so most are not multiples of `4p`), t = 1–4, salts of 8–64 bytes,
  tags of 4–200 bytes (exercising H′ beyond 64 bytes). **1,000 of 1,000** identical, across 30 type/version/lane
  combinations.
- PHP encoding: the `password_hash` round trip above. Canonical unpadded base64 is enforced. A missing `v=` means
  version 16, as libargon2 does. `TryDecode` refuses `p < 1`, `t < 1`, `m < 8p`, salt under 8 bytes and tag under
  4 bytes. The comparison is constant-time, and the password bytes and computed tag are zeroed.

**Guards and sessions:**

- Login calls `UpdateSession`, which calls `Session.Regenerate`: a new ID and CSRF token. The old ID is put in
  `RetiredIds`, and `StartSession` destroys it in the store. Login also stores `password_hash_web`.
- Logout clears the guard key, forgets the remember cookie and cycles the remember token. The PoC controllers then
  call `Session.Invalidate()`, as Laravel's scaffolding does.
- The remember cookie is `id|token|HMAC(APP_KEY, hash)`, encrypted, HttpOnly, with the configured SameSite and Secure.
  The token comparison is constant-time. The password MAC is checked in the guard as well as in `auth.session`, so a
  password change ends every remember cookie even on routes without `auth.session`.
- `logoutOtherDevices` matches Laravel line for line: it checks the password, force-rehashes, re-queues this device's
  cookie and refreshes this session's `password_hash_web`. Other sessions fail `auth.session`, and their remember
  cookies fail the MAC.
- Per-request isolation: `AuthManager` lives in `Request` items, which `Request.Reset` clears, so guards and their
  cached users are rebuilt for each request. `InMemoryUserProvider` copies users, the EF provider uses the scoped
  context, and the Sanctum transient token is set on per-request instances.
- `[CurrentUser]` and M4 policies read `UserItemKey`. It is set by the web group's `AuthenticateSession` (guard user)
  and by `Authenticate` after `ShouldUse`, and cleared by `LogoutAsync` and `ForgetUser`.
- The timebox wraps the whole attempt, as in Laravel 12.77 (`SessionGuard.php:431-489`), and returns early only on
  success.
- `password.confirm` uses the same arithmetic as Laravel's `shouldConfirmPassword`. JSON requests get 423; others are
  redirected with `url.intended`.
- Token guard: query, then bearer, then basic password, with optional SHA-256, through `RetrieveByCredentials`, as
  Laravel. Request guard: resolved once.

**Sanctum:**

- The plain token is `id|prefix + 40 alphanumerics from RandomNumberGenerator + crc32b`. Only its SHA-256 is stored, and
  the in-memory and PostgreSQL stores never see the plain text.
- `findToken` looks up by ID and compares the SHA-256 in fixed time. Sanctum also reveals which IDs exist through
  timing, and IDs are sequential anyway, so this is not a finding.
- `can` checks for `*` or an exact match, as Sanctum. `abilities` and `ability` give 401 without a token and 403 with a
  missing ability. A session user gets `TransientToken` (can do anything), as in Sanctum.
- Expiry uses `created_at > now − expiration` and `expires_at > now`. The token's `tokenable_type` must match the guard's
  provider.
- Stateful SPA: `EnsureFrontendRequestsAreStateful` is a faithful port of `fromFrontend`. A request without a stateful
  `Referer` or `Origin` never starts the session, so the session guard returns null (`IsWeb` is false) and a session
  cookie sent from another origin is not read. Stateful requests run `VerifyCsrfToken`.
- The PostgreSQL token store uses parameterised SQL throughout and validates the table name.

**Signed URLs:**

- Generation matches Laravel byte for byte in **367 of 367** cases outside the m3 exceptions.
- **Laravel to LaraNet:** 367 Laravel-signed URLs sent over real HTTP (raw target) to LaraNet's `HasValidSignature`
  get the same verdict as Laravel's `hasValidSignature`: 277 valid, 90 expired.
- **LaraNet to Laravel:** 277 of 277 LaraNet URLs are valid in Laravel.
- **Tampering:** both sides reject an appended parameter, a changed value, a removed `expires` and an upper-cased
  signature (277/277, 40/40, 82/82, 277/277). Ordering is fixed by key sort, `expires` is inside the signed string,
  absolute signatures bind scheme and host, relative ones only the path, and the comparison is constant-time against
  every key.

**Integration:**

- Full `LaraNet.Tests` on a scratch copy of the worktree, run with `taskset -c 0-7,10-31`: **2,687 passed, 1 failed,
  2,688 total, none aborted**. The failure was
  `BroadcastServerRobustnessM12Tests.Slow_consumer_is_disconnected_with_4100_and_memory_stays_bounded`, a
  `NullReferenceException` in `ServerConnection.Close`, which is M12 code untouched by M17. It passed in three reruns
  of `BroadcastServerRobustnessM12Tests` plus all M17 tests (106 of 106 each time), so it is a pre-existing flaky race
  worth its own ticket.
- M11 and M12 browser suites: see the end of this file.
- AOT proof: `dotnet publish -r linux-x64` of `tests/LaraNet.Auth.AotProof` (under `nix-shell -p clang zlib`) gave
  **0 IL/AOT warnings**, and the native binary printed `OK` with exit code 0.
- PoC: both login controllers go through `AttemptAsync` and a Laravel-made bcrypt-12 hash. Logout calls
  `LogoutAsync` then `Invalidate`. `SessionAuth.UserId` falls back to the guard key for M13 (see m2 and n6 for the gaps).

## Browser suites

Both suites ran on the scratch copy with `scripts/run-m11-browser.sh` and `scripts/run-m12-browser.sh`, so the PoC
login and logout went through the guard:

- M11: **14 of 14 passed in CSR mode and 14 of 14 in SSR mode**.
- M12: **5 of 5 passed in CSR mode and 5 of 5 in SSR mode**.

The throwaway schemas were dropped afterwards; no `m1*_browser*` schema is left in `laranet_test`.

## Verification 1

Verified: the uncommitted fixes in the `m17-auth` worktree (still based on `cc74679`), on a scratch copy with
`main`'s M12 fix (`git diff cc74679 2d22374`) patched in. The patch applied cleanly, so rebasing onto `2d22374` has no
conflicts. All probes were written outside the repository. Nothing in the worktree was edited except this section.

**Verdict: FAIL, on one residual gap in m3.** The one major finding (M1) is fixed, and no new finding is major or critical. m3 is only partly fixed:
a numeric-string query key (`01`, `1.5`, `" 1"`) with no real integer key beside it still makes LaraNet's signed URL
differ from Laravel's (see the m3 line below). Everything else is verified.

### Finding by finding

| Finding | Status | Evidence |
|---|---|---|
| M1 trusted-proxy lockout | **Fixed** | Live probe on Kestrel, `LoginRateLimiter` behind a trusted `127.0.0.0/8`. After 5 failures, client `203.0.113.7` is locked (429) and client `198.51.100.20` is not (200). An attacker who prepends the victim's IP (`198.51.100.20, 203.0.113.7`) still resolves to themselves. With `TrustedProxies = 10.0.0.0/8` (the peer is untrusted), and with none configured, every spoofed `X-Forwarded-For` is ignored and the key is the peer `127.0.0.1`. The multi-hop chain `198.51.100.30, 127.0.0.9` resolves to `.30`. Two header lines (`198.51.100.40` / `127.0.0.9`) resolve to `.40`. An `unknown` entry falls back to the proxy address, as Symfony does. This is the right-to-left trusted walk; M9's `ResolveOrigin` only reads the rightmost proto/host value, so there is no shared chain logic to diverge from. |
| m1 hash cost caps | **Fixed** | `$2y$17$`, Argon2 `m=262145`, `t=17` and `p=17` are each refused in about 40 ms of process time with no hashing. Every hashing path goes through `PasswordHashing.Verify(…, limits, …)`: `BcryptHasher.Check`, `Argon2Hasher.Check` and `HashManager.Check`, which goes through `Driver()`. bcrypt reads the cost at the same positions `Bcrypt.Hash` parses. Argon2 checks `m`, `t` and `p` after a cheap `TryDecode` and before allocating. `Info` and `NeedsRehash` never hash. The public low-level `Bcrypt.Verify` and `Argon2.Hash` stay uncapped, by design. |
| m2 token users throttled per IP | **Fixed** | `M1_m2_ThrottleRequests_KeysGuestsByClientIp_AndTokenUsersByUser` passes, and the code keys authenticated requests on the user identifier. |
| m3 signed URLs byte-identical | **Partly fixed** | The 400-case generator from the first round now gives **400/400 byte-identical** URLs to Laravel 12.77, including every `/` path parameter (the first round had differences). A further 66 cases with numeric keys are identical except 6. **Residual gap:** a numeric-*string* key with no real integer key beside it. LaraNet gives `download?01=v&signature=…&v`; Laravel gives `download?01=v&signature=…`. The same happens for `1.5` and `" 1"`. Cause: `LaravelRouteUrl` appends `numericStrings` whenever one exists. Laravel's `getRouteQueryString` appends `getNumericParameters` only when `count($keyed) < count($parameters)`, that is, only when an integer key exists. With `01` and `3` together the two outputs are identical. Both verifiers accept both URLs (verification works on the raw target), so this is a byte-identity gap only, not a security issue: minor at most. Fix: append `numericStrings` only when `integers.Count > 0`. |
| m4 unknown-email timing | **Fixed** | The live probe ran 40 interleaved requests per arm against `ValidateAsync` with bcrypt 12. With the timebox at 200 ms: known email median 202.3 ms, p90 221.6 ms; unknown email median 202.5 ms, p90 217.9 ms. **With the timebox at 0:** known median 184.4 ms, unknown 183.9 ms. The dummy check alone makes the two indistinguishable within noise, even when the hash is slower than the timebox. |
| m5 ephemeral `APP_KEY` | **Fixed** | `AppKeyStartup.EnvironmentName` defaults to `production`, and `Validate` throws there, so `Kernel` and `Run` fail. The development set is `local`, `development`, `dev`, `testing` and `test`, compared case-insensitively (so `DOTNET_ENVIRONMENT=Development` works). A framework app cannot fall into `local` or `testing` by default. See new nit v1 for the PoC. |
| n1–n7 | **Fixed** | n2: in the tamper matrix, an empty segment now gets C#=False where PHP=False (241) and C#=True where PHP=True (36). Before the fix, C# accepted URLs that Laravel refused. The rest of the matrix is unchanged: append, upper, noexp and val are refused by both; frag and orig are accepted by both. A duplicate signature is still refused by LaraNet only, which is stricter and already recorded. n6 and n7 have tests that pass. n1, n3, n4 and n5 are documentation and code fixes checked by reading. |

### The crypto corpus

- **Regeneration:** `generate.sh` (PHP 8.4.28, bcrypt 5.0.0, argon2-cffi 25.1.0) reproduces the `rfc9106`, `argon2`,
  `crypt` and `openbsd` sections **byte for byte**. `passwordHash` differs only in the PHP-made hash (field 3) of all
  240 entries, because `password_hash` picks its own salt. `generate.py` documents this. The non-determinism is
  explained and limited to that field.
- **Mutation testing:** each of 8 seeded bugs, built in a separate scratch copy, made `CryptoCorpusM17Tests` +
  `HashingM17Tests` fail. The unmutated copy passes 47/47.

  | Mutation | Failed tests |
  |---|---|
  | Argon2 reference area off by one: pass 0, same lane, `index - 1` → `index - 2` | 19 |
  | Argon2 relative position off by one: `referenceAreaSize - 1 - …` → `referenceAreaSize - …` | 19 |
  | Argon2 v16 xor flag dropped (xor on every pass after the first, v16 too) | 1 (the libargon2 corpus) |
  | Argon2 G rotation 63 → 62 | 19 |
  | H′ loop `> 64` → `>= 64` | 19 |
  | bcrypt `$2a$` countermeasure `sign <<= 9` → `<<= 8` | 2 (PHP `crypt` corpus, OpenBSD corpus) |
  | bcrypt `$2a$` countermeasure turned off (safety flag ignored) | 2 (same) |
  | bcrypt key cycle without the terminating NUL | 16 |

  Only the corpus catches the v16 xor mutation: the hand-written tests do not cover Argon2 v16.
- **The 5 OpenBSD differences:** all five are all-0xFF passwords (3, 59, 19, 59 and 72 bytes) with `$2a$04$`. In
  each, LaraNet equals the corpus's PHP value, a fresh PHP 8.4 `crypt` equals the corpus, and OpenBSD differs. This is
  crypt_blowfish's countermeasure, exactly as recorded.
- **First-round reruns** (same inputs, fixed code):
  - bcrypt: 3,000 vectors, 0 differences from PHP; 751 `$2x$` all refused. Against Python bcrypt, 1 difference out of
    1,443, the expected `$2a$` 0xFF countermeasure case, which matches PHP.
  - Argon2: 1,000 vectors, 0 differences from libargon2.
  - Cross-verification: 300 LaraNet-made hashes all verify in PHP with no false positive, and 300 PHP-made hashes all
    verify in LaraNet.

### The caps

- **Just under the caps** (one check, single process): `$2y$16$` took **2.95 s CPU, 33 MB**.
  `$argon2id$v=19$m=262144,t=16,p=16$` took **2.82 s CPU, 290 MB** (PHP itself made it in 0.47 s using 16 threads;
  LaraNet runs the lanes on one thread).
- **DoS judgement:** an attacker needs write access to the users table, or a legacy import, to plant such a hash. Then
  each concurrent login for that account costs about 3 s of one core, and for Argon2 also about 290 MB. The login
  limiter is per email and IP, so many clients could still run ~5 concurrent checks each; for Argon2, around 30
  concurrent checks reach about 9 GB. This is acceptable for an attacker who already holds database write access,
  and the first-round worst case (hours, 4 GiB per check) is gone.
- **Are the caps reasonable?** bcrypt 16 is about 16× Laravel's default of 12. Argon2 256 MiB, t=16, p=16 is 4× PHP's
  default memory with generous passes and lanes, so no legitimate configuration is refused. Lowering the Argon2 memory
  cap to 128 MiB would halve the worst case if that matters. Optional.

### New code from the fixes

- **`LaravelRouteUrl`:** it refuses ambiguous key orders, missing or empty route parameters, dot segments and `{…}` in
  values. No sample app or `src` code calls `SignedRoute`, and the sample templates use only `{name}` and `{name:int}`,
  which it handles, so no legitimate sample route breaks.
- **`ClientIp`:** it cannot be spoofed from an untrusted peer (live probe above).
- **`AppKeyStartup`:** see m5.
- **`_auth_id` and `request.Login` beside a session guard:** n6's test passes.

### New nits

- **v1.** `PoC.App/Program.cs` sets `APP_ENV=local` when none of `APP_ENV`, `DOTNET_ENVIRONMENT` and
  `ASPNETCORE_ENVIRONMENT` is set. So the *sample app*, deployed without environment variables, runs with a random key
  and only a warning. It is commented and limited to the PoC, and framework apps default to `production`. Nit.
- **v2.** `EnvironmentName` reads the app's config `APP_ENV` before the environment variable, but its XML doc says
  the environment variable comes first. If the config value is blank, it also skips the `APP_ENV` environment variable
  and falls through to `DOTNET_ENVIRONMENT`. Either way the result fails safe (production). Nit.
- **v3.** A LaraNet-signed URL whose path parameter contains `/` (now byte-identical to Laravel's) gets a 404 from
  LaraNet's own `{name}` route, as it does in Laravel. Parity; recorded so nobody calls it a regression.
- **v4 (pre-existing, also on `main` at `2d22374`).**
  `CacheStoreContractTests.Tags_WorkWhereLaravelSupportsThem_AndAreRejectedElsewhere(kind: "redis")` failed once
  ("Smith" expected, got null) and then passed on the rerun. A filtered `CacheStoreContract` run leaves the test host
  hanging after the tests finish, on `main` too.

### Reruns

- **Full suite** (`taskset -c 0-7,10-31`), on the scratch copy with the M12 fix:
  - First run: 2,702 passed and 1 failed (v4, flaky Redis), 2,703 in total, nothing aborted.
  - Second run: **2,703/2,703 passed, nothing aborted**. This includes `ReviewFindingsM17Tests`, `CryptoCorpusM17Tests`
    and the M12 `SendQueueRaceM12Tests`.
- **M11 Playwright:** **14/14 passed in CSR mode and 14/14 in SSR mode** (`scripts/run-m11-browser.sh`, exit code 0).
- **M12 Playwright:** **5/5 passed in CSR mode and 5/5 in SSR mode** (exit code 0).
- **AOT proof:** `dotnet publish -r linux-x64` of `tests/LaraNet.Auth.AotProof` (under `nix-shell -p clang zlib openssl icu`)
  gave **0 IL/AOT warnings**, and the native binary printed `OK` with exit code 0.

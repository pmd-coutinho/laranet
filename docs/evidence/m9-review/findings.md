# M9 · Browser foundations: adversarial review

**2026-12-14.** I reviewed the uncommitted diff on `pmd-coutinho/m9-browser`, based on `5e348cb`, including the untracked files. The diff was built and tested in Release. I compared the generated dispatchers with a build of `5e348cb`, and ran a probe app over real sockets on raw Kestrel. The probe app uses the in-memory, cookie and PostgreSQL session stores.

**Result:** 0 critical, 3 major, 3 minor and 4 nit findings. Every major finding was reproduced.

## How to reproduce

The probe is a console app outside the repository. It references `src/LaraNet.Data` (and through it, Core). Its `AssemblyName` is `LaraNet.Tests`, so it can see Core's internals, although it does not use them. It maps these web routes with lambda handlers: `GET/POST /login` (named `login`), `POST /logout`, `GET /me` (returns 401 when signed out), `GET /slow` (waits on a gate), `GET /p/{x}` (returns 401 when signed out, a 200 HTML page when signed in), `POST /form` (always returns a 422 `ValidationFailed`), `POST /echo` and `PUT /echo2`. It runs `app.RunAsync(port)` and sends requests with `HttpClient` (`UseCookies=false`, `AllowAutoRedirect=false`), which handles the cookies and the CSRF token by hand. The probe source is kept at `/tmp/claude-1000/-home-pedrocoutinho-dev-laranet/cb6ef477-bad9-456e-bddd-d9092a69d68d/scratchpad/probe/Program.cs`. Each scenario below gives the requests, so it can be rebuilt as a test in `BrowserM9Tests`.

Run it with `dotnet LaraNet.Tests.dll <memory|cookie|pg> <port> <race|intended|ctype|bigold|back|keepalive|all>`. The `pg` mode creates a `review_probe_sessions` table in `laranet_test` and drops it afterwards.

---

## Major

### 1. Logout does not revoke a session while a request is in flight: the save re-creates the deleted session

- **Severity:** major (security; contradicts a claim in the decision record)
- **Where:** `src/LaraNet.Data/Sessions/PostgresSessionStore.cs:46-49` (upsert `INSERT … ON CONFLICT DO UPDATE`); `src/LaraNet.Core/Web/SessionStores.cs:62-68` (`InMemorySessionStore.SaveAsync` assigns unconditionally); `src/LaraNet.Core/Web/WebMiddleware.cs:91-100` (`StartSession` always saves and always re-sets the cookie).
- **Scenario:** The attacker holds a copy of a signed-in session cookie. The victim signs out while one of the attacker's requests with that cookie is between load and save. The same happens when the user's own second tab is still loading.
  1. `POST /login` → cookie `C` (signed in). `GET /me` with `C` → `200 user:1`.
  2. `GET /slow` with `C`. The action is now waiting; the session it loaded still has `_auth_id`.
  3. `POST /logout` with `C` and `X-CSRF-TOKEN` → 302. `DestroyAsync(id(C))` deletes the row. `GET /me` with `C` → 302 to the login page, so revocation has worked so far.
  4. `/slow` finishes. `StartSession` saves its state, which still has `_auth_id`, under `id(C)`. The upsert inserts the row again.
  5. `GET /me` with `C` → **`200 user:1`**.

  Probe output (reproduced with `memory` and `pg`):
  ```
  == T1 logout race (pg) ==
  me before logout: user:1
  logout: 302
  me right after logout (expected 302): 302
  in-flight finished: 200
  me with the copied cookie after logout: 200 user:1
  ```
  An attacker who keeps one request in flight at all times keeps the session through every logout. With no attacker at all, the slow tab's response sends `Set-Cookie` for the old, signed-in session. That overwrites the cookie the logout set, so the user is signed in again. The cookie store has the same overwrite (a known gap for that store).

  The decision record says otherwise: "On PostgreSQL a copied signed-in cookie no longer authenticates", in the Logout row of the security table.
- **Fix:** Do what Laravel's `DatabaseSessionHandler` does, which records `exists` and then runs an UPDATE or an INSERT. Insert only when the session is new or was regenerated in this request. For a session that was loaded, run `UPDATE … WHERE id = @id`. If 0 rows change, the session was revoked: do not re-create it, and do not send `Set-Cookie` for it (or send a new anonymous session instead). `InMemorySessionStore` needs the same rule (`TryUpdate` only when the entry is present). Add the scenario above as a test on both server-side stores.
- **Verdict:** CONFIRMED (in-memory and PostgreSQL stores, raw Kestrel).

### 2. A non-ASCII path stored as the intended or previous URL makes the next redirect fail with a 500; with the cookie store, sign-in breaks for that browser

- **Severity:** major (an attacker can trigger it with a link; it locks the user out of sign-in)
- **Where:** `src/LaraNet.Core/Web/WebRequests.cs:45-49` (`PathAndQuery` uses `request.Path`, which Kestrel has percent-decoded); `src/LaraNet.Core/Web/WebMiddleware.cs:89,143` (stores it as `_previous.url` and `url.intended`); `src/LaraNet.Core/Web/Redirect.cs:71-83` (`IsLocalUrl` accepts non-ASCII); `Response.Redirect` writes it to `Location`. Kestrel refuses non-ASCII header values, so the response fails after the session was saved.
- **Scenario:** Signed out, follow a link to `GET /p/%C3%A9`. The response is 302 to `/login`, and the session now stores `url.intended = "/p/é"`. Then `POST /login` with a valid token is answered with a **500**, and no `Set-Cookie` header reaches the browser.
  - **Cookie store:** the browser keeps the old cookie, which still holds `url.intended`. Every later sign-in from that browser returns a 500 until the cookie expires or is cleared. An attacker only has to get the victim to open `https://app/<any auth-protected route>/%C3%A9`.
  - **Server stores:** the old ID was already destroyed, so the next attempt returns a 419.
  - **Same cause, `Redirect.Back`:** signed in, `GET /p/%C3%A9` returns 200 HTML and stores `_previous.url = "/p/é"`. Then a form that fails validation, sent without a `Referer` (`Referrer-Policy: no-referrer`, privacy extensions), gets a 500 instead of a redirect back.

  Probe output (cookie store):
  ```
  == T2 non-ASCII intended URL ==
  GET /p/%C3%A9 -> 302 Location=/login
  POST /login -> 500 Location= set-cookie=none
  POST /login again (same browser cookie) -> 500
  == T5 Redirect.Back to a non-ASCII previous URL ==
  GET /p/%C3%A9 (signed in) -> 200
  422 form without Referer -> 500 Location=
  ```
  Decoding also changes what the URL means: `/a%3Fb` is stored as `/a?b`, and `%23` becomes a fragment.
- **Fix:** Store the encoded form: `raw.Path.ToUriComponent() + raw.QueryString`, or `IHttpRequestFeature.RawTarget` after the local check. Also make `Redirect.Back`, `Intended` and `To` escape non-ASCII, or treat it as not local, before writing `Location`. Add a test on raw Kestrel with a non-ASCII route value.
- **Verdict:** CONFIRMED (cookie and in-memory stores, raw Kestrel).

### 3. With the default cookie store, a failed form with a long field returns a 500 and loses the input

- **Severity:** major (the default configuration; an ordinary user hits it)
- **Where:** `src/LaraNet.Core/Web/SessionStores.cs:36-43` (`CookieSessionStore.SaveAsync` throws above 2,800 bytes); `src/LaraNet.Core/Web/WebMiddleware.cs:81-82,132-137` (the 422 redirect flashes every non-password field as old input); `Redirect.WithInputAsync` does the same.
- **Scenario:** A form fails validation and has a text field of about 2.8 KB or more, for example a post body. Whether the 422 comes from `Validate()` or the action calls `.WithInputAsync`, the old input goes into the session. `SaveAsync` throws `InvalidOperationException: The session is 3373 bytes, more than the cookie store's 2800`. `RenderWebErrors` then renders the 500 page. The user sees "Something went wrong" instead of the form with errors, and what they typed is lost. The sample's upload form, with a long `note` and no file, gets the same 500 from the cookie store.
  ```
  == T4 long old input on cookie store ==
  Unhandled web request failure …: System.InvalidOperationException: The session is 3373 bytes, more than the cookie store's 2800. …
  422 form with a 3000-char field -> 500 Location=
  ```
  The in-memory store gives a 302 for the same request.
- **Fix:** Never let a size limit throw on the response path. When the session is too large, drop or truncate old input first (keep the errors), and log a warning. Alternatively, cap the length of each old-input value (Laravel does not need to, because its default driver is the file store). Document that the cookie store does not suit large forms.
- **Verdict:** CONFIRMED (cookie store, raw Kestrel).

---

## Minor

### 4. A Content-Type that only starts like a form type gives a 500 and an error log entry, not a 415 or 400

- **Where:** `src/LaraNet.Core/Web/FormBinding.cs:26-29` (`IsFormContentType` is a prefix match); `:46-59` (catches only too-large and `InvalidDataException`); `src/LaraNet.Core/Http/HttpKernel.cs:160` `DispatchFormPostAsync` (catch filter `InvalidDataException or BadHttpRequestException or IOException`).
- **Scenario:** `POST /form` with `Content-Type: application/x-www-form-urlencodedx` (or `multipart/form-datax; boundary=x`) and a valid `X-CSRF-TOKEN`. LaraNet's prefix check treats it as a form. `FormFeature.ReadFormAsync` then throws `InvalidOperationException: Incorrect Content-Type`, and `RenderWebErrors` returns the 500 page and logs it at error level. Any client can create these 500s and error log entries. On a path that has a web PUT, PATCH or DELETE route, the kernel's `_method` read does not catch the exception either, so the kernel returns a JSON 500 (reasoned only).
  ```
  POST /form ctype=x-www-form-urlencodedx -> 500 text/html; charset=utf-8
  POST /form ctype=multipart/form-datax -> 500
  ```
- **Fix:** Match the media type exactly as `FormFeature.HasFormContentType` does (`MediaTypeHeaderValue.TryParse` and an equality check), or catch `InvalidOperationException` in `ReadAsync` and in the kernel and return 415 or 400.
- **Verdict:** CONFIRMED on a web route. The kernel `_method` path is PLAUSIBLE.

### 5. `ViteDevProxy` forwards the decoded path, so `%3F` and `%23` change the upstream URL

- **Where:** `src/LaraNet.Core/Web/Vite.cs:144` (`server + request.Path + query`).
- **Scenario:** In development with `public/hot` present, `GET /@fs/etc/passwd%3Fraw%3F%3F` reaches Vite as `/@fs/etc/passwd?raw??`. That is the shape of the CVE-2025-30208 `server.fs.deny` bypass on unpatched Vite. `HttpClient` also sends `Host: localhost:5173`, so Vite's `allowedHosts` check (its DNS-rebinding defence) never sees the real host. The proxy is a way past that check for anyone who can reach the app's port. The risk is limited to development, and to a `public/hot` file left in a deployment.
- **Fix:** Forward `raw.Path.ToUriComponent()` (or the raw target) without decoding it, and reject paths that contain `?` or `#` after decoding. Document that a `public/hot` file in production turns the proxy on.
- **Verdict:** PLAUSIBLE (reasoned from the code and Kestrel's decoding rules; no Vite server was run).

### 6. Behind a TLS-terminating proxy, `Redirect.Back` never uses the `Referer`

- **Where:** `src/LaraNet.Core/Web/Redirect.cs:98` (`uri.Scheme` must equal `raw.Scheme`).
- **Scenario:** Behind a proxy that terminates TLS (the deployment that the docs pair with `SecureCookies = Always`), the browser's `Referer` is `https://app/…` while `raw.Scheme` is `http`. The `Referer` is then always ignored, and `Back` falls back to `_previous.url`. After a validation failure on a form that was opened in another tab, or after an AJAX-loaded page, the browser goes back to the wrong page.
- **Fix:** Compare the scheme only when the request scheme can be trusted (`SecureCookies != Always`), or accept `https` when `SecureCookies == Always`, or honour forwarded headers.
- **Verdict:** PLAUSIBLE (reasoned).

---

## Nits

### 7. The generated code for JSON API routes is not byte-identical

The handoff claimed it was. Compared with `5e348cb`, `GeneratedRouteRegistry.g.cs` differs in 5 dispatchers: `DirectPublishingController_UpdateDraft` and `PostController_Store`, which are API actions, and the three new web actions. Each one gained an `if (FormBinding.IsWebForm(request)) { … } else { <old JSON code, indented one more level> }` branch (`src/LaraNet.Generators/RouteDispatcherGenerator.cs:1155-1202`). Behaviour on API routes is the same, because `IsWebForm` is false when `WebState` is null, and the allocation test still passes in Release. Every API action whose `IFormRequest` can be form-bound now carries one extra check per request and the form-binding code. The decision record does not claim byte-identity, so this is about the handoff wording only. **CONFIRMED** (diff of the generated output).

### 8. The `Sign` purpose can collide with the `Encrypt` purpose of another cookie name

`src/LaraNet.Core/Web/Cookies.cs:62,79` derives `Sign(name)` from purpose `name + ".signed"`, which is the same purpose as `Encrypt(name + ".signed")`. If an app encrypts a value for a cookie literally named `prefs.signed`, that ciphertext validates as the signature for `Sign("prefs")`. The scenario is contrived. The fix is to use `root.CreateProtector(name).CreateProtector("signed")`, or a separate root purpose for signing. **PLAUSIBLE.**

### 9. `KeysDirectory` stores the Data Protection keys unencrypted

`WebServiceCollectionExtensions.cs:28` calls `DataProtectionProvider.Create(DirectoryInfo)` without `ProtectKeysWith…`. On Linux the key XML is plaintext, so anyone who can read that directory can forge session cookies. The README should say so and recommend file permissions, or a certificate or KMS. **CONFIRMED** (from the API's documented behaviour, not run).

### 10. The decision record is inaccurate about the clock-skew tolerance

The decision record says the absolute timeout is "Twelve hours by default, with five minutes of clock-skew tolerance". In the code (`WebMiddleware.cs:124`) the 5-minute tolerance applies only to a `LastActivity` in the future. The absolute check is `age <= AbsoluteTimeout`, with no tolerance. Either reword the decision record or change the check. **CONFIRMED** (code reading).

---

## Checked and found sound

**Claims I verified**
- **Tests:** `dotnet test LaraNet.PoC.sln -c Release` passed, 399 of 399. The new tests are 60 browser test cases plus 1 allocation test, so the claim of 61 new tests holds.
- **Allocation:** `ApiRoutesPayNothingForWebRoutesInTheSameApp` passes in Release. API requests with web routes in the same app make no session store calls.
- **`Response.Utf8`:** the `BodyWriter.WriteAsync` fix is correct, and the Vite proxy test exercises it over a socket.

**CSRF**
- Every method except GET, HEAD, OPTIONS and TRACE is checked.
- The check runs after `_method` spoofing, so a spoofed PUT is checked as PUT.
- `_method` can only be PUT, PATCH or DELETE, so a POST can never become GET or HEAD. It only reaches web routes, and never when an API POST route matches.
- A repeated `_token` is ignored rather than trusted.
- `X-XSRF-TOKEN` must decrypt under the `XSRF-TOKEN` purpose.
- `FixedTimeEquals` is used; tokens have a fixed length, so the length short-circuit leaks nothing.
- A `_token` inside a JSON body is not read.
- A request with a token mismatch never reaches binding or the action.
- The `XSRF-TOKEN` cookie is read after the action, so it changes at login and logout.

**Cookies and session IDs**
- The session cookie is `HttpOnly`, `SameSite=Lax` and `Path=/`, has no `Domain`, and is `Secure` on HTTPS.
- `XSRF-TOKEN` is deliberately not `HttpOnly`.
- Each cookie name has its own Data Protection purpose under `LaraNet.Cookies.v1`.
- IDs are 256-bit CSPRNG values. `IsWellFormedId` keeps a malformed ID away from the store.
- Regeneration retires only an ID that was stored.

**PostgreSQL store**
- All SQL is parameterised, and the table name is validated.
- A load filters on `expires_at > now`, and a payload must carry its row's ID.

**Redirects**
- `IsLocalUrl` rejects `//`, `/\`, absolute URLs, control characters and whitespace.
- A `Referer` with a backslash, such as `http://host/\evil`, is normalised by `Uri` to `//evil` and then rejected.
- `Away` accepts only absolute http(s) URLs.
- `UrlGenerator` escapes template values and query values.

**Static files**
- `..`, encoded dot segments (Kestrel decodes them, and they are then rejected as hidden segments), `\`, NUL, `//` and hidden files are all rejected. The `GetFullPath` prefix check is correct.
- `.br` and `.gz` files are served only as variants of an original.
- Symlinks inside `public/` are followed. That is the deployer's choice, as with Laravel's `storage:link`.

**Upload limits**
- Chunked and oversized bodies return 413 (covered by the existing tests, on both hosts).
- After a form read fails, the faulted `FormFeature` task is cached, so the CSRF check returns the same 413 or 400.

**Isolation**
- `Request.Reset` clears `WebState` and `_realMethod`.
- My T6 probe sent four form POSTs on one keep-alive connection, alternating with spoofed PUTs and GETs. Each request saw only its own form (`a=v0…v3`), so the custom `IFormFeature` is not reused between requests.
- Every framework and sample static `Response` is frozen, so `WithCookie` clones it and never adds one user's `Set-Cookie` to a shared response.

**Error pages**
- Messages are HTML-encoded, and the 500 page never shows exception text.
- Only a fixed list of headers is copied onto an error page (`WWW-Authenticate`, `Retry-After`, `X-Correlation-Id`, `Allow`).
- API responses carry no `Set-Cookie`.

**API contract**
- An API form POST still gets 415 (`IsWebForm` is false without `WebState`).
- The unmatched API 404 is plain text unless the client accepts `text/html`.

**Sample app**
- `SessionAuthors.Attempt` compares the password in constant time, and `Login` regenerates the session.
- The draft pages reuse `DraftEditPolicy` and `PostPublication`.

---

## Verification

**2026-12-14, second pass, on the fixed uncommitted diff.** I reran each original probe unchanged. Kestrel ran on a socket, with the in-memory, cookie and PostgreSQL stores. I read every fix and probed the new code. I rebuilt the generated code from `5e348cb` and compared it with this diff's. I published a small app as Native AOT.

**Verdict: PASS.** All 10 findings are fixed and verified, and none regressed. There is 1 new finding, minor and limited to development.

**Release suite**
- `dotnet build LaraNet.PoC.sln -c Release`: 0 warnings, 0 errors.
- `dotnet test -c Release`: 417 of 417 passed.

**Probe program**
- `probe2` (new) covers the trusted proxy, `Redirect.Back` encoding and the Vite proxy. It sends raw request bytes, with a Python stub standing in for the Vite dev server.
- `aot` (new) has one generated controller action mapped on both an API route and a web route. It was published with `PublishAot=true`, using clang and lld from `nix shell`.
- Both sit next to the original probe in the scratchpad (`…/scratchpad/{probe,probe2,aot}`).

### Findings

| # | Status | Evidence |
|---|---|---|
| 1 Logout race re-creates the session | **VERIFIED** | Original T1 probe: in-memory store `me with the copied cookie after logout: 302`; PostgreSQL store `302` (was `200 user:1`). By reading the code, the PostgreSQL store now updates only (`UPDATE … WHERE id`, and 0 rows makes the save return null), and in-memory uses `TryUpdate`. Only a new or regenerated ID is inserted (`Session.Exists => !IsNew && RetiredIds is null`). A revoked save sends neither the session cookie nor `XSRF-TOKEN`, so a slow tab can no longer overwrite the cookie that logout set. Login regeneration races behave the same way: an in-flight request on the old ID updates 0 rows and gets no cookie. The cookie store still cannot revoke (T1 on the cookie store still gives `200 user:1`), which is its documented limit and not part of this finding |
| 2 Non-ASCII intended or previous URL gives a 500 | **VERIFIED** | Original T2 and T5 probes, cookie store: `POST /login -> 302 Location=/p/%C3%A9 set-cookie=yes`, `POST /login again -> 302`, and `422 form without Referer -> 302 Location=/p/%C3%A9` (all three were 500). Stored URLs are the raw target, and `Response.Redirect` percent-encodes non-ASCII characters, controls and spaces. **Open-redirect checks** (probe2, raw bytes): `Referer: http://localhost/%2F%2Fevil.com` → `Location: /%2F%2Fevil.com` and `/%5Cevil.com` → `Location: /%5Cevil.com`. Browsers do not decode these into an authority, so both stay paths on this site. `Referer: https://localhost//evil.com/x` → `Location: /` (rejected). `IsLocalUrl` still runs before any value from the request or session is redirected to, and still rejects `//`, `/\`, controls and whitespace (including the tab and newline characters browsers strip). Existing escapes are not encoded twice |
| 3 Cookie store overflow gives a 500 | **VERIFIED** | Original T4 probe, cookie store: `422 form with a 3000-char field -> 302` (was 500). By reading the code, the trimmer drops only `_old_input` (largest field first), `_previous.url`, `url.intended` and `errors`. `_token`, `_auth_id` and the application's own keys are never dropped: when those alone are too large, saving still throws, as documented. A long attacker-chosen query string, stored as `_previous.url`, is trimmed rather than causing a 500 |
| 4 Look-alike form content type gives a 500 | **VERIFIED** | Original T3 probe: `application/x-www-form-urlencodedx` and `multipart/form-datax` now get `302` (not a form, so the CSRF header check runs, then the 422 redirect); they were 500. The match is exact: the media type is followed by nothing, `;`, a space or a tab. `FormBinding.ReadAsync` and the kernel's `_method` read (`HttpKernel.cs:160`) now map `InvalidOperationException` to 400 |
| 5 Vite proxy forwards the decoded path | **VERIFIED** | probe2: `GET /@fs/etc/passwd%3Fraw%3F%3F` → 400, with nothing forwarded. `Host: attacker.example` (the DNS-rebinding case) → 404, not proxied. `Host: localhost` → 200, and the upstream log shows the path still encoded. A real query (`?raw??`, sent by the client itself) is forwarded as is, which is Vite's own concern. See new finding N1 for a gap in the allow-list |
| 6 `Back` behind a TLS proxy | **VERIFIED** | probe2, raw bytes. Without `TrustedProxies`: `X-Forwarded-Proto: https` from the peer → session cookie `secure=False`, and a hostile `X-Forwarded-Host: evil.com` with `Referer: https://evil.com/x` → `Location: /` (ignored). With `TrustedProxies = 127.0.0.1/32`: `secure=True`. Two header lines (`https`, then `http`) → the rightmost wins (`secure=False`), the value the nearest proxy added. A forwarded host is accepted only from a trusted peer, and only as host[:port] characters. Even then, `Back` uses only the `Referer`'s path, which must be local (`Location: /x`). IPv4-mapped IPv6 peers are mapped to IPv4 before the network check |
| 7 API dispatchers gained a form branch | **VERIFIED** | **PoC.App:** the generated registry from `5e348cb` is an exact subsequence of the new one. All 14 original dispatchers are unchanged byte for byte, and every insertion lands between members: the `__WebForm` twins, new web actions, required-member tables, DI and the module initializer. **Test project** (both trees built with `EmitCompilerGeneratedFiles=true`): after normalising the `FormRequiredMembers.F<n>_` index, 0 lines of the `5e348cb` output are removed or changed. The only raw differences are the documented index shift and inserted members. **Twins:** `RouteEndpoint` asks `WebFormDispatchers.ForWeb` only when `IsWeb`. One action mapped on both an API route and a web route (`aot` probe) gives API form → `415 Expected a JSON content type` and web form → `200`. Under Native AOT the publish had no IL2xxx or IL3xxx warnings and behaved the same, so the `Delegate.Method` lookup works under AOT. The IssueTracker sample builds from local packages that were not available here, so it was not compared |
| 8 `Sign` and `Encrypt` purposes collide | **VERIFIED** | `Cookies.cs:31,97`: signing protectors derive from `LaraNet.Cookies.v1.Signing` → name, and encryption from `LaraNet.Cookies.v1` → name. No cookie name can make the two chains equal. Covered by `SignedCookies_UseTheirOwnPurpose_NotAnotherCookiesEncryptionPurpose` |
| 9 `KeysDirectory` keys unencrypted | **VERIFIED** | The Core README's options table (line 653) now says the key files are not encrypted at rest, and recommends permissions or a provider that protects keys |
| 10 Skew tolerance misstated | **VERIFIED** | The decision record, line 33, now says the absolute timeout is checked with no tolerance and that the 5-minute tolerance applies only to the idle check. That matches `WebMiddleware.cs` |

### New findings

#### N1. The Vite proxy's host allow-list does not keep out network peers (minor, development only)

- **Where:** `src/LaraNet.Core/Web/Vite.cs`, `ViteDevProxy.IsAllowedHost`. It checks only the request's `Host` header and never the peer's address.
- **Scenario:** In development the app listens on all interfaces (`LaraNet listening on all interfaces`). Vite itself listens on localhost by default. Any machine on the network can send `GET /@fs/<path> HTTP/1.1` with `Host: localhost` to the app's port, and the proxy forwards the request to the Vite dev server. The fix does stop DNS rebinding from a browser, because a rebinding browser sends the attacker's hostname. It does not stop a direct client, which can send any `Host` it likes. Reproduced from a non-loopback source address (the machine's LAN address, redacted here to the documentation address 192.0.2.10):
  ```
  printf 'GET /@fs/etc/hostname HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n' | nc -s 192.0.2.10 192.0.2.10 5941
  HTTP/1.1 200 OK
  upstream: UPSTREAM GOT /@fs/etc/hostname host=127.0.0.1:5942
  ```
  How much this exposes depends on Vite's own `server.fs` rules. The proxy still lets other machines reach a dev server that was meant to be local only.
- **Fix:** By default, proxy only when `Connection.RemoteIpAddress` is a loopback address, as well as checking the host. Keep `ProxyAllowedHosts` for setups that deliberately serve other machines, such as a container, and document that it is not an access control.
- **Verdict:** CONFIRMED.

No other new defects were found in the revised session contract, the cookie-store trimmer, redirect encoding, trusted-proxy handling, the exact media-type matching or the `__WebForm` twin dispatch.

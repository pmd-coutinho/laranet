# M12 adversarial review: findings

This is an independent review of the uncommitted M12 work: broadcasting, the Reverb-compatible websocket server and
Inertia live props. The branch is `pmd-coutinho/m12-broadcast`, based on `main` at `328c147`. The review was done on
2026-12-15.

All paths are relative to `LaraNet.PoC/`. Line numbers refer to the working tree as reviewed.

**Method.** I read every new and changed file. Probes ran against two scratch copies of the tree, outside the
repository: a mutated copy for the differential and an untouched copy for the probes. The probes were:

- a C# probe program that starts `BroadcastServerHost` in-process;
- Node scripts using Node's built-in `WebSocket`;
- the pinned `pusher-js` 8.6.0;
- Laravel Reverb 1.15.0, started through `php artisan reverb:start` in a `nix shell nixpkgs#php84`, as `run.sh` does.

Redis probes used the `laranet-redis` container (database 9, a unique key prefix). `laranet-pg` was not touched.
Every dotnet run used `taskset -c 0-7,10-31`. Nothing in the worktree was edited except this file.

**Severity counts:** critical 0 · major 3 · minor 8 · nit 2.

---

## Major

### MAJ-1 · One failed scaling call leaves ghost subscriptions and ghost presence members, and drops the socket

**Where:**
- `src/LaraNet.Core/Broadcasting/Server/BroadcastServer.cs:209-216`: `HandleMessageAsync` catches only Pusher, JSON and format errors.
- `src/LaraNet.Core/Broadcasting/Server/ServerConnection.cs:260`: `RunAsync` catches only IO, disposal and invalid-operation errors.
- `BroadcastServer.cs:388-417`: `UnsubscribeAsync` and `UnsubscribeFromAllAsync` stop at the first exception.

**Reproduction 1: the store fails while a socket closes.** I used a probe scaling that wraps `LocalBroadcastScaling`.
Its `LeavePresenceAsync` throws `RedisConnectionException`, as a Redis or PostgreSQL outage does.

1. A socket subscribes to `presence-room` (signed), then to `pub-a`, `pub-b` and `pub-c`.
2. The store starts failing, and the socket closes normally.

```
before close: presence-room=1, pub-c=1, pub-b=1, pub-a=1
Closing a connection failed: StackExchange.Redis.RedisConnectionException: simulated outage
after close: pub-c=1, pub-b=1, pub-a=1        <- the closed connection is still subscribed locally
presence store still has: 1 entries           <- ghost presence member in the shared store
diag: ... LocalConnectionCount=0              <- yet the connection is unregistered
```

**Reproduction 2: publishing fails.** The probe scaling is distributed, and its `PublishAsync` throws. A member of
`private-chat` sends a `client-*` event. The socket is aborted with 1006, and a ping afterwards fails with
`WebSocketException ... 'Aborted'`.

**Actual:**
- `UnsubscribeFromAllAsync` loops over the channels and awaits `LeavePresenceAsync` and `DispatchAsync`.
  The first exception ends the loop. Every later channel keeps a `ChannelSubscription` for a dead connection:
  - memory leaks;
  - `GET /apps/{id}/channels` and `/connections` report wrong counts on a single node;
  - the `ServerConnection` is never collected.
- The presence row stays in Redis or PostgreSQL until the node itself dies or stops. Every other node and client
  sees the user as present indefinitely.
- A store error raised from a message handler escapes `HandleMessageAsync`. That covers publish, join and leave.
  The connection is dropped without a close frame. During an outage, every client that whispers or joins a presence
  channel is disconnected. pusher-js then reconnects, joins again and is disconnected again.

**Expected (Reverb):** `Server::message` catches `Throwable` and answers `pusher:error` 4200, and the connection
stays open. `Server::close` always unsubscribes locally (`ChannelManager::unsubscribeFromAll`).

**Fix:**
- In `UnsubscribeFromAllAsync`, remove every local subscription first, unconditionally.
- Then do the shared-store work per channel, inside `try/catch`, and log failures.
- Keep the failed presence leaves in a retry list, and replay it on the next heartbeat.
- In `HandleMessageAsync`, catch any non-cancellation exception after the Pusher one, log it and send 4200, as
  Reverb does.

**Verdict:** CONFIRMED.

### MAJ-2 · A live node whose heartbeat lapses is reaped, and loses its presence members and counts for good

**Where:**
- `src/LaraNet.Broadcasting.Redis/RedisBroadcastScaling.cs:176-177` (`HeartbeatAsync` only does `ZADD`) and `:183-237` (reaper).
- `src/LaraNet.Broadcasting.PostgreSql/PostgresBroadcastScaling.cs:318-329` and `:331-396`, which have the same shape.

**Reproduction (Redis, probe `zombie`):** both nodes have a 2 s TTL. Node A beats every 6 s, which simulates a missed
heartbeat: a Redis partition on A, a long GC pause or a VM pause. Node B beats every 0.5 s. User 1 is on A and user 2
is on B, both in `presence-room`.

```
t=0 users via B: {"users":[{"id":"1"},{"id":"2"}]}
t=4 users via B: {"users":[{"id":"2"}]}; A socket state=Open
B's client got: member_removed {"user_id":"1"}
A's client got: member_added 2 | member_removed {"user_id":"1"}      <- told it left, though it did not
t=9 (A has beaten again) users via B: {"users":[{"id":"2"}]}; connections: {"connections":1}   <- still missing
B's client after A's socket really leaves: member_removed 1 | member_removed 1                 <- duplicate
```

**Actual:** the reaper deletes a node's presence rows, channel counts and connection counts. A node that comes back
simply `ZADD`s itself again and never re-registers its state. Its connected users stay out of every member list for
the life of the process. The HTTP API undercounts channels and connections. `AdjustScript` deletes counters that
drop to 0 or below, so the drift is permanent. Every client of the user also gets two `member_removed` events.

With the defaults (5 s beat, 15 s TTL), any Redis or PostgreSQL interruption longer than about 15 s on one node is
enough: a reconnect, a failover or a network blip. The roadmap requires that presence membership stays correct
when a node dies, and this is the case it cannot tell apart from one.

**Expected:** a node that is still alive keeps or restores its membership. Reverb keeps presence in each node's
memory, so it has no reaper and no such loss.

**Fix:**
- Make the heartbeat detect that its node was reaped. In Redis, `ZADD ... GT/CH` returns 1 when the member was
  absent. In PostgreSQL, the upsert returns `xmax = 0`.
- When that happens, re-register every local presence subscription and its counters from the server's in-memory
  channels, and broadcast `member_added` for the users that were removed.
- Alternatively, give each node incarnation a fencing token, so that a reaped node refuses to serve until it has
  re-registered.
- Test it: stall one node's heartbeat past the TTL and assert the member list afterwards.

**Verdict:** CONFIRMED for Redis. PLAUSIBLE for PostgreSQL: the code has the same shape, but I did not run it there.

### MAJ-3 · `max_connections` can be exceeded under concurrent opens

**Where:** `src/LaraNet.Core/Broadcasting/Server/BroadcastServer.cs:116-128`. `registry.Count >= max` is checked,
and `registry[connection.Id] = connection` runs later, without any atomicity between them. `Open` runs concurrently
on Kestrel threads.

**Reproduction (probe `maxconn`):** one app with `MaxConnections = 10`, and 200 `ClientWebSocket` connects started
at once.

```
MaxConnections=10, 200 concurrent opens: established=31 refused=169 LocalConnectionCount=31
```

**Actual:** 31 connections are admitted, three times the quota. This is the reconnect-storm case the quota exists
for.

**Expected (Reverb):** `ensureWithinConnectionLimit` runs on Reverb's single event-loop thread, so it is exact.

**Fix:** reserve a slot atomically before registering:
- keep a per-app `int` counter;
- `Interlocked.Increment` it, and roll it back if the result is over the limit;
- `Interlocked.Decrement` it in `CloseAsync`.

Alternatively, take a per-app lock around the check and the add.

**Verdict:** CONFIRMED.

---

## Minor

### MIN-1 · A channel rule that returns falsy member info authorizes; Laravel denies it

**Where:**
- `src/LaraNet.Core/Broadcasting/ChannelAuthorization.cs:35-38`: `Member<T>` and `Member(JsonNode)` allow any non-null value.
- `src/LaraNet.Generators/Broadcasting/BroadcastChannelGenerator.cs:273`: generated rules wrap any non-bool return in `Member<T>`.
- The class's own doc at `ChannelAuthorization.cs:13` says only "a truthy value" allows.

**Reproduction (probe `falsy`):**

```
Member(new JsonObject()) -> allowed=True
Member("")               -> allowed=True
Member(0)                -> allowed=True
```

**Expected (Laravel `Broadcaster::verifyUserCanAccessChannel`):**

```php
if ($result === false) { throw new AccessDeniedHttpException; }
elseif ($result) { return $this->validAuthenticationResponse($request, $result); }
// a falsy non-false result falls through to the next rule, and finally 403
```

`[]`, `""`, `0` and `"0"` deny. A rule ported from PHP, such as
`return $user->inRoom($id) ? ['id' => ..., 'name' => ...] : [];`, becomes a `Join` that returns an empty
`JsonObject` or record. That fails open: the response is 200 with a valid signature and `channel_data`.

**Fix:** treat PHP-falsy member info as `Pass`. The truthiness helper `IsTruthy` already exists in
`BroadcastingAuthRoutes`. Apply it in `AuthorizeAsync`, after serializing `Info`, or in `Member`. Add a test per
falsy value.

**Verdict:** CONFIRMED.

### MIN-2 · Client events are relayed on public channels with an unverified `user_id`, and the docs disagree with each other

**Where:**
- `BroadcastServer.cs:425-457`: the channel type is not checked.
- `BroadcastServer.cs:268-271`: the `channel_data` of a public subscription is stored without verification, and its
  `user_id` is copied into relayed client events at `:453-454`.
- `docs/broadcasting/differences.md:32` says "Client events on a public channel are dropped silently".
  `docs/broadcasting/protocol.md:166` says they are relayed.

**Reproduction (`spoof.mjs`):** a subscribes to `public` with `channel_data` `{"user_id":"admin"}`, and b
subscribes to `public`. a sends `client-msg`. Reverb 1.15.0 and LaraNet print the same frame:

```
b < {"event":"client-msg","channel":"public","data":{"text":"hi"},"user_id":"admin"}
```

**Actual vs expected:**
- LaraNet matches Reverb.
- The roadmap's protocol item says client events are allowed "on private and presence channels". The Pusher
  protocol rejects them on public channels.
- In `members` mode, `user_id` is meant to be "the authenticated user_id" (Reverb's own comment in
  `ClientEvent::handle`). On a public channel it is whatever the client claims.
- The differential's `clientEvents` scenario cannot observe this: only the sender is subscribed to `public`
  (`conformance/broadcast/differential.mjs:114`). So the "dropped silently" sentence went unnoticed.

**Fix:**
- Either reject `client-*` on non-private channels (Pusher behaviour), recording it as a D-difference, or keep
  Reverb parity.
- In either case, ignore `channel_data` on public subscriptions, so that `user_id` is never forged.
- Correct `differences.md:32`.
- Add a second subscriber to the public step of the differential.

**Verdict:** CONFIRMED (both servers).

### MIN-3 · D4: closing with 4301 makes pusher-js give up permanently, while Reverb's clients reconnect

**Where:**
- `BroadcastServer.cs:182-185` (`from.Close(4301, ...)`);
- `docs/broadcasting/differences.md:20`;
- `conformance/broadcast/expected-differences.json` (`rateLimitTerminate`).

**Reproduction (`pjs.cjs`):** the pinned pusher-js 8.6.0 connects to app `none-key`
(`rate_limiting.max_attempts = 2`, `terminate_on_limit`) and sends 4 pings.

```
LaraNet: connecting -> connected -> disconnected ... final disconnected
Reverb:  connecting -> connected -> connecting -> connected ... final connected
```

**Actual:** pusher-js's `getCloseAction` maps close codes of 4300 and above to `refused`, which calls
`disconnect()` and never retries (`pusher-js/dist/node/pusher.js:7915-7939`, `:8802`). Reverb drops TCP, so the
client sees 1006, which maps to null and a retry after 1 s.

The rationale of D4, "the client learns why", misses that its effect is to kill realtime in that tab until the
page reloads. The Pusher protocol sends 4301 as an error message, not as a close code.

D1 does not have this problem. 4001, 4004 and 4009 arrive as `pusher:error` during the handshake, which pusher-js
already treats as `refused` on both servers. D3 is harmless too: 1000 and 1006 both retry.

**Fix:** keep the 4301 `pusher:error`, but close with a code pusher-js retries:
- 4100–4199 (back-off) fits rate limiting;
- 1008 also works.

Update D4's text.

**Verdict:** CONFIRMED.

### MIN-4 · The reaper races concurrent joins and leaves, causing ghost members or false `member_removed` events

**Where:**
- `RedisBroadcastScaling.cs:209-229`: `HGETALL`, then `HDEL`, then "remaining" computed from the stale snapshot,
  outside a script.
- `PostgresBroadcastScaling.cs:365-396`: the reaper does not take the per-channel advisory lock that join and leave
  use (`:183`, `:207`).

**Scenario 1 (ghost member).** User U is on dead node X and on live node Y.
1. The reaper reads the hash, which contains `X|s1:U` and `Y|s2:U`.
2. Y's leave script removes `Y|s2`. It sees `X|s1` still present and returns 0, so Y sends no `member_removed`.
3. The reaper deletes `X|s1`. Its stale "remaining" set still holds `Y|s2:U`, so it reports no orphan.

U is gone from the store, but nobody announced it: every client keeps U in its list.

PostgreSQL has the same race under READ COMMITTED. Each transaction sees the other's row as not yet deleted.

**Scenario 2 (false removal).** U joins on Y while the reaper runs. The join sees the X row, so `present` is true and
Y sends no `member_added`. The reaper's `NOT EXISTS` does not see Y's uncommitted row, so it announces
`member_removed` for U, who is present.

**Fix:**
- Redis: do the per-channel removal and the orphan decision in one Lua script per (app, channel).
- PostgreSQL: take `pg_advisory_xact_lock(hashtext(app||'\n'||channel))` for each affected channel, in sorted order,
  before deleting.

**Verdict:** PLAUSIBLE. The windows are milliseconds wide, and I did not force the interleaving.

### MIN-5 · Conformance gaps: the differential never sends a tampered body, and two scenarios cannot observe what they claim to

**Where:** `conformance/broadcast/differential.mjs:96-101` always signs the real `body_md5`. No test sends a body
that differs from the signed `body_md5` (`grep md5 tests/LaraNet.Tests/Broadcasting` finds nothing).

**Reproduction (mutations, each run against my own fresh Reverb 1.15.0 transcript):**

| Mutation (scratch copy) | Undocumented differences |
|---|---|
| M1: change `4009` "not a member" to `4008` | 1, caught |
| M2: answer `POST /events` with 202 instead of 200 | 6, caught |
| M3: `Verify()` never throws (private and presence auth bypass) | 3, caught |
| M4: ignore `socket_id` (`toOthers`) in `POST /events` | 6, caught |
| M5: sign with the **client's** `body_md5` instead of `md5(body)` | **0, not caught** |
| M6: never broadcast `member_removed` | 6, caught |
| M7: no timestamp window | 14, caught |

With M5, anyone who captures one signed request can replay it with an arbitrary body for 600 s. The real code
recomputes `body_md5` correctly (`BroadcastServer.Http.cs:191-195`, matching Reverb's `verifySignature`). The point
is that neither the differential nor the unit tests would catch a regression.

The public-channel whisper step (MIN-2) is the other blind spot.

**Fix:** add an `api()` option that changes the body after signing, and expect 401 on both servers. Add a second
subscriber to the `public` whisper step.

**Verdict:** CONFIRMED.

### MIN-6 · The Playwright "tab that saved is skipped (toOthers)" assertion cannot fail

**Where:** `tests/browser-m12/specs/live.spec.ts:139` and `src/PoC.App/resources/js/Pages/Posts/Edit.vue`
(`changedElsewhere`, `save()`).

**Reasoning:**
- In the saving tab, `onSuccess` sets `loaded` to the saved values, and the redirect gives `props.post` the same
  values.
- If `toOthers` were broken, `DraftSaved` would reach that tab and reload `post`, again with the same values.
- Either way `.changed` ends up hidden, and `toHaveCount(0)` auto-waits until it is.

So the suite does not prove that Inertia's `X-Socket-Id` reaches `ToOthers` in a browser. Cross-browser updates and
denials are asserted, and they run in both CSR and SSR (`scripts/run-m12-browser.sh`, `MODES`). That part is sound.

**Fix:** in the saving tab, assert that no `X-Inertia-Partial-Data: post` request was made, using the
`partialReloads` helper the file already has. Also assert that the PUT carried an `X-Socket-Id` header.

**Verdict:** PLAUSIBLE. This is from reading the code; I did not run the suite.

### MIN-7 · Queued broadcasts: an in-memory queue instead of M5, a false doc comment, and unbounded waits when full

**Where:**
- `src/LaraNet.Core/Broadcasting/BroadcastQueue.cs:23-26` says "the PoC broadcasts from its M5 outbox worker".
  It does not: the publish and update actions in `InertiaControllers.cs` call `broadcasts.Event(...)`, which puts
  the event on the in-memory queue.
- `BroadcastQueue.cs:36,42`: `FullMode.Wait`.
- `BroadcastManager.cs:319`: `GetAwaiter()` calls `SendAsync()` with no token.

**Judgment:**
- The deviation from "queued broadcasts go through the M5 background worker" is acceptable for the PoC on one node.
  The broadcast follows the commit. A crash also kills the in-process websocket server, so clients reconnect, and
  Inertia's live transport reloads props on reconnect (`@inertiajs/core` `onStatusChange`, "reconnected").
- On several nodes it is not acceptable as is. A crash of node A loses A's queued events, but clients on node B do
  not reconnect, so they silently miss those updates. Plain Echo listeners, outside live props, never recover the
  event.
- When the broadcaster is slow, for example Redis down with StackExchange.Redis backlogging every publish until its
  5 s timeout, the 10,000-slot queue fills. Every later `await broadcasts.Event(...)` in a request then blocks with
  no timeout or cancellation.

**Fix:**
- Correct the doc comment.
- For the PoC, broadcast `PostPublished` from the M5 outbox worker, as the roadmap asked and the comment claims.
  Durability then comes for free.
- Pass `request.Aborted` through `PendingBroadcast`.
- Consider `FullMode.DropWrite` with a log entry, since a broadcast is best effort.

**Verdict:** CONFIRMED for the documentation and the deviation. PLAUSIBLE for the blocking on a full queue; I did
not fill the queue.

### MIN-8 · `GET /apps/{id}/channels` is quadratic in the number of channels

**Where:** `BroadcastServer.Http.cs:421-436` calls `InfoAsync` once per channel (`:433`), and `InfoAsync` calls
`SubscriptionCountsAsync` again (`:493`). On Redis that is `ZRANGEBYSCORE` plus one `HGETALL` per live node, of the
whole channel hash, for every channel. With presence and `info=user_count`, each channel also triggers a full
presence `HGETALL`.

**Scenario:** with 5,000 occupied channels on 3 nodes, one signed `GET /channels` makes about 15,000 `HGETALL`s of
5,000-field hashes. Reverb walks the channels once.

**Fix:** compute the counts once in `ChannelsAsync` and pass them to `InfoAsync`.

**Verdict:** PLAUSIBLE. This is from reading the code; I did not measure it. Only callers who can sign requests can
trigger it.

---

## Nits

### NIT-1 · `[Can]` on a model with no registered policy answers 500, not 403

`BroadcastChannelGenerator.cs:232` resolves the policy with `GetRequiredService<IResourcePolicy<...>>`. A missing
policy throws, and `/broadcasting/auth` returns 500. It fails closed, so this is not a bypass. Laravel's gate denies
an ability without a policy (403). Fix: use `GetService` and return `Deny` when it is null, or report a generator
diagnostic. **Verdict:** PLAUSIBLE. This is from reading the code; I did not run it.

### NIT-2 · Two gaps between the roadmap's scope and the build

- The roadmap asks that "the post list and a post's page update live when a post is published or edited". What was
  built:
  - a new `/inertia/live` page (`InertiaLiveController.cs:27-28`);
  - the author's editor (`InertiaControllers.cs:209`).

  The existing `/inertia/posts` list and the public post page are not live.
- The AOT proof (`tests/LaraNet.Broadcasting.AotProof`) does not exercise `/broadcasting/auth`, the generated channel
  rules or live props.

**Verdict:** CONFIRMED.

---

## Checked and found sound

**Channel signatures:**
- `socket_id:channel[:channel_data]` is signed with HMAC-SHA256 (`BroadcastSignatures.cs`). The part after the first
  colon is compared with `CryptographicOperations.FixedTimeEquals` (`BroadcastServer.cs:338-346`), as in Reverb's
  `hash_equals(..., Str::after($auth, ':'))`.
- An auth signed for another channel or another socket fails: the socket id comes from the connection, not the
  client. The differential's `privateChannel` scenario and mutation M3 confirm it.
- Presence `channel_data` is part of the signed string, so it cannot be changed. `/broadcasting/auth` checks the
  `socket_id` format with `\A\d+\.\d+\z` and the channel name as pusher-php-server does, after authorization, as
  Laravel does.

**Encrypted channels:**
- The per-channel key is `SHA256(channel ‖ master key)`, as in pusher-php-server.
- Each event gets a fresh random 24-byte nonce (`BroadcastPayload.Encrypt`).
- The master key never leaves the server: only the per-channel `shared_secret` goes to users the rule authorized.
- The server relays ciphertext only.
- The secretbox test checks the output against libsodium.

**`/broadcasting/auth`:**
- It sits in the web group: session, CSRF (419) and user (403 for guests), as Playwright asserts.
- A missing user, a public channel, an unmatched rule or `false` give 403.
- Generated rules return `Deny` for an unparsable `{id:int}` or a missing model, check `[Can]` before `Join`, and
  check the user type.

**HTTP API:**
- The signature covers the method, the path and the sorted query, with `body_md5` recomputed from the body.
- The comparison is constant-time.
- The ±600 s timestamp window matches Reverb 1.15.0's `verifySignatureTimestamp` (mutation M7 is caught).
- The body is bounded at 10,000 bytes (413).
- Replay within the window is possible, as with Pusher and Reverb: the protocol has no nonce.

**`X-Socket-Id` and `toOthers`:**
- `POST /events` honours `socket_id` (mutation M4 is caught).
- `@inertiajs/core` 3.11 adds `X-Socket-Id` to same-origin requests from Echo's socket id.
- `PendingBroadcast.ToOthers` reads it.

**Live props, against `inertia-laravel` 3.8.0 (`HasLiveUpdates`, `ResponseFactory::broadcastProps`, `PropsResolver::resolveBroadcastProps`):**
- The listener grouping, the prefix stripping and the channel types match.
- Merge props are rejected, as in Laravel.
- A string channel is treated as public.
- Rescued props are left out of `__inertia.props`.
- The PoC's `latest` envelope on the public `posts` channel carries only published posts.
- Per-user props (`drafts`, `post`) are only reloaded, never pushed, and they travel on per-author private channels
  whose rule checks `user.Id == author`.
- `BroadcastPropsAsync` runs in a detached request, so no session or user data reaches a shared channel.

**Frames:**
- An unmasked client frame or one with RSV bits gets 1002, and so do bad opcodes, a fragmented control frame, a
  control frame over 125 bytes and a continuation out of order.
- The size limit is checked from the header before any payload is buffered (1009).
- Invalid UTF-8 in a complete text message, or in a close reason, closes the socket.
- No extension is negotiated, so there is no permessage-deflate and no compression bomb.
- An abrupt disconnect mid-frame ends the read loop and returns the pooled buffer.

**Slow consumer (probe `slow`):**
- A raw TCP client that never reads was sent 2,000 events of 8 KB.
- It was closed as over capacity (4100), and its queue was dropped.
- The heap went from 291 KiB to about 6.3 MiB while it was being filled, then back to 382 KiB after the close.

**`client-*` flood (probe `flood`):**
- A member sent 20,000 client events of 4 KB in 2.5 s to a member that had stopped reading.
- The paused receiver was disconnected with 4100, and the sender stayed connected.
- The heap after the run was 1.7 MiB.
- Rate limiting is off by default, as in Reverb.

**10,000 idle connections:** this was a rough measurement, not a benchmark. The probe server ran in its own process.
With 10,000 open sockets the heap was 179 MiB and RSS 282 MiB. That is about 18 KiB of heap per idle connection, and
it stayed flat over the 20 s hold.

**Lifecycle:**
- Activity, ping and pong follow Reverb's `isActive`/`isStale`, and pruning answers 4201 and unregisters at once.
- A half-open socket is pruned after `ping_interval` twice.
- Shutdown sends 1001, waits, then aborts the remaining sockets and leaves the cluster.
- The broadcast queue worker stops before the server (reverse registration order), so it drains into a live server.

**Multiple nodes, apart from MAJ-2 and MIN-4:**
- Each node publishes once and delivers only what it reads from the pub/sub channel, so nothing is delivered twice.
- Order per publisher is kept: the multiplexer for Redis, sequential awaits and in-order `@id` loading for
  PostgreSQL.
- Pub/sub messages published during a disconnect are lost, as with Reverb's Redis.
- The `presence` join and leave Lua scripts and the PostgreSQL advisory-locked transactions are atomic with respect
  to each other.

**The differential is real:**
- I reran it against Reverb 1.15.0 and against a JIT build of the proof host. Both transcripts are byte-identical to
  the recorded `conformance/broadcast/recorded/{reverb,laranet}.json`.
- The result was 17 scenarios, 181 Reverb lines, 7 documented and 0 undocumented differences.
- `compare.mjs` diffs each frame, close code and HTTP status, content type and body line by line, and fails on
  anything not listed. Six of seven mutations were caught (MIN-5).

**AOT:**
- `dotnet publish -r linux-x64` of the proof app, with clang from `nix shell`, gave 0 warnings, with
  `TreatWarningsAsErrors` on.
- The native binary prints "M12 AOT proof passed".
- The differential against the native binary in `serve` mode also gave 0 undocumented differences.

**Documented differences:**
- **D1** (close 4001, 4004 and 4009 after the error): sound. pusher-js already refuses on the handshake error, so
  clients behave the same.
- **D2** (frames to different sockets may reorder): sound. Order per socket and per channel is kept, and
  `compare.mjs` accepts only swaps across sockets.
- **D3** (terminate closes with 1000): sound. pusher-js retries on 1000 and on 1006 alike.
- **D4**: see MIN-3.
- **Sorted channel list:** sound, and needed across nodes.
- **Auth 400 instead of 500:** sound.
- **Public channel 403:** sound. Echo never asks for auth on a public channel.
- **Literal dots in patterns:** sound and safer. Laravel's unescaped `.` matching any character is an accident.
- **Presence member limit of 100:** a deliberate bound. It is listed in the table.

## Verification 1

This pass checks the fixes for the 13 findings above, on the uncommitted tree as of 2026-12-15 ~14:25. It also
attacks the new designs. All probes and scratch copies live outside the repository. The one exception, an
accident in the worktree's `node_modules`, is described under "Process note" at the end.

**Verdict: every finding is fixed (or documented, for NIT-2). Nothing new is major or critical. There are three new
minor findings and two new nits, listed at the end.**

### The 13 findings

| Finding | Status | How it was verified |
|---|---|---|
| MAJ-1 | Fixed | **Ghost probe:** the store failed while the socket closed. Afterwards no local subscriptions were left, the connection count was 0 and one leave was waiting for a retry. After the retry the store held 0 rows. **Publish-fail probe:** the socket gets Reverb's own `4200 Invalid message format` and stays open; its next ping gets a pong. |
| MAJ-2 | Fixed | **Zombie probe** on `laranet-redis` (db 9, my own prefix, cleaned up). Node A beats every 6 s with a 2 s TTL. When reaped, it announces `member_removed` once. At its next beat it restores: the users were `[2,1]` again and the connection count was 3, with `member_added` once per user, not once per socket (user 1 had two sockets). There were no duplicate announcements. |
| MAJ-3 | Fixed | 200 concurrent opens with a limit of 10 admitted exactly 10 and refused 190. After those 10 closed, the next 30 opens admitted exactly 10. **Slot leaks:** none, after 50 origin refusals (4009), 50 sockets reset right after the upgrade (half of them mid-frame) and 20 handshakes left stuck. Then 5 opens succeeded and the 6th got 4004. The slot is taken only after the upgrade, so a failed or stuck handshake never holds one. |
| MIN-1 | Fixed | `{}`, `[]`, `""`, `"0"`, `0` and `0.0` deny. Real member info allows. See NIT-5 for `Member(new EmptyRecord())` through the public `AuthorizeAsync`. |
| MIN-2 | Fixed | The forged `user_id` is gone from the public whisper (probe, and differential D5). `differences.md` now agrees with itself (lines 21 and 36). |
| MIN-3 | Fixed | My `pusher-js` 8.6.0 probe against the fixed host went `connected -> connecting -> connected` about 1 s after the termination. |
| MIN-4 | Fixed, with caveats | Without the reaper's channel locks, the PostgreSQL test fails in most iterations, so its negative control is real. Redis runs the whole removal as one Lua script, so no interleaving is possible. The caveats are V1-MIN-11 (a timing-sensitive test) and V1-NIT-3 (a deadlock with the restore). |
| MIN-5 | Fixed | See the differential section below. |
| MIN-6 | Fixed | I made `BroadcastManager.Socket()` return null (toOthers broken) in a scratch copy. `-g "editor of a draft"` then fails on `the saving tab must not reload the post it just saved` (`live.spec.ts:152`). |
| MIN-7 | Fixed | One enqueue on a full queue returns after 1,021 ms (`Dropped=1`), and 200 concurrent enqueues all return after about 1,004 ms. A request thread waits at most `QueueFullWait` (1 s by default, configurable). The doc comment is now true, and there is a startup warning. |
| MIN-8 | Fixed | The counts are read once per list. The negative control fails without the fix. |
| NIT-1 | Fixed | `GetService` plus a deny when no policy is registered. The negative control (the old generator file) fails. |
| NIT-2 | Documented | The decision record covers both gaps (lines 155–160). |

### Reruns

- **Full suite** (`taskset -c 0-7,10-31`, Release, 2,593 tests, nothing aborted in any run):
  - **Run 1** (the implementer's tree as delivered): **1 failure.** `MIN4_..._exactly_once(kind: "postgres")` failed with "presence-race-57: the reaper announced 1 departures, the join 0 arrivals". See V1-MIN-11.
  - **Run 2:** 5 Node-dependent failures that I caused. See "Process note".
  - **Run 3** (after repairing that): **2,593/2,593.**
  - The MIN-4 test alone passed 6 times out of 6.
- **Differential** (`run.sh`, from a scratch copy): **17 scenarios, 185 Reverb lines, 8 documented differences, 0 undocumented.**
  - The fresh Reverb 1.15.0 transcript and the LaraNet one are byte-identical to the committed `recorded/` files.
  - Against the Native AOT binary (`LARANET_HOST`): also 0 undocumented.
- **`self-test.sh`:** the control passes and M1–M7 are all caught.
  - M5 (the client's `body_md5`) gives 16 undocumented differences. It was not caught before the fixes.
- **My own mutations,** independent of theirs, rerun on the fixed tree with the full scenario set:
  - control: 0 undocumented differences;
  - the seven mutations: M1 1, M2 6, M3 3, M4 6, M5 16, M6 6 and M7 14 undocumented differences. All are caught.
- **Negative controls,** reproduced with my own reverts in a scratch copy. Each revert is a one-to-four-line change:
  - MAJ3: 1 failed.
  - MAJ2: 2 failed (both `A_paused_node_restores...` variants).
  - MIN1: 8 failed.
  - MIN2: 1 failed.
  - MIN3: 1 failed, with `{"reconnected":false,"errors":[4301,...]}`.
  - MIN8: 1 failed.
  - NIT1: 1 failed.
  - MAJ1: my revert removed only the retry, and 3 of 5 failed. The other two tests guard the 4200 catch and the rollback, which I left in place. The implementer's fuller revert fails all 5.
  - MIN4 on PostgreSQL, without the channel locks: it fails in most iterations.

  So the controls really fail without the fixes.
- **Playwright** (`scripts/run-m12-browser.sh`, from a scratch copy): **CSR 5/5 and SSR 5/5.**
- **AOT:** both proofs publish with clang from nix with no warnings:
  - `LaraNet.Broadcasting.AotProof` prints "M12 AOT proof passed";
  - `LaraNet.Inertia.AotProof` prints "OK: ...".

### D4 and D5

- **D4 is right.** After the connection is up, pusher-js handles a `pusher:error` with code 4301 by emitting `error` only. Then the 4100 close maps to `backoff` and it reconnects after 1 s. That matches what a Reverb client does after its 1006, and the client also learns why. 4301 as the close code would map to `refused` and stop reconnecting.
- **D5 is right.** pusher-js and Echo never send `channel_data` on a public channel. Echo offers `whisper` only on private and presence channels. So ignoring unsigned `channel_data` breaks no legitimate client and removes a spoofing vector. It is documented in `differences.md:21`, the protocol doc, and as an expected difference in the differential.

### Attacks on the new designs

| Question | Result |
|---|---|
| Can a MAJ-1 retry re-leave a member who re-joined on **another socket or node**? | No. Leaves are keyed by socket id. |
| Same question for the **same socket**? | **Yes. See V1-MIN-9.** |
| Is the retry list bounded? | Yes. `MaxPendingRetries` is 100,000 and the oldest entry is dropped and logged. 200 failed leaves gave 200 pending, still 200 after a failed round, and 0 once the store came back. A dropped leave leaves a ghost member, which is acceptable at that scale. |
| Does a retried announcement check that it is still true? | `member_added` does, through `stillWanted`. `member_removed` does not: **V1-MIN-10.** |
| Does the failed-join rollback race a concurrent leave? | It passes `userId: null`, so it never announces. That is correct, because the failed join never announced either. Its own retry has the V1-MIN-9 race. |
| Does the MAJ-2 restore race the reaper running again? | It is safe. The reaper checks the node again atomically before removing it (Redis: a `ZSCORE` check inside the Lua script; PostgreSQL: `DELETE ... AND expires_at <= now()` under the node row lock). A node that has beaten is never removed, and a heartbeat that comes after a reap is told so. |
| Are the restore's announcements exact? | Per user they are exact (one `member_added` per user, none for users present elsewhere). One duplicate `member_removed` is possible: V1-NIT-4. |
| Split brain (two nodes claiming the same socket ids)? | Node ids are random per process unless configured. Two nodes configured with the same `NodeId` would corrupt each other's state, as before. That is a configuration error and is out of scope. |
| Clock skew? | PostgreSQL uses the database's `now()` for both sides, so it is immune. Redis compares the node's clock plus the TTL with the reaper's clock. With skew larger than the TTL (15 s by default), the slow node is reaped on every reaper cycle and restored on every heartbeat, so clients see `member_removed`/`member_added` flapping. Before the fixes those members were lost for good. The limitation is not documented, so it is folded into V1-NIT-3's doc fix. |
| Is the MAJ-3 slot released on a failed handshake, a timeout or an exception? | The slot is taken only after the upgrade, in the synchronous `Open`. The origin-refused path releases it. Everything after `Registered = true` is covered by `CloseAsync` (which runs once). The 4004 path never took a slot. My probe found no leak. |
| MIN-4 deadlocks? | Redis Lua cannot deadlock. PostgreSQL joins and leaves take one channel lock, and the restore and `LeaveCluster` take theirs sorted. **The reaper, though, sorts only within each dead node: V1-NIT-3.** |
| Does a MIN-7 request block for long? | At most `QueueFullWait` (1 s). |

### New findings

#### V1-MIN-9 · The MAJ-1 leave retry can delete the store row of a socket that subscribes again while the retry runs

**Where:** `BroadcastServer.Resilience.cs:143`. The retry checks `IsSubscribedLocally` and then calls `LeavePresenceAsync`. A join whose
store write has landed but whose local add is still pending (one store round trip) passes the check. The Redis
`LeaveScript` deletes the field by socket id, so it deletes the new row. `BroadcastServer.cs:308` (the failed-join
rollback) goes through the same retry.

**Reproduction** (probe `retryrace`, deterministic; `FaultyScaling` delays the join's reply after the write):
1. Users 1 (a) and 2 (b) are on `presence-room`.
2. The store is down while a unsubscribes, so the leave goes to the retry list. The store comes back.
3. a subscribes again. While its join reply is in flight, `RetryPendingAsync` runs.

**Actual:** a is subscribed locally, but the store holds only `[2]`. b received `member_removed {"user_id":"1"}`.
The re-join announced nothing, because the stale row was still there when it joined. When a finally leaves, nothing
is announced, because the row is gone. Other nodes' new subscribers never see user 1.

**Expected:** the retry leaves only the subscription it was created for.

**Fix:** fence the retry on the subscription's identity. For example, the leave passes the entry's `at` (or its
`seq`) and the Lua script and the SQL delete only that exact entry. Alternatively, mark the socket as "joining"
before `JoinPresenceAsync` and have the retry skip it.

**Verdict:** CONFIRMED. **Minor:** it needs a store failure, then a re-subscribe on the same socket during one round
trip. The presence list stays wrong for that member until the member leaves.

#### V1-MIN-10 · A retried `member_removed` is replayed after the user has re-joined

**Where:** `BroadcastServer.Resilience.cs:150` then `:169`. `LeaveSharedAsync` dispatches `member_removed` with no
`stillWanted`, so a failed publish is retried as it was, up to a maintenance interval (60 s) or a heartbeat later,
whatever happened since.

**Reproduction** (probe `stalereplay`):
1. b (user 2) and a (user 1) are on `presence-room`.
2. Pub/sub fails while a closes, so the leave works but the `member_removed` publish is queued.
3. Pub/sub comes back. User 1 opens a new socket (a reload, or pusher-js reconnecting) and joins, and
   `member_added` is sent.
4. The next maintenance tick runs the retry.

**Actual:** b's events, in order, are `member_added 1`, `member_added 1`, `member_removed 1`. The store has users
`[2,1]`. pusher-js on b deletes user 1, and Echo fires `leaving`, while user 1 is present. It stays wrong until
user 1 leaves and comes back.

**Expected:** a stale departure is not sent.

**Fix:** give the retried `member_removed` a `stillWanted` that checks the shared store: the user has no entry on
the channel (one `PresenceAsync` or `HEXISTS`-style read at retry time). Or drop queued `member_removed` entries
for a user when a later `member_added` for the same user and channel is dispatched.

**Verdict:** CONFIRMED. **Minor:** it needs a pub/sub failure and a re-join within the retry interval. The
presence list is wrong but bounded, with no security effect.

#### V1-MIN-11 · The PostgreSQL MIN-4 test is timing-sensitive and failed in a full-suite run

**Where:** `ReviewFixesM12Tests.cs:555-558`. The `live` node beats once, with the default 15 s TTL, then the test
runs 80 iterations on PostgreSQL. Under full-suite load the test took 18 s. After 15 s the reaper legitimately
reaps `live` together with `dead57`. The join then saw user u present, and the reaper announced u's departure from
both nodes.

**Reproduction:**
- **Run 1** of the full suite failed with "presence-race-57: the reaper announced 1 departures, the join 0 arrivals" (duration 18 s).
- **Isolated:** 6 out of 6 passed (5–6 s each).
- Run 3 of the full suite also passed. The failure is load-dependent.

**Expected:** the test asserts the race, not the TTL.

**Fix:** give `live` and `reaper` a long TTL (for example `TimeSpan.FromMinutes(5)`), or beat them inside the loop.
This is not a product bug: the product behaved correctly for a node whose heartbeat had lapsed.

**Verdict:** CONFIRMED (by reasoning and the timing; passes in isolation). **Minor**, because it makes the claimed
2,593/2,593 flaky as a merge gate.

#### V1-NIT-3 · The PostgreSQL reaper with two or more dead nodes can deadlock with a restore; the "cannot deadlock" comment is false

**Where:**
- `PostgresBroadcastScaling.cs:425` and `:462`: the reaper locks each dead node's channels, sorted only within that node, in one transaction.
- `:345`: the restore locks its channels sorted across all of them.

**Reproduction** (probe `pgdeadlock`, in a throwaway schema in `laranet_test`, dropped afterwards):
1. Dead node d1 is on `presence-z` and dead node d2 is on `presence-a`.
2. Node x restores entries on both channels.
3. An outside transaction holds `presence-a`'s lock, so x queues on it first.
4. The reaper locks `presence-z` (from d1) and then waits for `presence-a`.
5. The outside lock is released.

**Actual:** `restore ok; reaper FAILED PostgresException: 40P01: deadlock detected`.

**Expected:** what the comment says: no deadlock.

**Impact:** small. PostgreSQL aborts one side and both retry at the next heartbeat. If the restore loses, the
`_restoreNeeded` flag is set again.

**Fix:** collect every dead node's channels first, then lock them in one sorted pass (or reap one node per
transaction). Also correct the comment, and document the Redis clock-skew flapping described above.

**Verdict:** CONFIRMED. Nit.

#### V1-NIT-4 · A socket that leaves during a restore can cause a second `member_removed`

**Where:** `BroadcastServer.Resilience.cs:247` onward. The snapshot puts the socket back, and the cleanup loop then
leaves again and announces, although the reaper already announced that user.

**Reproduction** (probe `restoredup`, with a gate inside `RestorePresenceAsync`): b received one extra
`member_removed {"user_id":"1"}` from this node after the reap.

**Impact:** pusher-js 8.6.0 ignores the extra event: `removeMember` returns nothing for an absent member, so
`pusher:member_removed` is not emitted (`presence_channel.ts:88-92`). Only raw protocol clients see it.

**Fix (optional):** in the cleanup loop, leave without announcing when `added` did not include that entry, or skip
entries whose socket left before the restore wrote them.

**Verdict:** CONFIRMED. Nit.

#### V1-NIT-5 · `ChannelAuthorization.AuthorizeAsync` (the public API) allows an empty record; the endpoint denies it

**Where:** `ChannelAuthorization.cs`, the CLR fallback in `PhpTruthiness.IsTruthy(object)` (`_ => true`). It is used
when no serializer is passed, which is what the public `AuthorizeAsync` does.

**Reproduction:** `Member(new Empty())` through `AuthorizeAsync` gives `allowed=True`. The `/broadcasting/auth`
endpoint serializes it to `{}` and answers 403. The class comment says an empty record "falls through to 403".

**Fix:** serialize in `AuthorizeAsync` too, or document that only the endpoint applies record truthiness.

**Verdict:** CONFIRMED. Nit.

### Process note: my own accident, now repaired

I ran `scripts/run-m12-browser.sh` from a scratch copy whose `src/PoC.App/node_modules` was a symlink to the
worktree's. The script's `npm ci` followed the link and emptied the worktree's `src/PoC.App/node_modules`. That
folder is gitignored and generated from the lockfile.

Full-suite run 2 then had 5 Node-dependent failures. I restored the folder with `npm ci` (Node 22 from nix, the
lockfile unchanged): 48 entries, the same as a fresh install. Run 3 passed 2,593/2,593.

`git status` shows the same 40 entries as before. No source, test or doc file was touched apart from this appended
section. `tests/browser-m12/node_modules` was not affected (its timestamps predate the run).

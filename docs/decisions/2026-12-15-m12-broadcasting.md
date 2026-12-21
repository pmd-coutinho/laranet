# M12 · Broadcasting and Inertia live props

**2026-12-15 · Implemented and reviewed, benchmarks pending.** LaraNet broadcasts the way Laravel does and serves the Pusher
protocol the way Laravel Reverb 1.15.0 does. The official clients (`pusher-js` 8.6.0, `laravel-echo` 2.6.3 and
`@laravel/echo-vue` 2.6.3) connect unchanged.
- **Server.** A raw Kestrel websocket server in `LaraNet.Core` is bounded everywhere and Native AOT clean. It runs in
  the app's process, or as a standalone host.
- **Several nodes.** Redis pub/sub or PostgreSQL `LISTEN/NOTIFY` fans events out across processes. Presence stays
  correct when a node dies, and a node that was only paused restores its members when it comes back.
- **API.** `/broadcasting/auth`, source-generated channel rules and the broadcasting API follow Laravel.
  Notifications are not wired in: the app sends `BroadcastNotificationCreated` itself, and only its wire format
  matches Laravel's. Model events are automatic since M16 ([update](#2026-12-15--m16-durable-queue-and-model-events)).
- **Queue.** Queued broadcasts go through the M16 job queue when one is registered, durable on the database and redis
  connections. Without one they fall back to an in-memory queue, which is **not durable** and warns at startup.
- **Live props.** Inertia live props match `inertia-laravel` 3.8.0. In the publishing app, a publish in one browser
  shows up in another without a request.
- **Conformance.** A differential run against a real Reverb shows 8 differences, each documented, and none
  undocumented. A mutation self-test shows the run catches 7 planted bugs. The Playwright suite passes with and
  without SSR. R1's re-run recorded 2 undocumented differences from a misconfigured Reverb and was committed failing;
  it is corrected and the runner now fails loudly ([update](#2026-12-16--r1-follow-up-the-failing-differential)).
- **Review.** The adversarial review found 3 major, 8 minor and 2 nit issues. Its verification pass confirmed every
  fix and found 3 more minor and 3 more nit issues. All are fixed or documented, each with a test that fails without
  the fix ([table](#review-findings)).
- **Limits.** Notifications are broadcast only when the app sends them. Since M16, queued broadcasts are durable and
  model broadcasting is automatic when the queue and the EF Core interceptors are registered (below).

The [benchmarks and the 30-minute soak](../../ROADMAP.md#m12--broadcasting-and-inertia-live-props) the keep rule
needs have not been run. They will run with the other benchmarks on a quiet machine.

## What we built

The protocol contract is [protocol.md](../guide/broadcasting-protocol.md). The API mapping is
[parity.md](../parity/broadcasting.md), and every known difference is listed in
[differences.md](../parity/broadcasting-differences.md). The usage guide is
[Broadcasting](../guide/broadcasting.md#broadcasting).

| Roadmap item | What exists |
|---|---|
| Protocol spec | [protocol.md](../guide/broadcasting-protocol.md): connecting, every client message, subscribing (public, private, presence, cache, encrypted), client events, error codes with their close semantics, the HTTP API with its signature, bounds, several nodes, shutdown, and what is left out and why. Written first, then checked frame by frame against Reverb |
| Websocket server | `LaraNet.Core.Broadcasting.Server`: its own RFC 6455 framing over Kestrel's upgrade stream. Apps with key, secret, allowed origins, activity timeout, ping/pong and pruning (4201), client-event modes, rate limits (4301) and connection quotas (4004). Message and request size limits (1009, 413). Bounded per-connection send queues: a slow reader gets 4100 and is closed. `BroadcastServerService` runs it in the app (`router.MapBroadcastServer()`), and `BroadcastServerHost` runs it standalone (the AOT proof's `serve` mode). Stopping closes every socket with 1001 |
| Channel authorization | `router.MapBroadcastingAuth()`: `GET`/`POST /broadcasting/auth` in the M9 web group (session, CSRF), with Laravel's answers byte for byte (pusher-php-server's signatures, `json_encode` flags 0). Rules work like `routes/channels.php`: lambdas (`Channel<TUser>("orders.{id}", ...)`) or `[BroadcastChannel("posts.{post:int}")]` classes. The generator maps them; `Join` gets route-model-bound models, `[Can<TUser>]` M4 policies, DI services, and returns bool, `ChannelAuthorization` or presence member info (diagnostics LN130, LN131) |
| Broadcasting API | `IBroadcastManager`: `Event(e)` → awaitable `PendingBroadcast` (`ToOthers(request)`, `Via`), `On`/`Private`/`Presence` anonymous events, `QueueAsync`, `BroadcastNowAsync`, `Socket(request)`. Events: `IShouldBroadcast`, `IShouldBroadcastNow`, `BroadcastOn/As/With/When/Queue/Connections`, `IInteractsWithSockets`, `IShouldRescue`, `IBroadcastRetry`, `IBroadcastFailed`. Queued events go through a bounded queue and the `BroadcastQueueWorker` hosted service. Connections: the in-process server (`AddServer`), the Pusher HTTP API (`AddPusher`, for a real Reverb or Pusher), `log`, `null`, `Extend`. `private-encrypted-` channels use XSalsa20-Poly1305 (libsodium's secretbox, implemented in Core). Also `BroadcastNotificationCreated` and `ModelBroadcast` |
| Multiple nodes | `IBroadcastScaling`: `LocalBroadcastScaling` (default), [`LaraNet.Broadcasting.Redis`](../../src/LaraNet.Broadcasting.Redis/RedisBroadcastScaling.cs) (on M13's Redis connection; Lua scripts for presence) and [`LaraNet.Broadcasting.PostgreSql`](../../src/LaraNet.Broadcasting.PostgreSql/PostgresBroadcastScaling.cs) (`LISTEN/NOTIFY`, advisory locks, large payloads through a table). Presence members, channel and connection counts, and node liveness live in the shared store. A live node reaps a dead node's members and broadcasts `member_removed` |
| Inertia live props | `Inertia.Live(...)` and `.Live(...)` on always, optional, deferred and once props write `liveProps` after `onceProps`. Merge plus live throws, as in Laravel, and partial reloads keep the metadata by Laravel's rules. `Inertia.BroadcastPropsAsync` builds the `{"__inertia":{"props":...}}` payload. Laravel's goldens are in `conformance/broadcast/recorded/live-props.json` |
| Publishing app | `/inertia/live` has the newest posts as a live prop: a publish pushes the new list in `PostPublished`, and the page applies it without a request. Drafts are a deferred live prop on the author's private `drafts.{id}` channel; a save makes the page reload them. A `posts.live` presence list shows who is reading. The draft editor's `post` prop is live too: a save in another tab offers to load the saved version. Echo connects through Inertia's own Echo transport (`live: echo()`) |
| Conformance | [OfficialClientM12Tests](../../tests/LaraNet.Tests/Broadcasting/OfficialClientM12Tests.cs) runs Echo and pusher-js in Node against LaraNet (public, private, presence, encrypted, whispers, notifications, a denial). The [differential](../../conformance/broadcast/README.md) runs 17 scenarios against Reverb 1.15.0 and LaraNet: 185 Reverb lines, 8 documented differences, 0 undocumented. Its `self-test.sh` plants 7 bugs (wrong codes and statuses, unchecked signatures, `socket_id` ignored, `body_md5` trusted, no `member_removed`, no timestamp window) and the run catches each one The [Playwright suite](../../tests/browser/m12/specs/live.spec.ts) (5 tests, CSR and SSR) covers: a publish in one browser updates another; a draft save reloads the other tab's drafts and editor; presence join and leave; and denials (another author's private channel, a guest on presence, no CSRF token, an expired session, a forged signature) |
| Robustness | Tests for: reconnect and resubscribe; message order per channel; slow consumers (4100, bounded memory); oversized (1009) and invalid UTF-8 (1007) messages; protocol errors; ping and pruning; rate limits; origins and quotas; shutdown (1001); authorization failures and expired sessions (403, 419). [MultiNodeM12Tests](../../tests/LaraNet.Tests/Broadcasting/MultiNodeM12Tests.cs) starts 2 or 3 server processes on different ports, against Redis and PostgreSQL each. It covers fan-out of events and client events, shared presence and counts, the member limit across nodes, a killed node's members reaped, a graceful stop (1001 and an immediate `member_removed`), a node restart while events flow (nothing lost or reordered on the other node), and a paused node that is reaped and then restores its members and counts |
| Benchmarks and soak | Not run |

## Key decisions

- **The server is in `LaraNet.Core`, on raw Kestrel, with its own RFC 6455 framing.** It needs no ASP.NET Core
  websocket middleware, as M7 chose raw Kestrel. Owning the framing is what makes the bounds exact:
  - a message over `max_message_size` is refused from its header, before it is buffered;
  - a broadcast is encoded once into a frame, and the same bytes are queued on every subscriber;
  - the send queue counts bytes and messages, and a stuck write times out.

  `System.Net.WebSockets` would buffer the message first and hides the queue. Core stays trim- and AOT-clean: the
  [AOT proof](../../tests/aot/LaraNet.Broadcasting.AotProof/Program.cs) opens sockets, subscribes and receives
  broadcasts on all channel types, with **no warnings**
  ([publish log](../evidence/m12-broadcasting/aot-publish.log), [output](../evidence/m12-broadcasting/aot-run.txt)).
- **Close frames carry the Pusher error code (D1).** Reverb drops TCP after a fatal `pusher:error`, so pusher-js sees
  1006 and reconnects forever, even to an unknown app. The Pusher protocol defines 4000–4099 as "do not reconnect";
  LaraNet follows the protocol. `terminate_connections` closes with 1000 (D3). A rate-limit termination sends the
  4301 error and then closes with 4100 (D4). pusher-js stops reconnecting for good on 4300 and above, so a 4301
  close would end realtime in that tab, while Reverb's dropped connection makes the client reconnect. 4100 means
  "back off, then reconnect".
- **A store failure never drops the socket.** Every message handler ends in a catch-all that answers 4200, as
  Reverb's does. A close or unsubscribe cleans up locally first and always. The shared store is called after that,
  and a failed leave is queued and retried on the next heartbeat (at most 100,000 pending, oldest dropped first).
  A retry only ever undoes what it was queued for:
  - a leave names the subscription it removes (its `At`, unique per node), so it never removes the socket's newer
    subscription;
  - a retried `member_removed` is sent only while the user is still absent from the channel.
- **Byte parity through a PHP `json_encode` encoder (`PhpJson`).** Reverb's frames and Laravel's auth answers are
  compared byte for byte. The HTTP API answers with Symfony's `JsonResponse` flags (hex-escaped `<>&'"`), while
  `/broadcasting/auth` uses `json_encode` flags 0. The difference was found by running PHP, not by reading the code.
- **Presence lives in the shared store, keyed by node, with liveness and a reaper.** Reverb gathers presence by asking
  every node over pub/sub and never removes a dead node's members. LaraNet keeps each member under `{node}|{socket}`:
  - a Redis hash, or a PostgreSQL table, holds the members;
  - every node refreshes a liveness score every 5 s (TTL 15 s);
  - a live node holding the reaper lock removes an expired node's members and announces each user who has no
    connection left.

  The reaper's removal is atomic: one Lua script in Redis, and the channels' advisory locks in PostgreSQL. A join or
  leave racing it therefore announces the change exactly once. If a node was only paused (a long GC, a network
  blip), its next heartbeat sees that it was reaped. It then restores its counts and members and announces the users
  who were missing. The roadmap's "presence stays correct when a node dies" needs this. A graceful stop leaves at
  once.
- **`max_connections` is enforced atomically.** A slot is reserved with an interlocked counter per app before the
  handshake, and released on close. The count in the shared store is only for the HTTP API.
- **Redis and PostgreSQL scaling are separate packages.** `LaraNet.Broadcasting.Redis` reuses M13's StackExchange.Redis
  connection, so an app with the Redis cache already has what it needs. `LaraNet.Broadcasting.PostgreSql` is on
  Npgsql. Neither dependency enters Core. PostgreSQL's `NOTIFY` limit (8,000 bytes) is handled by storing larger
  envelopes in a table and notifying `@<id>`. The tests force this path with a 200-byte limit.
- **`subscription_succeeded` is always first.** A broadcast can race a subscribe on another thread; Reverb's single
  thread cannot. Events for a subscription that is not yet confirmed are held (bounded by the send queue's message
  limit) and sent right after the confirmation, in order. The multi-node restart test found this.
- **Queued broadcasts use an in-memory bounded queue, not M5's outbox, and it is not durable.** M5's outbox is the
  publishing app's (in `PoC.Data`), and Core cannot depend on it. LaraNet has no framework-level durable queue, and
  M12 does not build one. What this costs:
  - a crash or kill loses every broadcast still queued;
  - on several nodes nothing recovers a lost broadcast: clients on other nodes stay connected, so they never reload,
    and they miss it until their next visit;
  - when the queue stays full for `QueueFullWait` (1 s), the broadcast is dropped and logged rather than blocking the
    request.

  The worker logs a warning at startup unless a custom `IBroadcastQueue` is registered. Broadcasts that must not be
  lost need a durable `IBroadcastQueue`, or `BroadcastNowAsync` called from the app's own durable job.
- **Channel rules are source-generated.** `[BroadcastChannel]` classes reuse the route generator's model binders and
  `[Can]` policies, so a channel and a route with the same parameter bind it the same way, with no reflection. Plain
  lambdas remain for small apps.
- **Patterns are literal except for `{x}`.** Laravel does not escape the pattern, so `orders.{id}` also matches
  `ordersX1`. LaraNet matches dots literally (documented).
- **In the PoC, the server runs inside the app on its own port, and only the Inertia actions broadcast.** One process
  and one port: no Reverb to run, and Echo connects to the page's own host. The JSON API's publish routes do not
  broadcast, so the API benchmarks measure what they measured before. The app's secret is random per process unless
  `REVERB_APP_SECRET` is set: only that process signs, and running several nodes needs the secret configured.
- **Echo's authorizer reads the XSRF cookie on every request.** An Inertia sign-in does not reload the page, so a CSRF
  token read once when Echo starts would be stale. `resources/js/echo.ts` uses Echo's documented `authorizer` option.
- **The live page is a new page.** M11's pages and browser suite stay as they were. The only M11 page that changed is
  the draft editor, whose `post` prop became live (a notice, never an overwrite of what is being typed).

## Differences from Laravel and Reverb

All are in [differences.md](../parity/broadcasting-differences.md). In short:
- **D1–D5 (from the differential):** fatal errors close with their Pusher code, `terminate_connections` closes
  with 1000, a rate-limit termination says why and closes with 4100, and a public channel's unsigned `channel_data`
  is ignored.
- **Additions:** frames to different sockets may swap places (D2). A slow-reader bound (4100), a presence member
  limit, and dead-node presence cleanup are new.
- **HTTP API:** `/apps/{id}/channels` is sorted, and distributed `/connections` counts open connections.
- **`/broadcasting/auth`:** answers 400 instead of 500 for bad input, and 403 for public channels.
- **Laravel features left out:** `guards`, `pusher:signin` and user authentication, `ShouldBeUnique` and
  `afterCommit` broadcasts.
- **Live props:** an event given as a `Type` needs an explicit channel.
- **Queue:** durable on the M16 queue; the in-memory fallback without one is not (above).
- **`/broadcasting/auth`:** falsy presence member info (`false`, `0`, `""`, `[]`, `null`) denies, as in Laravel. A
  `[Can]` rule whose model has no policy denies with 403.

## Review findings

The adversarial review is in [findings.md](../evidence/m12-review/findings.md). Every fix has a test that fails when
the fix is reverted ([negative controls](../evidence/m12-review/negative-controls.txt)).

| Finding | Fix | Test (fails without the fix) |
|---|---|---|
| MAJ-1 · a failed store call left ghost subscriptions and dropped the socket | Close and unsubscribe clean up locally first and always, then call the store. A failed leave is retried on the next heartbeat (skipped if the socket subscribed again). A failed join is rolled back. A message handler that fails answers 4200 and keeps the socket | `MAJ1_closing_cleans_up_locally_when_the_store_fails_and_the_leave_is_retried` (local, Redis, PostgreSQL), `MAJ1_a_failed_publish_answers_4200_and_the_connection_stays_open`, `MAJ1_a_failed_join_answers_4200_and_leaves_no_ghost_member` |
| MAJ-2 · a lapsed node lost its presence members and counts for good | `HeartbeatAsync` reports a node that was reaped. The node then restores its counts and members, and announces only users who had no other connection. Restored counts flush before presence on PostgreSQL | `MAJ2_the_heartbeat_tells_a_reaped_node_and_the_restore_announces_only_missing_users` (Redis, PostgreSQL); `A_paused_node_restores_its_members_and_counts_when_it_heartbeats_again` (2 processes, Redis and PostgreSQL: one `member_removed`, one `member_added`, users and counts back, no duplicate) |
| MAJ-3 · `max_connections` exceeded under concurrent opens | An interlocked per-app slot reserved before the handshake | `MAJ3_two_hundred_concurrent_opens_admit_exactly_max_connections` (200 opens, limit 10: 10 admitted, 190 get 4004 and a close) |
| MIN-1 · falsy member info authorized | PHP truthiness on the rule's result: falsy denies, and the next matching rule is tried | `MIN1_falsy_member_info_denies_like_laravel` (7 kinds), `MIN1_truthy_member_info_allows_and_a_falsy_result_falls_through_to_the_next_rule` |
| MIN-2 · public client events carried an unverified `user_id`; docs disagreed | `channel_data` is read only on private and presence channels (D5); docs corrected; the differential sends `channel_data` on a public channel | `MIN2_channel_data_on_a_public_channel_is_ignored_so_client_events_carry_no_forged_user_id`; differential `clientEvents` (D5) |
| MIN-3 · the D4 close (4301) stopped pusher-js from reconnecting | Close with 4100 after the 4301 error | `MIN3_pusher_js_reconnects_after_a_rate_limit_termination` (pinned pusher-js 8.6.0 in Node) |
| MIN-4 · the reaper raced joins and leaves | Atomic removal: a Lua script that rechecks expiry (Redis); the node row deleted first, then the channels locked in order, with lock keys scoped to the schema (PostgreSQL) | `MIN4_the_reaper_and_a_concurrent_leave_or_join_announce_a_change_exactly_once` (PostgreSQL: 80 races on a barrier; Redis: a proxy parks the reaper mid-removal) |
| MIN-5 · the differential never sent a tampered body; mutations not checked | A tampered-body step in `httpApi`; `self-test.sh` with 7 mutations and an unmutated control | `MIN5_a_body_that_differs_from_the_signed_one_is_refused`; [self-test output](../evidence/m12-review/differential-self-test.txt): control passes, 7 of 7 caught |
| MIN-6 · the Playwright `toOthers` assertion could not fail | The second tab waits for its subscription, checks the PUT carried `X-Socket-ID`, then asserts it made no reload of `post` | Without `.ToOthers(request)` the test fails ([output](../evidence/m12-review/min6-negative-playwright.txt)) |
| MIN-7 · queue docs were wrong and a full queue blocked | Honest docs; a startup warning; a bounded wait (`QueueFullWait`), then drop and log. No durable queue (documented) | `MIN7_the_in_memory_queue_warns_at_startup_and_a_custom_queue_does_not`, `MIN7_a_full_queue_drops_the_broadcast_after_a_bounded_wait_instead_of_blocking` |
| MIN-8 · `/channels` was quadratic | Counts read once per request | `MIN8_the_channel_list_reads_the_counts_once` |
| NIT-1 · `[Can]` without a policy answered 500 | The generated rule denies when no policy is registered | `NIT1_a_generated_Can_rule_without_a_registered_policy_denies_with_403` |
| NIT-2 · scope gaps | Documented, not built (below) | — |

**Verification 1** (the same file, section "Verification 1") confirmed all 13 fixes, reran every negative control,
and found six more. Negative controls for these are in
[v1-negative-controls.txt](../evidence/m12-review/v1-negative-controls.txt).

| Finding | Fix | Test (fails without the fix) |
|---|---|---|
| V1-MIN-9 · a retried leave could delete the row of a socket that subscribed again while the retry ran | A subscription's `At` is strictly increasing per node, and identifies it. `LeavePresenceAsync` takes it, and the in-memory list, the Redis Lua script and the PostgreSQL `DELETE` remove only that entry. Subscribing again to a channel the socket is on keeps its `At` | `V1_MIN9_a_retried_leave_spares_the_socket_that_subscribed_again_while_it_ran` (local, Redis, PostgreSQL: the retry runs after the new join is written and before the server has added it) |
| V1-MIN-10 · a retried `member_removed` replayed after the user had joined again | Retried presence changes ask `stillWanted` at retry time. A departure, from a leave or from the reaper, checks the shared store: it is dropped when the user is on the channel again. If the check fails, the retry waits for the next round | `V1_MIN10_a_retried_member_removed_is_dropped_once_the_user_has_joined_again` (also checks that a departure still true is sent) |
| V1-MIN-11 · the PostgreSQL MIN-4 test depended on the TTL | The live and reaper nodes have 10-minute TTLs and beat every iteration | 20 runs in a row pass ([loop](../evidence/m12-review/v1-min11-loop.txt)); with the live node always expired, the PostgreSQL case fails as in the reviewer's run |
| V1-NIT-3 · the PostgreSQL reaper of two or more nodes could deadlock (40P01) with a restore | The reaper claims every dead node, then locks all their channels in one sorted pass, the restore's order; the comments are corrected. The Redis clock-skew flapping is documented in differences.md | `V1_NIT3_the_postgres_reaper_of_two_nodes_and_a_restore_do_not_deadlock` (the reviewer's interleaving, driven through `pg_locks`; without the fix: `40P01: deadlock detected`) |
| V1-NIT-4 · a socket that left during a restore was announced gone twice | A user the restore added without announcing (its socket had already left) is left again silently | `V1_NIT4_a_socket_that_leaves_during_a_restore_is_not_announced_twice` (Redis, PostgreSQL) |
| V1-NIT-5 · the public `AuthorizeAsync` allowed an empty record | The manager hands its serializer to the rules, so `AuthorizeAsync` judges member info as JSON, as the endpoint does | `V1_NIT5_the_public_AuthorizeAsync_denies_an_empty_record_as_the_endpoint_does` |

Two more items from that pass:
- **The browser script and a symlinked `node_modules`.** The reviewer ran `scripts/run-m12-browser.sh` from a copy whose
  `node_modules` linked to this worktree's, and its `npm ci` emptied the linked folder. The script now skips `npm ci`
  for a symlinked `node_modules` and uses it as it is
  ([probe](../evidence/m12-review/v1-browser-script-symlink-probe.txt): the linked folder is kept, and without the
  guard it is emptied). `scripts/run-m11-browser.sh` (M11's) has the same pattern and was not changed.
- **A flaky slow-consumer test, found while rerunning the suite.** `Slow_consumer_is_disconnected_with_4100...` used a
  test client that reads in the background into an unbounded channel, so it never stopped reading. With large kernel
  buffers it sometimes kept up, and the queue never overflowed (1 failure in a full-suite run). It now uses a raw
  websocket that stops reading after it subscribes.

**After the commit: the send queue read by two consumers.** The M17 review's full run failed
`Slow_consumer_is_disconnected_with_4100...` again, with a `NullReferenceException` in `ServerConnection.Close`
called from `Send` during a broadcast. That was a real server race, which the raw-socket change above had only made rarer.

| Finding | Fix | Test (fails without the fix) |
|---|---|---|
| Send queue · an over-capacity close drained the send queue on the broadcasting thread while the writer loop was reading it | The queue is a single-reader channel, and its single-consumer queue gives two concurrent readers the same item or a cleared (null) one. The result was a null frame in `Close` (the reported stack), and frames lost, repeated or reordered. Now only the writer loop reads the queue. `Close(dropQueue: true)` sets a flag and enqueues a marker. The writer discards and releases every frame before the marker, then sends the 4100 error and close frames, and discards anything queued after the close frame. It also releases what is left when it stops. No new frames are accepted once closing, so memory stays bounded. Frames already queued are freed when the writer reaches them, at the latest when the 1 s grace aborts the socket | `SendQueueRaceM12Tests.Overflowing_the_queue_while_the_writer_drains_it_drops_the_queue_once_and_in_order`: 300 rounds per run. Each round fills a 4,000-frame queue, lets the writer drain it, and overflows the queue from another thread. Writes cost a little more than a `Send`, so every round overflows. The test checks that data frames are in order and sent once, that the error and close frames come last, and that the queued bytes return to 0. With the fix reverted it failed 30 runs out of 30: 28 with the reported NRE, 2 with a misplaced frame. With the fix it passed 30 of 30, and `Slow_consumer...` passed 50 of 50 ([output](../evidence/m12-review/send-queue-race.txt)) |

**NIT-2, documented.** Two gaps remain:
- The roadmap asks that "the post list and a post's page update live". What is live is the new `/inertia/live`
  page and the author's draft editor. The existing `/inertia/posts` list and the public post page are not.
- The broadcasting AOT proof covers the server, sockets, all channel types, the manager and the Pusher driver. It
  does not cover `/broadcasting/auth`, the generated channel rules or live props. Those would need the full
  `Application` host, as the Inertia AOT proof has. The generator's output is trim- and AOT-analyzed in the Release
  build, with no warnings, and the Inertia AOT proof covers the props resolver that live props extend.

## Files outside the new folders

Additive edits to shared files:
- `LaraNet.PoC.sln`: the two scaling packages and the node host test project.
- `tests/LaraNet.Tests/LaraNet.Tests.csproj`: references to them; the node host is built, not referenced.
- `src/LaraNet.Core/Inertia/`:
  - `Inertia.cs`: `partial`.
  - `InertiaProp.cs`: live declarations, and merge plus live throws.
  - `PropsResolver.cs`: live metadata and broadcast resolution.
  - `InertiaPage.cs`: `liveProps`.
- `src/LaraNet.Core/README.md` and `README.md`: Broadcasting sections.
- `src/PoC.App`:
  - `AppServiceProvider.cs` (broadcasting registration) and `Routes/WebRoutes.cs` (the live route, the server and
    the auth route).
  - `InertiaControllers.cs`: publish and save broadcast; the editor's `post` is live.
  - `InertiaPageModels.cs`: `PostsLivePage`, the live editor prop, and one JSON type.
  - `lang/{en,pt}/messages.json`: lines for the live page and the editor notice.
  - `package.json` and `package-lock.json`: the three pinned client packages.
  - `resources/js/app.ts`: Echo and the live transport.
  - `Pages/Posts/Edit.vue`: the notice.
  - The generated `inertia.generated.d.ts`.
- `ROADMAP.md`: the M12 section and status row only.

New code is in new folders and files:
- `src/LaraNet.Core/Broadcasting/` and `src/LaraNet.Core/Inertia/InertiaLive.cs`;
- `src/LaraNet.Generators/Broadcasting/`;
- the `LaraNet.Broadcasting.Redis` and `LaraNet.Broadcasting.PostgreSql` packages;
- `src/PoC.App/App/Broadcasting/`, `InertiaLiveController.cs`, `resources/js/echo.ts` and `Pages/Posts/Live.vue`;
- the test projects `tests/LaraNet.Broadcasting.AotProof` (outside the solution) and
  `tests/LaraNet.Broadcasting.NodeHost`;
- `tests/LaraNet.Tests/Broadcasting/`, `tests/browser-m12/` and `scripts/run-m12-browser.sh`;
- `conformance/broadcast/` and `conformance/laravel-reverb/` (both outside the solution build);
- `docs/broadcasting/` and `docs/evidence/m12-broadcasting/`.

The work was rebased over the M14 follow-up `328c147`, which also changed `app.ts`, the editor and the message files.
Both changes are kept.

## Verification

All commands run from `LaraNet.PoC/`.
- **Build:** `taskset -c 0-7,10-31 dotnet build LaraNet.PoC.sln -c Release`: 0 warnings, 0 errors.
- **Tests:** `taskset -c 0-7,10-31 dotnet test LaraNet.PoC.sln -c Release --no-build`, with `laranet-pg` and
  `laranet-redis` running: **2,601 passed, 0 failed, none aborted**, twice in a row. That is 2,512 on the main the
  work started from plus M12's 89 (54 before the review, 27 added by it, 8 by its verification). After the send-queue
  fix: 2,602 passed (with `SendQueueRaceM12Tests`), twice, none aborted.
  `MultiNodeM12Tests` uses Redis database 6 with a unique key prefix, and a throwaway PostgreSQL schema.
- **AOT:**
  `nix shell nixpkgs#clang nixpkgs#lld nixpkgs#zlib -c dotnet publish tests/LaraNet.Broadcasting.AotProof -c Release -o <out>`:
  no warnings. The 10 MB native binary prints `M12 AOT proof passed: server, socket, public/private/presence/encrypted
  channels, manager and Pusher driver.`
  The Inertia AOT proof (`tests/LaraNet.Inertia.AotProof`) still publishes with no warnings and passes.
- **Reverb differential:**
  `cd conformance/broadcast && LARANET_HOST=<out>/LaraNet.Broadcasting.AotProof nix shell nixpkgs#php84 nixpkgs#php84Packages.composer nixpkgs#nodejs_22 -c ./run.sh`:
  17 scenarios, 185 Reverb lines, 8 documented differences, 0 undocumented, against the Native AOT build
  ([output](../evidence/m12-review/differential-run.txt)). Then `nix shell nixpkgs#nodejs_22 nixpkgs#rsync -c ./self-test.sh`:
  the control passes and 7 of 7 mutations are caught. Reverb runs as a child process of the
  script (`php artisan reverb:start`) and is stopped when it exits. No Docker container was needed.
- **Browser suites:**
  - `scripts/run-m12-browser.sh`: 5 passed with client rendering and 5 with SSR.
  - MIN-6 negative control: without `.ToOthers(request)` on the save's `DraftSaved`,
    `MODES=csr scripts/run-m12-browser.sh -g "editor of a draft"` fails as it should.
  - `scripts/run-m11-browser.sh`, re-run because `app.ts` changed: 14 passed and 14 passed (with the M14
    follow-up's locale tests).
  - Both use `mcr.microsoft.com/playwright:v1.56.0-noble` with `--rm`, in containers named
    `laranet-m12-playwright` and `laranet-m11-playwright`, and a throwaway schema in `laranet_test`.
- **Goldens:** `conformance/laravel-reverb/scripts/live-props.php` and `scripts/auth.php`, run with
  `nix shell nixpkgs#php84`.

## Still to do

- **Benchmarks and soak (roadmap):**
  - the 30-minute soak at a fixed socket count (memory per connection, GC, P50/P99 trigger-to-client latency);
  - the same load against Reverb;
  - the JSON API benchmark, to confirm it is unchanged.

  Partly run on 2026-12-16; see [Benchmarks (partial)](#2026-12-16--benchmarks-partial). The rest is deferred to one batch before the M8 pilot.
- **Review:** done; the [table](#review-findings) lists each finding with its fix and test.
- **Possible follow-ups:**
  - ~~a durable `IBroadcastQueue`, on the database or Redis~~: done in M16 (`QueueBroadcastQueue`);
  - live updates on the existing `/inertia/posts` list and the public post page (NIT-2);
  - a hosted AOT proof of `/broadcasting/auth`, the generated rules and live props (NIT-2);
  - `pusher:signin`, if Echo ever needs it;
  - an AOT proof of the Redis and PostgreSQL scaling packages (both build with the trim and AOT analyzers on, with
    no warnings).

## 2026-12-15 · M16: durable queue and model events

M16 ([decision](2026-12-15-m16-queues.md)) removes two of the limits above:

- **Queued broadcasts are durable.** `services.AddQueue(...)` replaces the in-memory `IBroadcastQueue` with
  `QueueBroadcastQueue`, which pushes a `BroadcastEventJob` (channels, name, payload, socket, connections, tries and
  backoff) to the default connection or the event's `BroadcastQueue` queue. On `database` and `redis` it survives a
  crash; a broadcast that keeps failing lands in `failed_jobs`. The startup warning is only logged when no queue is
  registered. The publishing app registers the database queue when it has a database, with an in-process worker on
  `default`. [ModelEventsM16Tests](../../tests/LaraNet.Tests/Queue/ModelEventsM16Tests.cs) shows a broadcast going
  through the queue.
- **Model broadcasting is automatic.** With `options.AddLaraNetInterceptors(sp)` on the `DbContext`, an entity that
  implements `IBroadcastsEvents` broadcasts `ModelBroadcast.Created/Updated/Deleted` after the transaction commits, and
  not at all if it rolls back. `Trashed` and `Restored` stay manual: there are no soft deletes.

Still left out: `ShouldBeUnique` and `afterCommit` broadcast events, and a broadcast's `failed()` callback (the job
carries the computed payload, not the event).

## 2026-12-16 · Benchmarks (partial)

Evidence: [`docs/evidence/m12-bench/`](../evidence/m12-bench/README.md) ([summary](../evidence/m12-bench/summary.md)).

**Partial.** The benchmark backlog was cut short so that implementation can resume. The rest of M12's benchmarks is deferred to one batch before the M8 pilot.

**JSON API.**
- Revisions: `7dbf0c8` (before M12) against `2d22374` (M12 with the send-queue fix), compared directly.
- Setup: i9-14900HX, NixOS, Linux 7.3.7-zen1, .NET SDK 10.0.404, Release, Server GC. Hosts on CPUs 0-7,10-15 and the load runner on 16-31.
- Workers 64/32/16 as for M9–M11; 5 s warmup and 10 s of load; load gate 4.
- Only **2 paired runs per set** were made (one forward, one reverse). This is below the comparison rules' minimum of three.
- Results: throughput medians 94.0%–124.2% and P99 medians 0.623×–1.074× across the 11 workloads. Allocations differ by at most 122 B/request on database workloads and by 8 B on the user read. SQL per request was exact.
- This is consistent with an unchanged JSON API, but it does not meet the run count.

**Soak.** The 30-minute soak and the Reverb comparison at soak length were not run. Two 1-minute smoke runs checked the harness ([`benchmarks/LaraNet.BroadcastSoak`](../../benchmarks/LaraNet.BroadcastSoak/), [`scripts/run-m12-soak.sh`](../../scripts/bench/run-m12-soak.sh)) against LaraNet's standalone server and Laravel Reverb 1.15.0. Each had 900 sockets on 10 channels and 10 events per second, on `55875b5`:

| Server | RSS per connection, settled | After 1 minute | P50 | P99 | Delivered |
|---|---:|---:|---:|---:|---:|
| LaraNet (workstation GC) | 45.4 KB | 68.1 KB | 1.09 ms | 1.72 ms | 54,090 / 54,090 |
| Reverb (`stream_select` loop) | 21.9 KB | 22.4 KB | 1.96 ms | 6.54 ms | 54,090 / 54,090 |

**Memory per connection, so far.**
- Settled, LaraNet uses about 2× Reverb's RSS per connection, so the 1.5× target is likely missed.
- LaraNet's RSS grew over the minute of broadcasting while Reverb's stayed flat. Every event was delivered, and no socket closed.
- The 900-socket run had no GC counters. In the 100-socket smoke run, `dotnet-counters` recorded no garbage collection of any generation while RSS grew by 13 MB. So at least part of the growth is Gen0 allocation that has not been collected yet, not retained memory.
- The settled cost has not been split between Kestrel's per-connection pipes, the WebSocket state and the subscription objects.
- The next step is a heap dump (`dotnet-gcdump`) at 900 settled sockets, and the 30-minute run to see whether RSS levels off. The investigation stopped at that point, at the coordinator's request.

**Verdict: none yet.** Benchmarks partly run; the keep rule's memory and latency comparisons with Reverb still need the soak.

## 2026-12-16 · Benchmarks (macOS)

Evidence: [`docs/evidence/m12-bench/macos/`](../evidence/m12-bench/macos/README.md). The deferred batch ran on an Apple M1
Pro (8P+2E cores, 16 GB, macOS 27.2.1, .NET SDK 10.0.405, runtime 10.0.16, Release), with native Homebrew services
([setup](../evidence/backlog-macos/environment.md)). These numbers are not comparable in absolute terms with the Linux
results above; only the LaraNet/Reverb ratios are. macOS cannot pin threads, so server and client ran unpinned, as the
only busy processes.

**Setup.** `scripts/run-m12-soak.sh` (now portable to macOS), 900 sockets on 10 channels, 10 events per second,
10 minutes per server: LaraNet's standalone server with Server GC and with workstation GC (cut at 7 minutes), and
Reverb 1.15.0 on PHP 8.6 with the `ev` extension (`ExtEvLoop`). Then a `dotnet-gcdump` at 900 settled sockets and
after 3 minutes of broadcasting.

| | LaraNet (Server GC) | LaraNet (workstation GC) | Reverb | LaraNet / Reverb |
|---|---:|---:|---:|---:|
| RSS per connection, settled | 33.7 KB | 37.3 KB | 22.5 KB | 1.50× / 1.66× |
| RSS per connection, broadcasting | 55.8 → 112.2 KB (rising) | 55.8 KB (flat) | 22.9 KB (flat) | 4.9× / 2.44× |
| P50 / P99 trigger to client | 5.74 / 15.60 ms | 5.7 / 15.3 ms | 13.09 / 26.77 ms | 0.44× / 0.58× |
| Delivered | 540,630 of 540,630 | 378,450 of 378,450 | 540,450 of 540,450 | |

- **Latency** is within the target: LaraNet delivers in about half of Reverb's time, using 0.66× its CPU.
- **Memory** misses the 1.5× target under broadcast. With Server GC it is not flat over the soak.
- **Not a leak.** The live managed heap was 17.8 MB settled and 18.2 MB after 3 minutes of broadcasting, so retained
  objects are flat at about 20 KB per connection. With Server GC only one gen0 collection ran in 10 minutes, while
  102 MB was allocated (about 189 B per delivery), so RSS is the uncollected gen0 budget. Workstation GC collected
  12 times and stayed flat.
- **Likely causes** (no deep investigation, per the batch's rules): allocation per delivery (frame encoding and send
  queue entries); Kestrel's per-connection state and pinned buffers in the settled cost; Server GC's gen0 budget across
  10 heaps. Candidate fixes: allocate less per delivery, and cap the GC (`GCHeapCount`, `GCgen0size` or
  `GCConserveMemory`) in a broadcasting process.
- **Not run:** the JSON API's third A/B run (did not fit the time budget; Linux has 2), and a 30-minute soak.

**Verdict: revise.** The official clients, the differential and live props pass, and latency beats Reverb. Memory per
connection is 1.5–1.7× Reverb settled and 2.4× under broadcast, and with Server GC it grows for the whole soak. The
remaining work is to reduce allocation per delivery and settle the GC configuration for a broadcasting process.

## 2026-12-16 · R1 follow-up: the failing differential

R1 (the repository restructure) re-ran `conformance/broadcast/run.sh` and committed its result:
`8 documented differences, 2 undocumented`. The Conformance claim above held for the M12 run, but the committed
recording contradicted it, and both `run.sh` and `self-test.sh` failed.

- **The two differences.** In `privateChannel[2]` (a private subscribe without `auth`) and `origins[0]` (a connection
  without an `Origin` header to an app with restricted origins), Reverb answered 4200 `Invalid message format` and
  LaraNet 4009. In M12 Reverb answered 4009 to both, as LaraNet does.
- **Cause: the Reverb setup, not Reverb or LaraNet.** The Laravel app's cache store is the database, and
  `database/database.sqlite` is git-ignored, so the fresh R1 tree had none. `reverb:start` reads its restart signal
  from the cache at startup; the read threw, Collision rendered the exception and registered Whoops as PHP's error
  handler, and Whoops throws every deprecation from then on. Reverb's two 4009 paths pass `null` to `explode()` (via
  `Str::after($auth)`) and `parse_url()`, which raises a deprecation, so both fell into `Server::error`'s catch-all
  4200. With the database present, Reverb 1.15.0 answers 4009 again. The re-recorded `reverb.json` matches the M12
  one except at `presence[15..16]`, where "b closed 1000" and a's `member_removed` swap places: timing across
  sockets (D2). LaraNet did not change.
- **How it got through.** `run.sh` was run and did fail, with exit code 1 and `UNDOCUMENTED` in its output. But
  `compare.mjs` wrote `diff.txt` whether or not it passed, its summary line did not say which, and nothing in the suite
  or CI reads the recordings. So the red result was committed like a green one, and the conformance README kept saying
  "0 undocumented". The runner also never checked that Reverb itself ran clean.
- **Fixes.**
  - `run.sh` creates and migrates the Laravel app's SQLite database, as `composer create-project` does.
  - `run.sh` fails if Reverb's log holds anything but INFO lines (a rendered exception means its transcript cannot be
    trusted).
  - `compare.mjs` starts its summary with `PASS` or `FAIL`.
  - `BroadcastDifferentialRecordM12Tests` fails the suite if the committed transcripts have an undocumented
    difference, or if the committed `diff.txt` is not exactly what the comparison writes. It uses a C# port of
    `compare.mjs`, so it never skips for lack of Node; a Node test checks that the port and `compare.mjs` agree.
  - Two server tests pin the 4009 answers: `Private_and_presence_subscribes_without_auth_are_refused_with_4009_and_the_connection_stays_usable`
    and `A_connection_without_an_origin_header_is_refused_with_4009_when_origins_are_restricted`.
- **Result.** `run.sh` against the Native AOT build: `PASS: 17 scenarios, 185 Reverb lines, 8 documented differences,
  0 undocumented` ([output](../evidence/m12-review/r1-differential-run.txt)). `self-test.sh`: the control passes and 7 of 7
  mutations are caught ([output](../evidence/m12-review/r1-differential-self-test.txt)). The parity table explains
  the Reverb behaviour ([differences.md](../parity/broadcasting-differences.md)).

## 2026-12-17 · P4: memory per connection

**Status: code fixes done and measured on Linux; the macOS rerun against Reverb is pending.** The keep criterion is
memory per connection within 1.5× of Reverb on the same machine, and flat over the soak. Only the Mac rerun can
settle it. Latency must not get worse. Linux evidence: [`docs/evidence/p4-m12/`](../evidence/p4-m12/README.md).

**What the allocation was.** The macOS heap dump showed a flat live heap. The extra RSS came from gen0 allocation
that Server GC's large budget let pile up: about 189 B per delivery. Measured on Linux at `87d4303`:
- **Fan-out.** With subscribers on raw sockets and the HTTP trigger left out, the fan-out took 113.5 B per delivery.
  About 100 B of that was one object. Each time a connection's writer loop waited on its empty send queue, the
  queue, an unbounded `System.Threading.Channels.Channel<byte[]>`, created a waiter (`WaitingReadAsyncOperation`)
  for it. At one event per connection a second, every delivery wakes the writer, so every delivery allocated one
  waiter. The frame was already encoded once per event and shared.
- **HTTP trigger.** The rest came from the trigger (`POST /apps/{id}/events`), at 7.5 KB per event. The main
  costs were LINQ and intermediate strings and arrays in the signature check, and a `MemoryStream` for the body.
- **Per connection, settled.** The channel held about 700 B (a 32-slot segment, its reader and writer, and the
  waiter). The `StreamPipeReader` held a 1 KB buffer while waiting for the next client message. A public
  subscription had a 152 B empty `PhpArray`. The routing method's async state and closures (about 200 B) stayed
  alive for the whole connection.

**Changes** (`src/LaraNet.Core/Broadcasting/`):
- **`SendQueue` replaces the channel.** It allows many writers and one reader, with a lock and a ring of frames,
  and the reader waits on one reusable `IValueTaskSource<bool>` (`ManualResetValueTaskSourceCore`). Waiting
  allocates nothing.
  - The ring is created with the first frame (4 slots) and grows by doubling. A ring that grew is released once it
    is drained, so a burst does not stay resident.
  - Continuations run asynchronously, as before (`AllowSynchronousContinuations = false`): a broadcast never runs a
    subscriber's socket write on its own thread.
  - The contract is the channel's: completion keeps the queued frames, a write after completion fails, and only the
    writer loop reads. The wait takes no cancellation token, because the connection completes the queue before it
    cancels (in `Close` and `Abort`), and completing the queue wakes the reader.
- **Zero-byte reads.** The read loop's `PipeReader` uses `useZeroByteReads`, so an idle connection holds no read
  buffer. Kestrel's upgraded stream supports zero-byte reads.
- **The route is split.** `HandleHttpAsync` is no longer an async method. A websocket request goes straight to its
  own handler, so an open connection no longer keeps the routing method's split path, closures and state machine
  alive. The API routes check the method inline, without a lambda per request.
- **A cheaper signature check.** `BroadcastSignatures.RequestSignatureMatches` sorts the parameters in place,
  builds the string to sign once, and computes the HMAC with a pooled buffer and the hex in a stack buffer, then
  compares in fixed time. It gives the same result as before: a non-ASCII or wrong-length signature never matches.
  A body with a `Content-Length` of up to 16 KiB is read straight into one array.
- **Smaller per-event and per-connection objects.** `PhpJson.Encode` reuses a per-thread `StringBuilder` of up to
  4,096 characters. A nested encode gets a builder of its own. A subscription without channel data gets a
  zero-capacity `PhpArray`.

**Figures** (Linux, Release, minimum of warmed-up rounds; `tests/LaraNet.Tests/Performance/P4BroadcastFanOutAllocationTests.cs`):

| | Before (`87d4303`) | After | Test bound |
|---|---:|---:|---:|
| Fan-out, B per delivery (64 subscribers, 117 B frame) | 113.5 | 10.9–12.5 | 40 |
| Fan-out, B per event (encode + 64 deliveries) | 7,240–7,263 | 698–800 | |
| Fan-out, time per event (dispatch until all 64 have the frame, loopback) | 1,128–1,148 µs | 1,109–1,141 µs | |
| HTTP trigger, B per event | 7,520 | 5,416 | 6,400 |
| Managed bytes per settled connection (server and raw client socket, 300 connections) | 17,304–17,419 | 14,889–15,035 | 16,200 |

The time per event is indicative only. Loopback and the scheduler dominate it, and it did not change. With the
source reverted to `87d4303`, all three tests fail: 113.3 B per delivery, 7,520 B per event and 17,419 B per
connection.

**Soak on Linux** (900 sockets, 10 channels, 10 events/s, **4 minutes**; server on 4 CPUs; JIT host unless noted;
[all runs](../evidence/p4-m12/README.md)):

| | Settled KB/conn | Under broadcast KB/conn (30 s → 4 min) | B/delivery incl. trigger | P50 / P99 ms |
|---|---:|---|---:|---|
| Server GC, before | 39.1 | 55.2 → 89.3 | 203 | 0.76 / 11.0 |
| Server GC, after | 34.7 | 46.9 → 63.5, still rising | 77 | 0.64 / 20.1 |
| Workstation GC, before | 39.6 | 54.3 → 77.0 | 199 | 0.78 / 18.0 |
| Workstation GC, after | 35.3 | 47.6 → 59.7 | 78 | 1.20 / 2.7 |
| Native AOT, Workstation GC, after | 24.6 | 27.6 → 34.6 for 2 minutes, then 37.8 | | 0.57 / 4.2 |

These are Linux absolutes. Reverb was not run here, so this table gives no ratios. Every event was delivered in
every run.

**What the code cannot remove.**
- **A fixed jump at the first broadcast.** RSS rose by about 12 KB per connection in the first 30 s of
  broadcasting, while the GC's committed memory stayed flat. That memory is native: the JIT compiling and tiering
  the newly hot paths, and new thread-pool threads. It does not grow with the number of connections, but the soak
  divides it by 900. On the Native AOT host the jump is 3 KB per connection.
- **The gen0 budget.** After the jump, RSS follows gen0 allocation until a collection runs. Allocation is now
  2.6 times lower, so RSS rises 2.6 times slower, but it still rises until the budget is used. On this machine the
  budget is sized from the 36 MB L3.

**GC settings, measured.**
- `GCgen0MaxBudget=0x400000` changed nothing, under either GC.
- `GCgen0size=0x400000` is honoured by Workstation GC: 6 collections instead of 1, and a plateau of about 57 KB per
  connection instead of about 60 KB.
- Server GC with DATAS, the .NET 10 default, ignores both settings. With DATAS off, Server GC ran no collection at
  all in 4 minutes.
- So no GC setting makes Server GC flat here, and no setting is worth shipping on its own.
- **Guidance**, replacing P1's: a standalone broadcasting host should use **Workstation GC**
  (`<ServerGarbageCollection>false</ServerGarbageCollection>`). Where memory per connection matters most, publish
  it with **Native AOT**: the M12 AOT proof's `serve` mode shows the server is AOT clean, and that build settles
  about 10 KB per connection lower than the JIT host on this machine. `DOTNET_GCgen0size` is an optional extra for
  Workstation GC, with a small effect here. The web and JSON API hosts keep Server GC.
- This guidance is documented in the [broadcasting guide](../guide/broadcasting.md). Nothing is configured
  implicitly: GC settings apply to the whole process, and an in-app server shares its process with the web app.
- The soak script still runs `laranet` (Server GC) and `laranet-wks` (Workstation GC), as before.

**Tests.**
- `P4BroadcastFanOutAllocationTests` (Release only, in the `P1Allocation` collection): the three bounds above. With
  `P4_TICKS=1` it also prints the types the runtime's allocation sampling saw most.
- `BroadcastFanOutP4Tests`:
  - `SendQueue`: order across growth, wrap and drain; completion; waking the reader on a write and on completion;
    no inline continuation; and 8 writers × 20,000 frames, each delivered once and in its writer's order.
  - Over real sockets: public, private and presence subscribers each get 300 events in order, with the exact bytes,
    and leave nothing behind when they close. A slow subscriber is closed with 4100 while a fast one on the same
    channel gets every event and stays subscribed. A client frame that arrives in pieces, with pauses between them,
    is read whole (zero-byte reads).
  - The settled-connection test checks that closing every socket leaves no connection and no channel.

**Review** (`BroadcastP4ReviewTests`). An independent review probed the change and fixed two findings:
- **A claimed `Content-Length` was allocated before authentication.** The new body read allocated the whole claimed
  length up front, before the signature check. With a raised `max_request_size` a client could make the server
  allocate up to that limit per request without sending the body. Now only a claim of up to 16 KiB is read into one
  array; a larger body is buffered as it arrives, as before P4. A body shorter than its claim is read as sent.
- **A failed write left its frame counted** (older than P4). When a socket write failed, the frame being written was
  never released from the connection's queue counters. That only affected a connection that was already closing.
- **The probes:**
  - `SendQueue` against writers racing completion, 2,000 times;
  - 4 publishers on one channel while subscribers are closed, aborted or dropped at random;
  - the signature check against the previous implementation (33,000 cases) and Pusher's published example;
  - every tampered API request;
  - the websocket route against the pre-P4 router (12 cases);
  - control frames between fragments, sent byte by byte;
  - the per-thread JSON builder.

  The route, tampering and zero-byte probes also pass against the pre-P4 source.

**Pending.** The macOS 10-minute soak against Reverb 1.15.0, with Workstation GC and Server GC, and the Native AOT
host, to give the keep verdict. The Linux runs suggest that the JIT host with Workstation GC will still be above
1.5× Reverb under broadcast on the Mac (Reverb is at 22.9 KB per connection), and that the Native AOT host is the
candidate to meet it.

## 2026-12-17 · P4 benchmarks (macOS)

**Status: kept for the recommended configuration, a Native AOT host with Workstation GC. The JIT hosts still miss.**
Run on `1966a80`, on the Apple M1 Pro of the earlier rounds (official SDK 10.0.405, runtime 10.0.16, Release). The run
used `scripts/bench/run-m12-soak.sh` with `SOCKETS=900 CHANNELS=10 RATE=10 MINUTES=10`, one target after another,
with Reverb 1.15.0 rerun the same day as the reference. Evidence:
[`docs/evidence/p4-bench/macos/`](../evidence/p4-bench/macos/README.md#1-m12-broadcasting-10-minute-soak-against-reverb).

| Server | Settled / conn | Under broadcast / conn (min 1 → 10) | vs Reverb, settled / min 10 | P50 / P99 vs Reverb | CPU vs Reverb |
|---|---:|---|---:|---:|---:|
| Reverb 1.15.0 | 22.3 KB | 22.8 → 22.8 KB | 1.00× / 1.00× | 9.70 / 21.37 ms | 48.2 s |
| **Native AOT, Workstation GC** | 20.6 KB | 26.2 → 31.4 KB (30.8–31.4 from min 2, flat) | **0.93× / 1.38×** | **0.49× / 0.68×** | 0.74× |
| JIT, Workstation GC | 29.7 KB | 40.1 → 46.9 KB | 1.33× / 2.06× | 0.49× / 0.61× | 0.86× |
| JIT, Server GC | 28.4 KB | 41.4 → 83.5 KB, rising | 1.27× / 3.67× | 0.47× / 0.60× | 0.87× |

Every event reached every socket in all four runs.

- **Against the keep criterion:** memory and latency within 1.5× Reverb, and memory per connection flat over the
  soak.
  - The recommended configuration (P4's guidance: Workstation GC, Native AOT) meets all of it: 1.38× under
    broadcast, flat after the first-broadcast jump at minute 2, and P99 0.68×.
  - The JIT host with Workstation GC does not: 2.06× (P1: 2.18×), still drifting up.
  - Nor does Server GC: 3.67× and rising, the gen0 budget effect described above (P1: 4.76×).
- **Verdict:** M12 is **kept for a standalone broadcasting host published with Native AOT and Workstation GC**, which
  the broadcasting guide already recommends. A JIT host, with either GC, stays above 1.5× Reverb's memory per
  connection, which remains a documented limit. Latency is better than Reverb's in every configuration.

## 2026-12-18 · P5: the JIT hosts' memory

**Status: one code fix and a measured recommendation for JIT hosts. On Linux, nothing in LaraNet grows over the
soak. The macOS rerun against Reverb is pending, and only it can say which JIT configuration meets 1.5×.** The P4
macOS round kept M12 for a Native AOT host with Workstation GC (1.38× Reverb, flat). The JIT hosts missed:
Workstation GC 2.06× (40.1 → 46.9 KB per connection, slowly rising), Server GC 3.67× (rising about 4.7 KB a minute).
P5 split the JIT hosts' memory into its parts, fixed what was LaraNet's, and measured the runtime settings. Linux
evidence: [`docs/evidence/p5-m12/`](../evidence/p5-m12/README.md).

**How it was measured** (Linux, i9-14900HX, Release, runtime 10.0.15). The soak harness ran at the macOS round's load
(900 sockets, 10 channels, 10 events/s) for 4 minutes, with the server pinned to CPUs 0-3 and the client to 4-7. Every
10 s, the server's `/proc/<pid>/smaps` was split into:
- the GC's reserved range;
- the C allocator (`[heap]` and glibc's 64 MB arenas);
- the double-mapped executable memory (`/memfd:doublemapper`: the JIT's code heap and the executable loader heaps);
- file-backed images (`.dll` and `.so` pages touched);
- everything else (thread stacks, other loader heaps).

The host's `stats` line now also prints the heap after the last GC, fragmentation, the JIT's compiled methods, IL bytes
and time, and the thread pool's thread count (the process's thread count with `STATS_THREADS=1`). In addition:
- `DOTNET_JitStdOutFile` with `JitDisasmSummary` listed every method the JIT compiled;
- `dotnet-gcdump` was taken at 900 settled sockets;
- one run used 1,800 sockets, to separate the per-connection cost from the fixed one.

**What the JIT host's memory is.** Growth from idle to the end of the 4-minute soak, Workstation GC, before the fix:

| | Total | GC range | C allocator | Code heap | Images | AOT host, same load |
|---|---:|---:|---:|---:|---:|---:|
| Growth from idle (MB) | 54.2 | 26.5 | 10.3 | 5.2 | 11.7 | 33.2 in all |

- **Much of it is a fixed cost, not a per-connection one.** At 1,800 sockets the settled figure is 28.1 KB per
  connection, against 38.2 KB at 900. The marginal cost of a settled connection is 18.0 KB; about 18 MB is paid once,
  when the first connections arrive, and the soak divides it by the number of sockets.
- **The JIT's native memory.** In the first 90 s of a soak the JIT compiled 3,750 methods:
  - about 1,900 were tier-1 recompilations of hot base library and ASP.NET Core methods;
  - about 1,300 were framework methods with no usable precompiled code (mostly generic instantiations), compiled at
    tier 0;
  - about 530 were LaraNet's;
  - about 1,560 of all these compilations were instrumented for dynamic PGO.

  The JIT's working memory comes from the C allocator, which keeps it: that is the 10.3 MB, next to 5.2 MB of
  compiled code. The Native AOT host has neither.
- **The slow rise on Workstation GC is the JIT's, not a leak.**
  - After the first minute, the C allocator kept growing (10.4 → 12.4 MB over minutes 2–4) as late methods reached
    their recompilation threshold. It stays flat when tiered compilation is off (1.2 MB in all).
  - The managed heap is flat. With `GCgen0size=0x200000` (a collection every 30 s), the heap after each collection
    stayed at 13.7 MB through the soak, so nothing is retained per delivery or per minute.
  - The fan-out allocates about 670 B per event (the encoded frame), and nothing per delivery.
- **Server GC never collected** during the 4-minute broadcast (DATAS, the .NET 10 default). Its RSS rises at the
  allocation rate, about 4.2 MB a minute: the slope the Mac showed.
- **Settled connections, managed** (`dotnet-gcdump`, 900 sockets): 12.1 MB, 13.4 KB per connection, about 10 KB of it
  Kestrel's (`Http1Connection`, two `Pipe`s, request and response headers, the socket's receiver and sender). LaraNet's
  share was about 2.3 KB. Of that, each connection kept a linked `CancellationTokenSource` for the send timeout, with
  its timer queue entry and registration, plus `Task.Run`'s wrapper around the writer loop.

**Code change** (`ServerConnection`):
- **The send timeout is armed only while a write is pending.** A write to the upgraded stream almost always completes
  at once (it is copied into the transport's pipe). The writer loop now passes the connection's own token. Only a
  write that is still pending arms a timer for `SendTimeout`, and the connection creates that timer on its first such
  write and reuses it. When the timer fires, it counts the send timeout and aborts the connection, which fails the
  pending write, as the linked token's cancellation did. A settled connection now holds no timer (unless a write to it once had to wait), no linked
  `CancellationTokenSource` and no registration, and a delivery no longer re-arms a timer. Before, each delivery took
  the timer queue's lock twice.
- **The writer loop starts directly**, not through `Task.Run`. It runs only until its first wait: the queue holds at
  most `connection_established`, a write that completes at once.

| (Linux, Release, minimum of warmed-up rounds) | Before | After | Test bound |
|---|---:|---:|---:|
| Managed bytes per settled `ServerConnection` alone (no Kestrel, 1,000 connections, best of 3 rounds) | 1,674–1,681 | 1,360–1,361 | 1,520 |
| Managed bytes per settled connection end to end (server and raw client socket, 300 connections, best of 3 rounds) | 14,526–14,556 | 14,220–14,350 | 15,000 |
| Fan-out, B per delivery (64 subscribers) | 10.7–10.9 | 10.5–10.7 | 40 |
| HTTP trigger, B per event | 5,416 | 5,416 | 6,400 |

The end-to-end figure includes Kestrel's 10 KB, and a round of it can come out about 800 B low, on the old code as
on the new: the best of three rounds cannot reliably tell the 0.3 KB apart. So the settled-connection test in
`P4BroadcastFanOutAllocationTests` takes the best of three rounds with a bound of 15,000 B (it was 16,200, on one
round), to catch a regression of a kilobyte or so. The revert check is `P5ServerConnectionRetentionTests`: it runs
1,000 `ServerConnection`s over a stream whose writes complete at once and whose reads wait, as an idle socket does,
and measures their state to a few bytes. With `ServerConnection` reverted it fails at 1,674–1,681 B (bound 1,520).

The behaviour tests pass on the old and the new code:
- `BroadcastSendTimeoutP5Tests`, over real sockets: a subscriber that stops reading is dropped after the send
  timeout, counted once, and not as over capacity, while a reader on the same channel gets every event and stays
  subscribed; readers that keep up are never counted, with a 100 ms timeout and pauses between bursts.
- `ServerConnectionSendTimeoutTests`, over a stream whose writes the test controls: writes that each wait less than
  the timeout, for longer than it in all, are never counted; a write stuck after such writes still times out (the
  timer is re-armed); a write that never completes is counted once and drops the transport; a write that ignores cancellation and completes late still ends the connection; an abort, or an
  over-capacity close, during a pending write is not a send timeout, even after the timeout has passed; a timeout
  that races the write completing ends cleanly 200 times; and a first write that waits does not hold up the caller
  of `RunAsync`, now that the writer loop starts without `Task.Run`. A thread-pool stall as long as the timeout
  times a write out, on a CI runner as in production, so the tests that expect no timeout check how long each write
  could have kept the timer armed, and try again after an attempt that stalled.

**Runtime settings for a JIT host, measured** (new code, Workstation GC, KB per connection; "growth" is from idle to
the end of the soak, in MB):

| Host | Settled | Broadcast, 30 s → 4 min | Growth | C allocator | Code heap | CPU, steady minutes |
|---|---:|---|---:|---:|---:|---:|
| JIT, defaults | 36.4 | 46.8 → 58.2 | 52.1 | 8.9 | 5.3 | 3.1–3.8% of a core |
| ReadyToRun, `TieredPGO` off | 37.5 | 45.8 → 57.1 | 51.2 | 8.4 | 3.7 | |
| ReadyToRun, QuickJit and `TieredPGO` off | 34.9 | 41.0 → 53.3 | 47.8 | 5.5 | 3.5 | |
| **ReadyToRun, tiered compilation off** | **31.0** | **34.9 → 44.9** | **40.3** | **1.2** | **1.8** | 3.9–4.5% |
| Native AOT | 23.7 | 26.7 → 38.1 | 33.2 | 0.5 | 0 | 3.1–3.4% |

- **ReadyToRun with tiered compilation off** takes about 11 MB off the JIT host (10.6–11.8 MB between the two pairs of runs; 11–13 KB per connection at 900 sockets).
  It leaves the code heap and the C allocator near the Native AOT host's, and they stop growing after the first
  broadcast. What still moves is the GC's gen0, as on the Native AOT host: on this machine every host, AOT included,
  rises by about 4 KB per connection at minute 4, when gen0 runs into pages it has not touched before. The remaining gap to Native AOT is mostly image pages (11 MB against 6.7 MB) and the GC's timing. The
  cost is CPU: precompiled code is not recompiled for the load. The P5-code runs, side by side, used about 25% more
  CPU per event (3.9–4.5% of a core against 3.1–3.8%). The earlier pair on the P4 code (`base-wks`, `wks-r2r-tc0`)
  showed the opposite, because the Linux CPU figures moved with the machine's frequency between runs; so the cost is
  expected but its size is not settled, and the Mac round measures it.
- **Each setting alone, or with tiered compilation on, saves 1–5 MB**, within the 2–3 MB noise between runs:
  ReadyToRun alone, `TieredPGO` off, both, or QuickJit off as well. Tiered compilation off without ReadyToRun saves
  about 8 MB: everything that is not precompiled is then compiled optimized, which takes longer.
- **Composite ReadyToRun** of a self-contained app (the framework compiled with the app) was not measured. The
  shared framework is already ReadyToRun.

**Server GC settings, measured** (P4 code unless marked; the code fix does not change the GC's behaviour):

| Server GC | Broadcast, 30 s → 4 min (KB/conn) | Collections |
|---|---|---:|
| Defaults (DATAS) | 46.9 → 65.5, +2.4 every 30 s | none during broadcast |
| `GCConserveMemory=7` | 47.6 → 65.3 | none |
| DATAS off, `GCgen0size=0x400000` (4 heaps) | 60.7 → 64.1 | none |
| DATAS off, `GCHeapCount=1` | 48.5 → 60.3 | none |
| DATAS off, `GCHeapCount=1`, `GCgen0size=0x400000` (P5 code) | 46.5 → 64.4 | none |
| `GCHeapHardLimit=0x5000000` (80 MB) | 47.6 → 54.2 at 2 min, then 54.4, 54.6 | 2 |
| `GCHeapHardLimit=0x2000000` (32 MB, P5 code) | 47.2 → 49.3 at 2 min, then 48.2, 51.4 | 8 |

Only the hard limit makes Server GC level off: under a limit the GC keeps gen0's budget small (about 6–7 MB with
80 MB), so it collects every minute or two (every 30 s with 32 MB), with no visible cost in latency. But a hard limit is a ceiling: past it the
process fails with `OutOfMemoryException`, so it has to be sized from the connection limit. DATAS ignores
`GCgen0size` and `GCgen0MaxBudget`. With DATAS off, Server GC did not collect in four minutes either, even with one
heap and `GCgen0size` set. `GCConserveMemory` only changes gen2 compaction.

**What ships.**
- **The code fix** above.
- **No runtime setting changes in LaraNet.** GC, tiered compilation and ReadyToRun are the application's
  choices, process-wide, and an in-app server shares its process with the web app. The
  [broadcasting guide](../guide/broadcasting.md) now recommends, for a standalone host where memory per connection
  matters:
  1. Native AOT with Workstation GC;
  2. or, on the JIT, `PublishReadyToRun` with `TieredCompilation` off, still with Workstation GC;
  3. and, if Server GC is required, a `GCHeapHardLimit` sized from the connection limit.
- **How ReadyToRun ships: through the app's publish, not the package.** `<PublishReadyToRun>` with a runtime
  identifier compiles LaraNet.Core and every other assembly of the app for that platform. ASP.NET Core's shared
  framework already ships ReadyToRun. A ReadyToRun image is specific to one OS and architecture. The `LaraNet.Core`
  package would have to carry one per runtime identifier under `runtimes/<rid>/lib/net10.0/`: five copies of a
  5 MB image instead of one 1.6 MB IL assembly. Those are used only when the app restores for a runtime identifier,
  which is exactly when `PublishReadyToRun` is available anyway. So the package stays IL only.
- **The soak harness** has two new targets: `laranet-r2r` (ReadyToRun, tiered compilation off, Workstation GC) and
  `laranet-r2r-tc` (ReadyToRun, tiered compilation on), both set by `run-m12-soak.sh` for that target only. The
  Publishing sample mounts the server in its web app, which keeps Server GC and tiered compilation, so none of these
  settings apply to it.

**Against the keep criterion** (memory within 1.5× of Reverb and flat; Reverb was 22.8 KB per connection on the Mac):
- **Native AOT with Workstation GC:** met on the Mac in P4 (1.38×, flat). The code fix takes about 0.3 KB more off
  each connection.
- **JIT, ReadyToRun with tiered compilation off, Workstation GC:** its native memory is flat on Linux after the
  first broadcast; the managed heap moves as the Native AOT host's does. On
  Linux it closes about 60% of the gap between the JIT and the Native AOT host. Carried over to the Mac's gap (46.9
  against 31.4 KB), that gives about 37–38 KB per connection (1.65×). Taking off the same 11–13 KB the JIT host lost
  on Linux gives about 34–36 KB (1.49–1.57×), at the edge of the criterion. **Not decided until the Mac round.**
- **JIT with default settings, Workstation GC:** still misses. The code fix is worth about 0.3 KB per connection
  against the 13 KB needed.
- **Server GC with default settings:** still misses, and still rises: it does not collect.
- **Server GC with a hard limit:** level on Linux, but at the JIT's level, about 49–55 KB per connection. That will
  not be within 1.5× on the Mac without the JIT settings as well.

**Pending.** The macOS rerun of the 10-minute soak against Reverb:
`TARGETS="reverb laranet-aot laranet-r2r laranet-wks laranet" SOCKETS=900 CHANNELS=10 RATE=10 MINUTES=10`.

## 2026-12-20 · Benchmarks (Linux)

**Status: benchmarks run; revise (all four LaraNet configurations exceed 1.5× Reverb's per-connection delta RSS on Linux, though `laranet-aot` uses 0.66× Reverb's total RSS and every configuration beats Reverb by 3–3.6× on latency).** Run on `8aec77a` (`src/` unchanged from M27 HEAD) on Intel Core i9-14900HX (36 MiB L3, CPUs 8–9 excluded; server `0-7,10-15`, client `16-31`), NixOS 27.05, Linux `7.3.7-zen1`, .NET SDK `10.0.404` / runtime `10.0.15`, Release builds, using `scripts/bench/run-m12-soak.sh` with `TARGETS="reverb laranet-aot laranet-r2r laranet-wks laranet" SOCKETS=900 CHANNELS=10 RATE=10 MINUTES=10` against Laravel Reverb `1.15.0` (PHP `8.4.28` via `nix shell nixpkgs#php84`). Evidence: [`docs/evidence/m12-bench/linux/`](../evidence/m12-bench/linux/README.md).

| Server | Idle / End RSS | Settled / Min-10 delta per conn | vs Reverb (Total / Settled / Min-10 delta) | P50 / P99 vs Reverb | CPU vs Reverb |
|---|---:|---|---:|---:|---:|
| Reverb 1.15.0 (PHP 8.4) | 64.9 / 84.2 MiB | 21.43 / 21.91 KiB (flat) | 1.00× / 1.00× / 1.00× | 6.042 / 7.905 ms | 33.76 s |
| `laranet-aot` (Native AOT, WKS GC) | 11.7 / 56.0 MiB | 24.22 / 50.32 KiB (+12.5 MiB step min 4–6, then flat 49.5–50.3) | **0.66×** / 1.13× / **2.30×** | **0.29× / 0.28×** | **0.74×** |
| `laranet-r2r` (ReadyToRun, TC=0, WKS GC) | 48.7 / 99.1 MiB | 30.92 / 57.27 KiB (+12.8 MiB step min 4–6, then flat 56.5–57.3) | 1.18× / 1.44× / **2.61×** | **0.34× / 0.33×** | **0.95×** |
| `laranet-wks` (JIT, WKS GC) | 45.5 / 111.4 MiB | 35.15 / 75.00 KiB (+13.3 MiB step min 4–6, then drifting) | 1.32× / 1.64× / **3.42×** | **0.29× / 0.28×** | **0.77×** |
| `laranet` (JIT, Server GC) | 46.9 / 129.3 MiB | 35.02 / 93.73 KiB (rising +4.8 KiB/conn/min) | 1.54× / 1.63× / **4.28×** | **0.29× / 0.29×** | **0.81×** |

Every run delivered all 540,180 / 540,180 events with zero errors and zero socket closes.

- **Diagnosed cause of the Linux memory gap:**
  - Live managed heap after GC stays flat at **12.3–13.9 MiB** across all 900 sockets (~14–15 KiB/conn; zero leak).
  - The shared **+12.5–13.3 MiB step at minutes 4–6** in `laranet-aot`, `laranet-r2r`, and `laranet-wks` is .NET Workstation GC sizing its gen0 budget from the i9-14900HX's **36 MiB L3 cache** (~24 MiB gen0 budget): in `laranet-r2r-server.log`, `committed` steps from `23.0 → 35.8 MiB` at GC #2 (`t≈360 s`), after which both `laranet-aot` and `laranet-r2r` plateau (`+0.2 KiB/conn/min` over minutes 6–10). On Apple M1 Pro (P4), the smaller L3 kept gen0 small enough for `laranet-aot` to settle at `31.4 KiB/conn` (`1.38×` Reverb).
  - Demand-paged binary pages touched after the `11.7 MiB` idle sample (~5–6 MiB on `laranet-aot`) plus ~18 MiB of fixed first-connection Kestrel/runtime structures amortized over 900 sockets keep `laranet-aot` at `34.9–35.3 KiB/conn` (`1.59–1.61×`) even before the minute 4–6 gen0 step — even though `laranet-aot`'s **total RSS (56.0 MiB)** is 34% below Reverb's (84.2 MiB).
  - `laranet-r2r` freezes `jitMethods` at `523` from minute 1, eliminating the tiered-JIT drift of `laranet-wks` (`-17.7 KiB/conn` at minute 10), while `laranet` (Server GC with DATAS) defers its first broadcast GC to `t=570 s` (`committed` `16.1 → 53.3 MiB`) and climbs linearly to `93.73 KiB/conn`.
- **Verdict:** On Linux, **revise** for all four configurations under the strict `1.5×` Reverb delta-RSS/conn criterion (`laranet-aot` 2.30×, `laranet-r2r` 2.61×, `laranet-wks` 3.42×, `laranet` 4.28×; macOS P4 kept `laranet-aot` at `1.38×`). Latency (`0.28–0.33×` P99), CPU (`0.74–0.95×`), and delivery (100%) pass across every configuration, and `laranet-aot`'s absolute RSS (56.0 MiB) is `0.66×` Reverb's.

## `perf-revise` follow-up (Linux GC tuning analysis)

Evidence: [`docs/evidence/perf-revise/README.md`](../evidence/perf-revise/README.md#5-m12-broadcasting-memory-on-linux-short-90s-soak--900-sockets-10-channels-40-eventss).

- **Short controlled experiments (90s @ 40 events/s = 324,180 delivered messages, 900 sockets, 10 channels — equivalent to ~6 minutes of 10 events/s allocation):**
  - `laranet-aot` default (`DOTNET_gcServer=0`): settled 33,968 KB (25.0 KB/conn) → end 55,744 KB (49.8 KB/conn, **1.99×**, climbing); max latency 29.8 ms.
  - `laranet-aot` with `DOTNET_GCgen0size=0x200000`: **ignored** by Native AOT's `rhconfig` hex parser (identical 55,936 KB / 2.01×).
  - **`laranet-aot` with `DOTNET_gcServer=0 DOTNET_GCgen0size=200000` (2 MiB, hex without `0x`):** settled 35,516 KB (27.0 KB/conn) → end **38,408 KB (30.3 KB/conn, 1.12×**, +4 KB in the final 30s); P50 1.37 ms, P99 2.53 ms, max **13.6 ms**.
  - `laranet-wks` (JIT) with `DOTNET_gcServer=0 DOTNET_GCgen0size=0x100000 DOTNET_GCConserveMemory=9` (60s): `committed` flat at **20.4 MiB** (vs 60.8 MiB default), end/settled **1.29×**.
- **Runtime verification (.NET 10.0.15, reading `GC.GetConfigurationVariables()` and `GC.CollectionCount(0)` across 64 MiB of allocations):**
  - Default (`ServerGC=true` in project): `ServerGC=True`, `HeapCount=30`, `GCGen0MaxBudget=209715200` (200 MiB) on both JIT and Native AOT.
  - `DOTNET_gcServer=0 DOTNET_GCgen0size=200000` (unprefixed hex): `ServerGC=False`, `HeapCount=1`, `GCGen0MaxBudget=6291456` (6 MiB), 32 Gen0 collections (~2.00 MiB budget), `TotalCommitted=2.09–2.15 MiB` on **both** JIT and Native AOT.
  - `DOTNET_gcServer=0 DOTNET_GCgen0size=0x200000` (`0x`-prefixed): works on CoreCLR JIT, but **silently ignored on Native AOT** (`GCGen0MaxBudget=18874368`, only 3 Gen0 collections, ~21.3 MiB budget, `TotalCommitted=18.09 MiB`).
- **Recommendation & trade-offs:**
  1. Document **`DOTNET_gcServer=0`** + **`DOTNET_GCgen0size=200000`** (unprefixed hex, working on both CoreCLR JIT and Native AOT) in [`docs/guide/broadcasting.md`](../guide/broadcasting.md) for standalone Linux broadcasting hosts with large L3 caches. Trade-offs: caps RSS and reduces tail GC pause spikes on low-allocation broadcast fan-out, but increases Gen0 collection frequency (hurting CPU/throughput on high-allocation HTTP/API hosts) and has little effect on small-L3 hosts; do not apply to in-app `MapBroadcastServer` web hosts.
  2. In the confirming 10-minute quiet-round soak, test `DOTNET_gcServer=0 DOTNET_GCgen0size=200000` against Reverb and record both total RSS and `RssAnon`/`heapAfterGc` (since `(RSS_end - RSS_idle) / 900` also folds one-time demand-paged `RssFile` code pages into per-connection memory).
- **Status:** Analysis, verified runtime format, and trade-offs recorded; **10-minute confirming soak awaits the next quiet benchmark round**.

## 2026-12-21 · Benchmarks (Linux, after the performance pass)

**Verdict: Kept (standalone Native AOT with the guide's recommended GC settings; default/JIT caveats kept visible).** Run on `3ae2a94` (including `1cbcb85`) on the quiet Linux benchmark machine (Intel Core i9-14900HX, 36 MiB L3, CPUs 8–9 excluded; server `0-7,10-15`, client `16-31`, NixOS 27.05, Linux `7.3.7-zen1`, .NET SDK `10.0.404` / runtime `10.0.15`, Release). Two full 10-minute soaks (`TARGETS="reverb laranet-aot laranet-r2r laranet-wks laranet"`, `SOCKETS=900 CHANNELS=10 RATE=10 MINUTES=10`, 540,180 / 540,180 delivered with 0 errors in all 10 runs): Pass 1 with defaults (reproducing Round 1), and Pass 2 with the exact GC settings recommended in [`docs/guide/broadcasting.md`](../guide/broadcasting.md) (`DOTNET_gcServer=0 DOTNET_GCgen0size=200000` on Workstation GC hosts, `DOTNET_gcServer=1 DOTNET_GCHeapHardLimit=0x5000000` on Server GC `laranet`, server-only). Evidence: [`docs/evidence/m12-bench/linux-2/`](../evidence/m12-bench/linux-2/README.md).

| Server | Pass 1 Defaults (End RSS / Min-10 delta / vs Reverb) | Pass 2 Guide GC (End RSS / Min-10 delta / vs Reverb) | Pass 2 P50 / P99 (vs Reverb) | Pass 2 CPU (vs Reverb) |
|---|---|---|---|---|
| Reverb 1.15.0 (PHP 8.4) | 84.1 MiB / 21.88 KiB / 1.00× (flat) | 84.1 MiB / 21.80 KiB / 1.00× (flat) | 6.015 / 7.843 ms (1.00×) | 33.46 s (1.00×) |
| **`laranet-aot`** (`GCgen0size=200000`) | 56.2 MiB / 50.34 KiB / 2.30× | **38.9 MiB (0.46×) / 30.76 KiB / 1.41× (flat)** | **1.735 / 2.221 ms (0.29× / 0.28×)** | **25.46 s (0.76×)** |
| `laranet-r2r` (`TC=0`, `GCgen0size=200000`) | 99.0 MiB / 57.11 KiB / 2.61× | **81.4 MiB (0.97×) / 36.78 KiB / 1.69× (flat)** | 2.058 / 2.575 ms (0.34× / 0.33×) | 33.40 s (1.00×) |
| `laranet-wks` (`GCgen0size=200000`) | 114.6 MiB / 78.62 KiB / 3.59× | 95.9 MiB (1.14×) / 57.64 KiB / 2.64× (JIT drift) | 1.716 / 2.255 ms (0.29× / 0.29×) | 27.38 s (0.82×) |
| `laranet` (`GCHeapHardLimit=0x5000000`) | 131.3 MiB / 96.02 KiB / 4.39× | 111.3 MiB (1.32×) / 73.96 KiB / 3.39× (slower rise) | 1.736 / 2.238 ms (0.29× / 0.29×) | 27.08 s (0.81×) |

- **Memory rule (≤ 1.5× Reverb and flat):** `laranet-aot` with `DOTNET_gcServer=0 DOTNET_GCgen0size=200000` (unprefixed hex, required by Native AOT's `rhconfig`) eliminates the minute 4–6 L3-sized Gen0 step (`−17.3 MiB` RSS, `−38.9%` delta RSS/conn), settling flat at **30.76 KiB/conn (`1.41×` Reverb)** and **38.9 MiB total RSS (`0.46×` Reverb)** with negligible latency/CPU cost (`+0.03 ms` P99, `+0.8%` CPU). This matches macOS P4 (`1.38×`), so M12's recommended standalone Native AOT deployment now passes on both Linux and macOS.
- **Remaining caveats:** default GC without `DOTNET_GCgen0size=200000` reproduces Round 1 (`2.30×` on 36 MiB-L3 Linux), and JIT hosts remain above `1.5×` delta RSS/conn even with the guide settings (`laranet-r2r` `1.69×` flat / `0.97×` total RSS, `laranet-wks` `2.64×`, `laranet` Server GC `3.39×`), though all beat Reverb by 3–3.5× on P99 latency.

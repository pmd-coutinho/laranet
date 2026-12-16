# Where LaraNet's broadcasting differs from Laravel and Reverb

Every known difference between LaraNet's broadcasting (M12) and the references:
- Laravel Reverb 1.15.0 for the websocket server and its HTTP API;
- `laravel/framework` v13.46.0 (`illuminate/broadcasting`) for the broadcasting API and `/broadcasting/auth`;
- `inertia-laravel` 3.8.0 for live props.

The D-numbered entries come out of the differential run in
[`conformance/broadcast`](../../conformance/broadcast/README.md). `expected-differences.json` lists them, and the run
fails on anything else. The other entries were found reading the reference source, and most have a test. The
protocol itself is in [protocol.md](../guide/broadcasting-protocol.md) and the API mapping in [parity.md](broadcasting.md).

## Websocket server (against Reverb)

| # | Reverb | LaraNet | Why |
|---|---|---|---|
| D1 | After a `pusher:error` that ends the connection (4001 unknown app, 4004 over connection quota, 4009 origin not allowed), it drops TCP, so the client sees close code 1006 | Sends the same error, then a close frame carrying the Pusher code | The Pusher protocol defines the close codes so clients know whether to reconnect: 4000–4099 never, 4100–4199 after a back-off, 4200–4299 at once. With 1006, pusher-js reconnects forever to an unknown app |
| D2 | Frames to different sockets come out in the order its one thread wrote them | Frames to *different* sockets can swap places (each socket has its own send queue and writer) | The order per socket and per channel is kept, which is all a client can observe. `compare.mjs` accepts only this reordering |
| D3 | `terminate_connections` drops TCP (1006) | Close frame 1000 | A clean close; the client is told the server ended it |
| D4 | With `terminate_on_limit`, a rate-limited connection is dropped silently (the client sees 1006 and reconnects) | Sends `pusher:error` 4301 `Rate limit exceeded`, then closes with **4100** | The client learns why, and still reconnects: pusher-js backs off and reconnects on 4100–4199, but gives up for good on 4300 and above. An earlier build closed with 4301 and stopped realtime in that tab until a reload (MIN-3 of the M12 review; `MIN3_pusher_js_reconnects_after_a_rate_limit_termination` runs the pinned pusher-js). Without `terminate_on_limit` both send the 4301 error and keep the connection |
| D5 | Stores a public channel's `channel_data` unverified, and copies its `user_id` into client events relayed in `members` mode | Ignores `channel_data` on public and cache channels (it is not signed there), so a relayed client event carries no `user_id` | Reverb's own comment calls that field "the authenticated user_id"; on a public channel any client could claim any id. Client events on public channels are still relayed, as in Reverb |
| — | Has no send-queue bound: a slow reader grows server memory (ReactPHP buffers) | Each connection's queue is bounded (1 MiB / 1,000 messages, and a 10 s write timeout). Over the bound: `pusher:error` 4100 `Over capacity`, close 4100 | The roadmap's "a slow client can never grow memory". 4100 is Pusher's "over capacity, reconnect after a back-off" |
| — | No limit on presence members | `max_presence_members` (default 100, counted in users, across nodes); over it, `subscription_error` `LimitReached` | Bounds the member list every subscriber receives. Set 0 for no limit |
| — | `GET /apps/{id}/channels` lists channels in subscription order | Sorted by name (ordinal) | Deterministic across nodes, where there is no single subscription order |
| — | `GET /apps/{id}/connections` counts connections subscribed to at least one channel | The same on one node. With Redis or PostgreSQL scaling it counts all open connections on live nodes | The shared counters are kept per connection, not per subscription. Reverb's scaling mode asks every node instead |
| — | When a node dies, its presence members stay in the member list | Each node refreshes a liveness entry. A live node removes a dead node's members and broadcasts `member_removed` once the entry expires (15 s by default) | The roadmap's "presence membership stays correct when a node dies" |
| — | Presence lives in each node's memory, so a node that loses Redis for a while loses nothing | A node whose heartbeat lapses past the TTL (a partition from the store, a long pause) is reaped like a dead one, and its users are announced as gone. When it heartbeats again it learns it was reaped, writes its members and counts back from memory and announces its still-connected users with `member_added`, to every socket. Clients see the users leave and come back | A live node cannot be told apart from a dead one by the others. The restore makes membership right again within one heartbeat (MAJ-2 of the M12 review) |
| — | No node liveness | **Redis and clock skew:** a node's liveness score is its own clock plus the TTL, and the reaper compares it with the reaper's clock. A node whose clock lags the others' by more than the TTL (15 s by default) is reaped on every reaper cycle and restored on every heartbeat, so its users flap (`member_removed`, then `member_added`). PostgreSQL uses the database's `now()` on both sides and is not affected | Keep node clocks in sync (NTP), or use a longer `NodeTimeToLive`. Before the restore existed, such a node lost its members for good (Verification 1 of the M12 review) |
| — | One process: a failing store is not a concern | When Redis or PostgreSQL fails, a closing connection still leaves every channel on its node; the shared-store leave is retried on the maintenance timer and the heartbeat. A message whose handling fails (a failed publish, join or leave) answers `pusher:error` 4200, as Reverb's `Server::error` does for any exception, and the connection stays open | MAJ-1 of the M12 review |
| — | A websocket upgrade answers with `X-Powered-By: Laravel Reverb` | `X-Powered-By: LaraNet` | Not pretending to be Reverb |
| — | `max_request_size` bounds the whole buffered request, headers included | Bounds the body; Kestrel's own limits cover the headers | |
| — | Node messages are PHP-`serialize`d over Redis channel `reverb` | LaraNet's own JSON envelope (the channel name is configurable, default `reverb`) | Reverb and LaraNet nodes cannot share a Redis channel; nobody needs to mix them |
| — | Scales through Redis only | Redis or PostgreSQL `LISTEN/NOTIFY` (payloads over 7,900 bytes go through a table) | The roadmap's option for apps without Redis |

Matching behaviour that looks surprising: Reverb (and LaraNet) accept a presence subscription without `channel_data`
(the member list is then empty, count 0). Client events on a public channel are relayed to its other subscribers
(the Pusher protocol rejects them; Reverb does not check the channel type), without a `user_id` in LaraNet (D5). With
`accept_client_events_from: all`, a client event is relayed exactly as the client sent it, any `user_id` field
included, on both servers: only `members` mode on a private or presence channel gives a trustworthy `user_id`. A
message over `max_message_size` closes with 1009 and no `pusher:error`.

A private or presence subscribe without `auth`, and a connection without an `Origin` header to an app whose
`allowed_origins` is not `*`, get `pusher:error` 4009 on both servers (`Connection is unauthorized`, and
`Origin not allowed` followed by D1's close). The differential checks both (`privateChannel[2]`, `origins[0]`), and so
do `Private_and_presence_subscribes_without_auth_are_refused_with_4009_and_the_connection_stays_usable` and
`A_connection_without_an_origin_header_is_refused_with_4009_when_origins_are_restricted`. Reverb reaches 4009 by
passing `null` to PHP's `explode()` (in `Str::after`) and `parse_url()`, which raises a deprecation. Laravel only logs
deprecations. But once Collision has rendered a console exception, Whoops is PHP's error handler and throws them, and
Reverb then answers both with its catch-all 4200 `Invalid message format`. That happened in the R1 re-run of the
differential (see [conformance/broadcast](../../conformance/broadcast/README.md)). It is a fault of that Reverb
setup, not a behaviour to copy, so LaraNet always answers 4009.

## `/broadcasting/auth` and channel rules (against Laravel)

| Laravel | LaraNet | Why |
|---|---|---|
| A missing or malformed `socket_id` or `channel_name` makes pusher-php-server throw: 500 | 400 | A client error is the honest status |
| A public channel name is signed if a channel rule matches it | Public channels answer 403 | Public channels need no signature. Signing them only invites confusion |
| A rule result that PHP finds falsy (`[]`, `""`, `0`, `"0"`) is no decision: the next rule is tried, then 403 | The same: `ChannelAuthorization.Member(...)` with falsy member info (an empty object, array, record or string, `0`, `"0"`, `false`) is no decision | An earlier build allowed it (MIN-1 of the M12 review) |
| A gate ability with no policy denies (403) | A generated `[Can]` rule whose model has no registered policy denies (403) | An earlier build answered 500 (NIT-1) |
| Patterns are turned into a regex without escaping, so `orders.{id}` also matches `ordersX1` (`.` is any character) | `.` and other regex characters in a pattern match only themselves; `{x}` matches `[^.]+` as in Laravel | Laravel's behaviour is an accident of `preg_match`. A rule written for `orders.1` is not meant to authorize `ordersX1` |
| `guards` channel option (several auth guards) | Left out | LaraNet has one current user per request |
| `Broadcast::userRoutes()`, `pusher:signin`, user authentication | Left out | Reverb does not serve `pusher:signin`, and Echo does not need it |
| Rule callbacks get the user and route-bound models by reflection | Source-generated `[BroadcastChannel]` classes; lambdas with `ChannelAuthContext` | AOT: no reflection |

## Broadcasting API (against `illuminate/broadcasting`)

| Laravel | LaraNet | Why |
|---|---|---|
| Default event name is the class name, `App\Events\OrderShipped` | The type's full name with `.` and `+` replaced by `\` | The same Echo namespace rule works, with .NET namespaces |
| `PendingBroadcast` sends from its destructor | `PendingBroadcast` is awaited | .NET has no deterministic destructors |
| Queued broadcasts go through the job queue (Redis, database, ...), durable when the queue is | **With the M16 queue registered** (`services.AddQueue(...)`), the same: each queued broadcast is a `BroadcastEventJob` on the default connection (or the event's `BroadcastQueue` queue), durable on `database` and `redis`, with the event's tries and backoff and `failed_jobs`. The channels, name and payload are computed when it is queued, where Laravel serializes the event and computes them in the worker. **Without a queue** the M12 fallback stays: a bounded in-memory queue and a hosted worker, not durable, which logs a startup warning saying so and drops a broadcast when the queue stays full for `QueueFullWait` (1 s) | Computing the payload at enqueue keeps the job free of the event type, so any `IShouldBroadcast` is queued without a generated descriptor. The publishing app registers the database queue when it has a database, so its queued broadcasts (`PostPublished`, `DraftSaved`) are durable there; without a database it keeps the in-memory fallback |
| `ShouldBeUnique`, `afterCommit`, job middleware on broadcast events | Left out | The broadcast job is queued from its own DI scope, so it does not see the caller's transaction; model broadcasts are sent after the commit by the M16 model events instead. Unique broadcasts are possible on M16's unique jobs but not built |
| Payload from public properties by reflection | Source-generated `System.Text.Json` metadata (`BroadcastingOptions.JsonTypeInfoResolver`) or `BroadcastWith()` | AOT. Property names follow the context's naming policy |
| Model broadcasting hooks Eloquent events | **With M16's EF Core interceptors** (`options.AddLaraNetInterceptors(sp)`), the same: an `IBroadcastsEvents` entity broadcasts `created`, `updated` and `deleted` after the transaction commits (or after `SaveChanges` without one). Without them, the app calls `ModelBroadcast.Created(model)` etc. | `trashed` and `restored` need soft deletes, which LaraNet's data layer does not have; call `ModelBroadcast.Trashed/Restored` yourself |
| Broadcast notifications come from the notification system | The `BroadcastNotificationCreated` event is sent directly | LaraNet has no notification system. The event name, channel and payload match, so Echo's `.notification()` works |

## Inertia live props (against `inertia-laravel` 3.8.0)

| inertia-laravel | LaraNet | Why |
|---|---|---|
| An event class without an instance: channels from `broadcastOn()` on an instance made without its constructor | A `Type` gives only the event name, so `channel:` is required (same error message as Laravel when it is missing) | No AOT-safe way to build an object without running its constructor |
| `Inertia::broadcastProps()` resolves props within the current request | `Inertia.BroadcastPropsAsync(services, props)` resolves them in a detached request | Broadcasts are often sent from a worker with no request |

The `liveProps` metadata, the `__inertia.props` payload, merge-prop rejection and the partial-reload rules match the
recorded goldens (`conformance/broadcast/recorded/live-props.json`).

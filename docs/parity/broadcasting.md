# Broadcasting parity with Laravel

The M12 parity table. Each public part of Laravel's broadcasting (`illuminate/broadcasting`: `BroadcastManager`, the
`Broadcast` facade, `PendingBroadcast`, `AnonymousEvent`, the broadcasters, channel classes and channel
authorization), the event contracts, broadcast notifications and model broadcasting has its LaraNet equivalent or the
reason it is left out. The reference is `laravel/framework` v13.46.0 (the version the M11 differential app pins; the
broadcasting code is the same as 12.x) and the [broadcasting documentation](https://laravel.com/docs/12.x/broadcasting).
The server side is in [protocol.md](../guide/broadcasting-protocol.md).

Code: `src/LaraNet.Core/Broadcasting` (namespace `LaraNet.Core.Broadcasting`); the websocket server is
`LaraNet.Core.Broadcasting.Server`; Redis fan-out is the `LaraNet.Broadcasting.Redis` package and PostgreSQL fan-out
`LaraNet.Broadcasting.PostgreSql`. The [M12 decision record](../decisions/2026-12-15-m12-broadcasting.md) explains
the design.

## Rules that apply everywhere

| Laravel | LaraNet | Why |
|---|---|---|
| `Broadcast` facade, `broadcast()` helper | `IBroadcastManager` (singleton, `services.AddBroadcasting(...)`) | LaraNet has no facades; services come from DI |
| `Broadcast::socket()` reads the current request's `X-Socket-ID` | `Broadcasting.Socket(request)` and every `ToOthers(request)` take the request | No ambient request in .NET; LaraNet passes it everywhere else too |
| `PendingBroadcast` dispatches in `__destruct` | `PendingBroadcast` is awaitable: `await broadcasts.Event(e).ToOthers(request);` | No destructors that run at a known time in .NET. Forgetting the `await` is a compiler warning (CS4014) |
| Payload: the event's public properties (reflection), or `broadcastWith()` | The event serialized with source-generated `System.Text.Json` metadata (its public properties), or `BroadcastWith()` | AOT-clean, no reflection. Register the event type in your `JsonSerializerContext` and pass it to `AddBroadcasting(o => o.JsonTypeInfoResolver = ...)`. Property names follow the context's naming policy (camelCase by default) |
| Event name: the class name (`App\Events\OrderShipped`) | The type's full name with `.` replaced by `\` (`Publishing\App\Events\PostPublished`) | Echo's namespace rule then works as in Laravel: `new Echo({namespace: 'Publishing.App.Events'})` and `.listen('PostPublished')` |
| Queued broadcasts go to the queue (`BroadcastEvent` job) | With the M16 queue (`services.AddQueue(...)`): `QueueBroadcastQueue` pushes a `BroadcastEventJob` to the default connection, durable on `database` and `redis`. Without it: a bounded in-process queue (`BroadcastingOptions.QueueCapacity`) drained by `BroadcastQueueWorker` | The job carries the computed channels, name and payload rather than the event. The in-memory fallback is **not durable**, drops when full for `QueueFullWait` (1 s), and warns at startup (see differences.md) |
| `ShouldRescue` swallows broadcast exceptions | `IShouldRescue` marker: the exception is logged and not thrown | Same |
| `ShouldBeUnique` broadcasts | Left out | M16 has unique jobs, but `BroadcastEventJob` does not use them yet |
| `afterCommit` / `ShouldDispatchAfterCommit` | Left out for broadcast events | The broadcast job is queued from its own scope and does not see the caller's transaction. Model broadcasts are sent after the commit by M16's model events |

## Events

| Laravel | LaraNet | Notes |
|---|---|---|
| `ShouldBroadcast` | `IShouldBroadcast` | queued |
| `ShouldBroadcastNow` | `IShouldBroadcastNow` | sent in the calling request |
| `broadcastOn(): Channel\|Channel[]` | `IReadOnlyList<Channel> BroadcastOn()` | Plain strings become public channels (`Channel` converts implicitly from `string`) |
| `broadcastAs()` | `string? BroadcastAs()` (default interface method, `null` = type name) | |
| `broadcastWith()` | `JsonObject? BroadcastWith()` (`null` = public properties) | |
| `broadcastWhen()` | `bool BroadcastWhen()` (default `true`) | Checked when the event is broadcast, as Laravel's dispatcher does |
| `broadcastQueue()` / `$broadcastQueue` | `string? BroadcastQueue` | Picks the named queue of `IBroadcastQueue`; excluded from the payload |
| `broadcastConnections()` / `broadcastVia()` (`InteractsWithBroadcasting`) | `IReadOnlyList<string?>? BroadcastConnections()`, `PendingBroadcast.Via(...)` | |
| `InteractsWithSockets`: `$socket`, `dontBroadcastToCurrentUser()`, `broadcastToEveryone()` | `IInteractsWithSockets { string? Socket }`; `PendingBroadcast.ToOthers(request)` | `socket` is never part of the payload (Laravel pulls it out in the broadcaster) |
| `$tries`, `$timeout`, `$backoff` on the event | `IBroadcastRetry { int Tries; TimeSpan Backoff }` read by the queue worker | |
| `failed(Throwable)` | `IBroadcastFailed.Failed(Exception)` | Called after the last try |
| `middleware()` on the job | Left out | No job middleware in LaraNet |

## The manager (`Broadcast` facade)

| Laravel | LaraNet | Notes |
|---|---|---|
| `Broadcast::connection($name)` / `driver()` | `Connection(string? name)` | Connections are registered with `BroadcastingOptions.AddServer`, `AddPusher`, `AddLog` and `Extend`; `null` always exists. The default is `BroadcastingOptions.Default` (`"null"`, as `BROADCAST_CONNECTION=null`) |
| `Broadcast::event($e)` / `broadcast($e)` | `Event(IShouldBroadcast e)` → `PendingBroadcast` | |
| `PendingBroadcast::toOthers()` | `ToOthers(Request request)` | |
| `PendingBroadcast::via($connection)` | `Via(string connection)` | |
| `Broadcast::queue($e)` | `QueueAsync(IShouldBroadcast e)` | Now-events and `shouldBroadcastNow()` are sent at once |
| `Broadcast::on($channels)`, `private()`, `presence()` | `On(...)`, `Private(name)`, `Presence(name)` → `AnonymousEvent` | |
| `AnonymousEvent::as()`, `with()`, `via()`, `toOthers()`, `send()`, `sendNow()` | `As()`, `With(JsonObject)`/`With<T>(T, JsonTypeInfo<T>)`, `Via()`, `ToOthers(request)`, `SendAsync()`, `SendNowAsync()` | Default name `AnonymousEvent`, as `class_basename` |
| `Broadcast::socket($request)` | `Socket(Request)` | `X-Socket-ID`, case-insensitive |
| `Broadcast::routes()` | `router.MapBroadcastingAuth(...)`: `GET` and `POST /broadcasting/auth` in the web middleware group (session, CSRF) | |
| `Broadcast::userRoutes()` (`/broadcasting/user-auth`) | Left out | Only for `pusher:signin`, which Reverb and LaraNet do not serve |
| `Broadcast::channel($pattern, $callback, $options)` | `BroadcastChannels.Channel<TUser>(pattern, callback)` and source-generated `[BroadcastChannel("posts.{post}")]` classes (`Join` method) | §Channel authorization |
| `Broadcast::extend($driver, $callback)` | `BroadcastingOptions.Extend(name, factory, credentials)` | The credentials sign `/broadcasting/auth` answers when that connection is the default |
| `Broadcast::purge()`, `forgetDrivers()` | Left out | Connections are created once at startup |
| `resolveAuthenticatedUserUsing` | Left out | Only for user authentication (`pusher:signin`) |

## Broadcasters (drivers)

| Laravel driver | LaraNet | Notes |
|---|---|---|
| `reverb` (Pusher API to a Reverb server) | `AddPusher(name, new PusherConnectionOptions { Host, Port, Scheme, ... })` pointed at Reverb | Same wire format; a real Reverb server works as the target |
| `pusher` | `PusherBroadcaster`: `POST /apps/{id}/events`, signed, ≤100 channels per call, encrypted channels one call each, `socket_id` for `toOthers` | Uses `HttpClient`; errors throw `BroadcastException("Pusher error: ...")` as Laravel |
| — | `AddServer(name, app)`: the in-process server (`ServerBroadcaster`), no HTTP hop; fans out through the scaling provider | New: the websocket server runs inside the app. The PoC names this connection `reverb`, the role it plays |
| `log` | `LogBroadcaster`: logs `Broadcasting [event] on channels [a, b] with payload:` and the JSON, at Information | Same message as Laravel |
| `null` | `NullBroadcaster` | |
| `redis` (Laravel Echo Server / socket.io) | Left out | Not the Pusher protocol; Echo's socket.io connector is not in scope |
| `ably`, `mercure` | Left out | Other services' protocols |

## Channels

| Laravel | LaraNet |
|---|---|
| `Channel` | `Channel` (public; `new Channel("orders")`, or a string) |
| `PrivateChannel` | `PrivateChannel` (`private-` prefix) |
| `PresenceChannel` | `PresenceChannel` (`presence-` prefix) |
| `EncryptedPrivateChannel` | `EncryptedPrivateChannel` (`private-encrypted-` prefix); the broadcaster encrypts with XSalsa20-Poly1305 under the connection's 32-byte master key (`AddServer(..., encryptionMasterKey)`, `PusherConnectionOptions.EncryptionMasterKey`) |
| `HasBroadcastChannel` (`broadcastChannel()`, `broadcastChannelRoute()`) | `IHasBroadcastChannel` |

## Channel authorization

| Laravel | LaraNet | Notes |
|---|---|---|
| `POST /broadcasting/auth` with `socket_id` and `channel_name` (form or JSON) | Same; the request must pass the web group (session, CSRF via `X-XSRF-TOKEN` or `X-CSRF-TOKEN`) | Laravel reflashes the session; so does LaraNet |
| Guarded channel (`private-`, `presence-`) without a user → 403 | Same | |
| No rule matches → 403; rule returns `false` → 403 | Same | Laravel tries the next rule when a callback returns `null`; so does LaraNet |
| Private answer `{"auth":"key:hmac"}` | Same | |
| Encrypted answer adds `shared_secret` | Same | |
| Presence answer `{"auth":"...","channel_data":"{\"user_id\":...,\"user_info\":...}"}` | Same; `user_id` is the user's broadcast identifier (`IBroadcastIdentifiable.BroadcastIdentifier`, else `BroadcastingOptions.UserIdentifier(user)`), always a string. `user_info` is left out when the rule's member info is falsy, as Laravel | Encoded with `json_encode` flags 0 (`\/`, `\u00e9`), as Laravel's `JsonResponse` |
| Pattern `orders.{order}`: `{x}` matches `[^.]+`, the whole name must match | Same rule | |
| Implicit model binding (`Order $order`) | The generator binds a `[BroadcastChannel]` `Join` parameter through the registered `IRouteModelBinder<TModel, TKey>`; a binder that returns null denies (403), as Laravel | Same binders as routes |
| Explicit binding (`Route::bind`) | The binder | |
| Policies inside the callback (`$user->can(...)`) | `[Can<TUser>("view", nameof(post))]` on `Join`, or an `IResourcePolicy` parameter | M4 policies |
| Class-based channel (`join` method) | `[BroadcastChannel("pattern")]` class with `Join` | Source-generated: no reflection |
| `guards` option | Left out | LaraNet has one current user per request (`request.GetUser<T>()`) |
| Missing or malformed `socket_id` / `channel_name` | 400 | Laravel's Pusher library throws, which is a 500; a client error is the honest status |
| JSONP `callback` | Left out | |

## Notifications and models

| Laravel | LaraNet | Notes |
|---|---|---|
| `broadcast` notification channel, `toBroadcast()`, `BroadcastMessage`, `BroadcastNotificationCreated` | `await broadcasts.Event(new BroadcastNotificationCreated(notifiable, notification))` sends `Illuminate\Notifications\Events\BroadcastNotificationCreated` on `private-{Type}.{id}` with `id`, `type` and the data | Same event name and channel, so Echo's `.notification()` works. LaraNet has no notifications system; this is the broadcast channel only |
| `receivesBroadcastNotificationsOn()` | `IBroadcastNotifiable.ReceivesBroadcastNotificationsOn` | |
| `broadcastType()` | `IBroadcastNotification.BroadcastType` | |
| Model broadcasting (`BroadcastsEvents` trait, `broadcastOn($event)`, `{Model}Created` etc.) | `ModelBroadcast.Created/Updated/Deleted/Trashed/Restored(model)` sends `{Model}{Event}` on the model's `IHasBroadcastChannel` channel with `{"model": ...}` | Automatic since M16 when the `DbContext` has `AddLaraNetInterceptors(sp)`: `created`, `updated`, `deleted` after the commit. `Trashed`/`Restored` stay manual (no soft deletes). Echo's `.listenToAll` / model listeners work by name |

## Inertia live props

| `inertia-laravel` 3.8 | LaraNet | Notes |
|---|---|---|
| `Inertia::live($value, on:, channel:, throttle:)` | `Inertia.Live(callback, on:, channel:, throttle:)` | `on` is an event name, an event instance (`IShouldBroadcast`), a `Type`, or a list of them; `channel` is a name (public), a `Channel`, or a list |
| `->live(...)` on always, optional, deferred and once props | `.Live(...)` | Merge props throw, as Laravel |
| `liveProps` page field (`{path: {listeners: [{channel: {name, type}, events}], throttle?}}`) | Same, written after `onceProps` | Kept on partial reloads for props they include, always props, and props excluded from the first visit |
| Event given as a class (channels from `broadcastOn()`, name from `broadcastAs()`) | An event instance gives both; a `Type` gives the default name only, so `channel:` is needed | Laravel builds the event without its constructor (`newInstanceWithoutConstructor`) to call `broadcastOn()`; .NET has no AOT-safe equivalent. The error messages are Laravel's |
| `Inertia::broadcastProps([...])` → `{"__inertia":{"props":{...}}}` | `await Inertia.BroadcastPropsAsync(services, props)` | Put the result in the event's `BroadcastWith()` |
| `X-Socket-Id` sent by the client; `toOthers()` | The same header; `ToOthers(request)` | |

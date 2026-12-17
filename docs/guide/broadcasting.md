# Broadcasting

## Broadcasting

M12 adds Laravel-style [broadcasting](https://laravel.com/docs/12.x/broadcasting) and a websocket server that speaks the Pusher protocol as Laravel Reverb serves it, so `laravel-echo`, `pusher-js` and `@laravel/echo-vue` connect unchanged. The namespaces are `LaraNet.Core.Broadcasting` (events, channels, authorization, the manager) and `LaraNet.Core.Broadcasting.Server` (the server). [The protocol](../guide/broadcasting-protocol.md), [the parity table](../parity/broadcasting.md) and [the differences](../parity/broadcasting-differences.md) are in `docs/broadcasting`.

**Setup.** The server runs inside the app, on its port (Reverb's role). The broadcaster sends to it directly:

```csharp
var app = new BroadcastApplication { Id = "my-app", Key = "my-key", Secret = secret };
services.AddBroadcastServer(o => o.Apps.Add(app));          // config/reverb.php
services.AddBroadcasting(o =>                               // config/broadcasting.php
{
    o.AddServer("reverb", app);                             // or AddPusher(...) for a real Reverb or Pusher
    o.Default = "reverb";
    o.JsonTypeInfoResolver = AppBroadcastJsonContext.Default;
    o.Channels(c => c.Map());                               // the generated [BroadcastChannel] rules
});

router.MapBroadcastServer();      // /app/{key} and Reverb's /apps HTTP API, outside the web group
router.MapBroadcastingAuth();     // GET/POST /broadcasting/auth in the web group (session, CSRF): Broadcast::routes()
```

**Events.** `IShouldBroadcast` (queued) and `IShouldBroadcastNow` events have `BroadcastOn`, `BroadcastAs`, `BroadcastWith`, `BroadcastWhen`, `BroadcastQueue` and `BroadcastConnections`. `await broadcasts.Event(e).ToOthers(request)` skips the socket in `X-Socket-ID`; `broadcasts.On("orders").As("Shipped").With(json).SendAsync()` is `Broadcast::on(...)`. Queued events go through a bounded in-memory queue and the `BroadcastQueueWorker` hosted service (retries with `IBroadcastRetry`, `IBroadcastFailed.Failed`, `IShouldRescue`). That queue is not durable: a crash loses what is still queued, and the worker logs a warning at startup. Register a durable `IBroadcastQueue`, or call `BroadcastNowAsync` from a durable job, for broadcasts that must not be lost. `BroadcastNotificationCreated` and `ModelBroadcast.Created(model)` send the events Echo's `.notification()` and model listeners expect; the app calls them itself, since notifications and model events are not wired to broadcast on their own.

**Channel rules.** These are `routes/channels.php`. A rule is a lambda (`c.Channel<User>("orders.{id}", (user, ctx) => ...)`) or a class the generator maps:

```csharp
[BroadcastChannel("posts.{post:int}")]
public sealed class PostChannel
{
    [Can<User>("view", nameof(post))]                       // an M4 policy
    public bool Join(User user, Post post) => true;         // Post comes from its IRouteModelBinder
}
```

`Join` returns `bool`, `ChannelAuthorization`, or the presence member info (`user_info`), optionally async. Placeholders match one dot-free segment. A missing model or a failed policy is 403. A presence member's `user_id` is `IBroadcastIdentifiable.BroadcastIdentifier` or `BroadcastingOptions.UserIdentifier(user)`.

**Several nodes.** `services.AddRedisBroadcastScaling(...)` (package `LaraNet.Broadcasting.Redis`, on M13's Redis connection) or `services.AddPostgresBroadcastScaling(...)` (package `LaraNet.Broadcasting.PostgreSql`, `LISTEN/NOTIFY`) fans events, client events and presence out across processes. Presence members, counts and node liveness live in the shared store. When a node dies, another node removes its members and announces their departure.

**Bounds.** Message size, request size, connections per app, channels per connection, presence members, and a per-connection send queue (bytes, messages, write timeout) are all limited. A slow reader gets `pusher:error` 4100 and is disconnected; the server never buffers without limit. Stopping the server closes every socket with 1001.

**Memory and the GC.** A broadcast is encoded once per channel, and the same frame is queued on every subscriber. A
delivery allocates almost nothing (about 11 bytes, measured with 64 subscribers), and an idle connection holds no
read or send buffer. What is left is mostly the runtime's:
- With the default settings, the GC lets gen0 garbage build up to a budget that can reach tens of megabytes (it is
  sized from the CPU cache), so RSS rises at first and then levels off.
- The first broadcasts compile the hot paths with the JIT, a fixed cost in native memory.

For a standalone server (`BroadcastServerHost`, the equivalent of `reverb:start`) where
memory per connection matters:
- **Use Workstation GC:** `<ServerGarbageCollection>false</ServerGarbageCollection>` in the host's project. Server GC,
  the default `LaraNet.Core` sets, collects far less often under this load, and its RSS kept rising through a
  4-minute soak.
- **Publish it with Native AOT**, still with Workstation GC: Native AOT honours the same setting, and the package
  defaults it to Server GC. The server is AOT clean. With no JIT, a settled connection costs about 10 KB less RSS,
  and the first broadcasts barely move it.
- **Optionally, set `DOTNET_GCgen0size`** (for example `0x400000`, 4 MB) to make Workstation GC collect sooner. Server
  GC with DATAS, its .NET 10 default, ignores it.

GC settings apply to the whole process. A server mounted in the web app (`MapBroadcastServer`) shares the web app's
GC, so keep Server GC there for request throughput. The measurements are in the
[M12 decision record](../decisions/2026-12-15-m12-broadcasting.md#2026-12-17--p4-memory-per-connection).

**Inertia live props.** `Inertia.Live(callback, on: "PostPublished", channel: "posts")`, or `.Live(...)` on `Always`, `Optional`, `Defer` and `Once` props, writes `liveProps` into the page as inertia-laravel 3.8 does. `await Inertia.BroadcastPropsAsync(services, props)` builds the `{"__inertia":{"props":...}}` payload an event can carry, so clients apply the new value without a request. On the client, pass `live: echo()` from `@inertiajs/vue3/echo` to `createInertiaApp`.

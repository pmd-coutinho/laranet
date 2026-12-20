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
read or send buffer, and no timer unless a write to it once had to wait. What is left is mostly the runtime's:
- With the default settings, the GC lets gen0 garbage build up to a budget that can reach tens of megabytes (it is
  sized from the CPU cache), so RSS rises at first and then levels off.
- On the JIT, the first connections and broadcasts compile the hot paths, and tiered compilation compiles the
  hottest methods a second time. The JIT's working memory, the compiled code and the C allocator's arenas that keep
  it are a one-off cost in native memory of about 13–15 MB on Linux, whatever the number of connections.

For a standalone server (`BroadcastServerHost`, the equivalent of `reverb:start`) where
memory per connection matters:
- **Use Workstation GC:** `<ServerGarbageCollection>false</ServerGarbageCollection>` in the host's project. Server GC,
  the default `LaraNet.Core` sets, collects far less often under this load, and its RSS kept rising through a
  4-minute soak.
- **Publish it with Native AOT**, still with Workstation GC: Native AOT honours the same setting, and the package
  defaults it to Server GC. The server is AOT clean. With no JIT, a settled connection costs about 10 KB less RSS,
  and the first broadcasts barely move it.
- **On the JIT, publish ReadyToRun and turn tiered compilation off**, still with Workstation GC:

  ```xml
  <PublishReadyToRun>true</PublishReadyToRun>       <!-- dotnet publish -r <rid>: precompiles LaraNet and the app -->
  <TieredCompilation>false</TieredCompilation>     <!-- use that code as is; compile the rest once, optimized -->
  ```

  On Linux this took about 11 MB (10.6–11.8 MB), or 11–13 KB per connection at 900 sockets, off the host's RSS
  under broadcast. The JIT's native memory then stops growing after the first broadcast; what still moves is the
  GC's gen0, as on a Native AOT host. The cost is steady-state CPU: precompiled code is not recompiled for the load
  it sees. In runs side by side on Linux (two of each) it used about 25% more CPU per event than the
  defaults; an earlier pair, on a CPU whose clock moved between runs, did not show it. Expect a cost and measure it
  on your own load: this trades CPU for memory. Tiered compilation off alone saved about 7–8 MB. With tiered
  compilation on, ReadyToRun or `<TieredPGO>false</TieredPGO>` saves 1–5 MB, within the noise between runs.
- **Set `DOTNET_gcServer=0` and `DOTNET_GCgen0size=200000` (2 MiB, unprefixed hex)** on standalone Linux hosts with
  large L3 caches to stop Workstation GC from growing gen0 to the CPU's L3 cache size (for example, 36 MiB on large
  x86_64 chips). **Do not add a `0x` prefix:** Native AOT's `rhconfig` hex parser silently ignores `0x`-prefixed values,
  whereas unprefixed hex (`200000`) is accepted by both CoreCLR JIT and Native AOT (verified on .NET 10.0.15 by reading
  `GC.GetConfigurationVariables()`: `ServerGC=False`, `HeapCount=1`, `GCGen0MaxBudget=6291456` / ~2.0 MiB effective
  gen0 budget, vs `GCGen0MaxBudget=18874368` when `0x200000` is passed to Native AOT). Server GC with DATAS (the .NET 10
  default) ignores `DOTNET_GCgen0size`.
  - **Trade-offs:** capping gen0 at 2 MiB keeps broadcasting RSS flat and lowers worst-case GC pause spikes (13.6 ms vs
    29.8 ms max in 90 s @ 40 events/s tests), at the cost of more frequent Gen0 collections. On low-allocation WebSocket
    fan-out hosts that CPU cost is negligible, and on small-L3 hosts (such as Apple M1 Pro or small cloud VMs) the
    default gen0 budget is already small enough that the setting makes little difference. **Do not use it on high-throughput
    web/API hosts** or on servers mounted inside the web app (`MapBroadcastServer`): frequent 2 MiB Gen0 collections hurt
    request throughput and CPU efficiency on allocation-heavy HTTP workloads, where Server GC should be kept.
- **If the host must use Server GC**, only a heap limit made it level off: `DOTNET_GCHeapHardLimit` (for example
  `0x5000000`, 80 MB, for 900 connections). The process fails with `OutOfMemoryException` past the limit, so size
  it from the connection limit (about 16 KB of managed heap per connection) with a wide margin. DATAS off,
  `GCgen0size`, `GCgen0MaxBudget`, one heap (`GCHeapCount=1`) and `GCConserveMemory` did not stop the rise.

These settings apply to the whole process, and LaraNet sets none of them for you. A server mounted in the web app
(`MapBroadcastServer`) shares the web app's runtime, so keep Server GC and tiered compilation there for request
throughput. The measurements are in the [M12 decision record](../decisions/2026-12-15-m12-broadcasting.md#2026-12-18--p5-the-jit-hosts-memory).

**Inertia live props.** `Inertia.Live(callback, on: "PostPublished", channel: "posts")`, or `.Live(...)` on `Always`, `Optional`, `Defer` and `Once` props, writes `liveProps` into the page as inertia-laravel 3.8 does. `await Inertia.BroadcastPropsAsync(services, props)` builds the `{"__inertia":{"props":...}}` payload an event can carry, so clients apply the new value without a request. On the client, pass `live: echo()` from `@inertiajs/vue3/echo` to `createInertiaApp`.

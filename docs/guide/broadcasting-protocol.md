# The broadcasting protocol (M12)

This is the contract LaraNet's websocket server keeps. It is the subset of the
[Pusher channels protocol](https://pusher.com/docs/channels/library_auth_reference/pusher-websockets-protocol/),
version 7, that [Laravel Reverb](https://github.com/laravel/reverb) serves, with the Pusher HTTP API that Laravel's
`pusher` broadcaster calls. The official clients (`pusher-js` 8.6.0, `laravel-echo` 2.6.3 and `@laravel/echo-vue`
2.6.3) talk to it unchanged. Nothing here is invented: where Reverb and the Pusher documentation disagree, the
section says which one LaraNet follows and why.

The reference is Reverb **v1.15.0** (`laravel/reverb`, pinned in `conformance/laravel-reverb/composer.json`),
`laravel/framework` v13.46.0 and `pusher/pusher-php-server` 7.3.0. The differential run in
[`conformance/broadcast/`](../../conformance/broadcast) checks every frame and HTTP answer below against Reverb, and
[`differences.md`](../parity/broadcasting-differences.md) lists what it found.

Code: `src/LaraNet.Core/Broadcasting/Server` (namespace `LaraNet.Core.Broadcasting.Server`).

## 1. Encoding

- Every message is one websocket **text** frame holding a JSON object with `event`, and optionally `data` and
  `channel`.
- `data` is a **string holding JSON** in every server message, except a rebroadcast client event, whose `data` is the
  decoded value (Reverb decodes the client's `data` and encodes the event again).
- Server messages are encoded the way PHP's `json_encode` does by default, so they match Reverb byte for byte:
  `/` is escaped as `\/`, every character outside ASCII as `\uXXXX` (lowercase hex, UTF-16 surrogate pairs), and an
  empty map that went through PHP as an array is `[]`. Key order is Reverb's: `event`, `data`, `channel` for server
  events, `event`, `channel`, `data`, `user_id` for client events.
- A binary message is handled like a text message, as in Reverb (its message handler does not look at the opcode).
  A text message that is not valid UTF-8 closes the connection with 1007.

## 2. Connecting

`GET {path}/app/{key}` with the websocket upgrade headers (RFC 6455, version 13). The query string pusher-js sends
(`protocol=7&client=js&version=8.6.0&flash=false`) is accepted and not checked, as in Reverb.

| Case | Server answer | Close |
|---|---|---|
| Not a websocket request (no `Upgrade: websocket`) | HTTP 400, as Reverb's negotiator | — |
| Unknown `key` | `pusher:error` `{"code":4001,"message":"Application does not exist"}` | close 4001 |
| `Origin` host not in the app's `allowed_origins` (`*` allows all, `*.example.com` patterns as `Str::is`) | `pusher:error` 4009 `Origin not allowed` | close 4009 |
| The app already has `max_connections` open connections on this node (checked atomically: concurrent opens never go over) | `pusher:error` 4004 `Application is over connection quota` | close 4004 |
| Accepted | `pusher:connection_established` | — |

```json
{"event":"pusher:connection_established","data":"{\"socket_id\":\"123456789.987654321\",\"activity_timeout\":30}"}
```

`socket_id` is two random integers from 1 to 1,000,000,000 joined by a dot, as Reverb's `GeneratesIdentifiers`
(it matches the `\A\d+\.\d+\z` check of the Pusher libraries). `activity_timeout` is the app's activity timeout in
seconds (default 30).

**Close semantics.** LaraNet sends the error, then a websocket close frame **with the error code**, so the client
applies the Pusher rules: 4000–4099 do not reconnect, 4100–4199 reconnect after a back-off, 4200–4299 reconnect at
once. Reverb sends the same error but drops the TCP connection without a close frame, so its clients see 1006 and
always reconnect. Following the Pusher rule is the reason this section exists in the roadmap; the difference is
listed in [`differences.md`](../parity/broadcasting-differences.md).

## 3. Client messages

| `event` | `data` | Server action |
|---|---|---|
| `pusher:subscribe` | `{"channel": string, "auth"?: string, "channel_data"?: string}` | §4 |
| `pusher:unsubscribe` | `{"channel": string}` | Leaves the channel; no reply. Unknown channels are ignored |
| `pusher:ping` | anything | Replies `{"event":"pusher:pong"}` (no `data`) |
| `pusher:pong` | anything | Marks the connection active |
| `client-*` | any JSON | §6 |
| any other `pusher:*` (for example `pusher:signin`) | — | `pusher:error` 4200 `Invalid message format`, connection stays open (Reverb throws "Unknown Pusher event") |
| any other name not starting with `client-` | — | Ignored, as in Reverb |

A message that is not JSON, or has no string `event`, gets `pusher:error`
`{"code":4200,"message":"Invalid message format"}` and the connection stays open. If `data` is a string that holds
JSON it is decoded first (Reverb's `Str::isJson`).

**Activity.** Every message, and every websocket ping or pong control frame, marks the connection active. Every
`ping_interval` seconds (default 60, Reverb's schedule) the server:

1. sends `pusher:error` `{"code":4201,"message":"Pong reply not received in time"}` to each connection that was
   pinged and has stayed inactive since, then closes it with 4201;
2. pings each connection inactive for `ping_interval` seconds: a websocket ping frame if the client has sent control
   frames before, `{"event":"pusher:ping"}` otherwise.

pusher-js also pings by itself after `activity_timeout` seconds of silence and expects `pusher:pong`.

## 4. Subscribing

Channel names are at most 164 characters; a longer name gets

```json
{"event":"pusher:subscription_error","data":"{\"type\":\"InvalidChannelName\",\"error\":\"Channel name is too long\",\"status\":4300}","channel":"..."}
```

A connection may hold `max_channels_per_connection` channels (default 1000). Over that it gets the same message with
`"type":"LimitReached","error":"Connection is over channel quota"`.

The channel type comes from its prefix, in Reverb's order:

| Prefix | Type |
|---|---|
| `private-cache-` | private cache channel |
| `presence-cache-` | presence cache channel |
| `cache` | public cache channel |
| `private` (this includes `private-encrypted-`) | private |
| `presence` | presence |
| anything else | public |

**Public** channels need no `auth`. **Private** and **presence** channels need
`auth = "<app key>:" + hex(HMAC-SHA256(secret, "<socket_id>:<channel>[:<channel_data>]"))`. Only the part after the
first `:` is compared (constant time), as in Reverb. A wrong or missing signature gets
`pusher:error` `{"code":4009,"message":"Connection is unauthorized"}` with no `channel` field, and the connection
stays open.

Success:

```json
{"event":"pusher_internal:subscription_succeeded","data":"{}","channel":"orders"}
```

For a presence channel `data` is the member list:

```json
{"presence":{"count":2,"ids":[1,2],"hash":{"1":{"name":"Ada"},"2":{}}}}
```

`ids` keeps each `user_id` as sent in `channel_data` (number or string), each user once. `hash` maps `user_id` to
`user_info` (`{}` when absent). If any member has no `user_id`, the list is empty (`count` 0), as in Reverb.

`subscription_succeeded` is always the first frame of a channel a client sees. Events broadcast while the subscription
is being set up (a presence join waits on the scaling store) are held and sent right after it, in order. Reverb gets
the same order by running on one thread.

**Cache channels** then send the last event broadcast on the channel, or
`{"event":"pusher:cache_miss","channel":"cache-x"}` when there is none.

**Presence events.** When the first connection of a user joins, every other member gets

```json
{"event":"pusher_internal:member_added","data":"{\"user_id\":3,\"user_info\":{\"name\":\"Grace\"}}","channel":"presence-room"}
```

and when the user's last connection leaves (unsubscribe, close, prune, or its node dies, §8), the others get
`pusher_internal:member_removed` with `{"user_id":3}`. A second connection of the same user adds no member.

**Presence member limit.** LaraNet bounds a presence channel to `max_presence_members` users (default 100, Pusher's
limit; Reverb has none). A new user over the limit gets a `pusher:subscription_error` with
`"type":"LimitReached","error":"Presence channel is over member quota","status":4300`.

## 5. Events from the server

```json
{"event":"App\\Events\\PostPublished","data":"{\"post\":{\"id\":1}}","channel":"posts"}
```

The `data` string is relayed exactly as the trigger sent it. An event triggered on several channels arrives once per
channel, with that channel's name. The connection named by `socket_id` in the trigger is skipped (`toOthers`).

## 6. Client events

A `client-*` event `{"event":"client-typing","channel":"private-chat","data":{...}}` is relayed to the channel's other
connections. With the app's `accept_client_events_from`:

- `members` (default): the sender must be subscribed to the channel, else `pusher:error`
  `{"code":4009,"message":"The client is not a member of the specified channel."}`. The relayed event holds only
  `event`, `channel`, `data` and the sender's `user_id` from its signed `channel_data` (presence channels). A public
  channel's `channel_data` is not signed and is ignored, so no `user_id` is added there (D5).
- `all`: relayed as received, without the membership check (a `user_id` in it is whatever the client wrote).
- anything else: `pusher:error` `{"code":4301,"message":"The app does not have client messaging enabled."}`.

As in Reverb, the server does not check the channel type: Pusher rejects client events on public channels, Reverb and
LaraNet relay them to members. Echo's `whisper` only uses private and presence channels.

**Rate limit.** With `rate_limiting.enabled`, more than `max_attempts` messages in `decay_seconds` get `pusher:error`
4301 `Rate limit exceeded`; with `terminate_on_limit` the connection is then closed with 4100, a code pusher-js
reconnects after (with a back-off). A close code of 4300 or more would make pusher-js give up for good (D4).

**Failures.** Any other failure while handling a message (the shared store or the pub/sub is down) answers
`pusher:error` 4200 `Invalid message format`, as Reverb's `Server::error` does, and the connection stays open.

## 7. Encrypted channels

`private-encrypted-*` channels are private channels to the server, which relays ciphertext it cannot read. The
broadcaster encrypts each event's `data` with NaCl `secretbox` (XSalsa20-Poly1305) under
`SHA256(channel + master_key)`, as `{"nonce": base64, "ciphertext": base64}`. The auth endpoint adds
`shared_secret` (that key, base64) to its answer; pusher-js decrypts with tweetnacl. An encrypted channel cannot be
triggered together with other channels in one call (Pusher's rule).

## 8. Several nodes

Each node runs its own websocket server. A broadcast, a client event or a presence change is published to every node
through Redis pub/sub (or PostgreSQL `LISTEN/NOTIFY`), and each node delivers it to its own connections; the sender's
socket is skipped on whichever node holds it. Presence members, channel subscription counts and connection counts
live in the shared store (Redis or PostgreSQL), keyed by node. Each node refreshes a liveness key every 5 seconds;
when a node's key expires (15 seconds), the first live node to notice removes that node's members and broadcasts
`member_removed` for each user who has no connection left. Reverb gathers presence with a pub/sub request instead and
never removes the members of a node that died.

The removal is atomic with joins, leaves and heartbeats: one Lua script per dead node on Redis; on PostgreSQL one
transaction that deletes the dead nodes' rows first (ordering each with that node's own heartbeat), then takes the
advisory lock of every channel any of them is on, in one sorted pass. The restore takes its locks in the same order,
so the two cannot deadlock. A node whose heartbeat lapsed but is still running finds out on its next
heartbeat (Redis `ZADD` adds it anew; the PostgreSQL upsert inserts the row, `xmax = 0`). It then writes its counts
and presence members back from memory and broadcasts `member_added`, to every socket, for its users the reaper
announced as gone. A leave whose row the reaper already removed announces nothing, so no departure is announced
twice. Store operations that fail (a leave during an outage) are retried on the maintenance timer and the heartbeat. A
retried leave removes only the subscription it names (the entry's `at`, unique per node), never a newer subscription
of the same socket, and a retried `member_removed` is dropped when the user is back on the channel.

The node message is LaraNet's own JSON envelope (`{"type":"message","app":"id","payload":{...},"socket_id":"..."}`).
Reverb nodes and LaraNet nodes cannot share a Redis channel: Reverb's envelope holds PHP-`serialize`d objects.

PostgreSQL's `NOTIFY` payload is limited to 8,000 bytes. A larger envelope (over `MaxNotifyPayload`, 7,900 bytes by
default) is stored in a `_messages` table and the notification carries `@<id>`. Each node loads the row; rows older
than 5 minutes are pruned. Both stores deliver one publisher's messages in order. A node that loses its subscription
connection reconnects, but messages published meanwhile are lost, as with Redis pub/sub.

## 9. HTTP API

Routes, under the same optional `path` prefix:

| Method and path | Answer |
|---|---|
| `POST /apps/{app_id}/events` | `{}`, or `{"channels":{...}}` with `info` |
| `POST /apps/{app_id}/batch_events` | `{"batch":{}}`, or `{"batch":[{...},...]}` when an item has `info` |
| `GET /apps/{app_id}/connections` | `{"connections": n}` |
| `GET /apps/{app_id}/channels[?filter_by_prefix=&info=]` | `{"channels":{"name":{...}}}` |
| `GET /apps/{app_id}/channels/{channel}[?info=]` | `{"occupied":bool, ...}` |
| `GET /apps/{app_id}/channels/{channel}/users` | `{"users":[{"id":...}]}`; 404 `{}` for an unknown channel, 400 `{}` for a non-presence channel |
| `POST /apps/{app_id}/users/{user_id}/terminate_connections` | `{}`; closes that user's connections on every node |
| `GET /up` | `{"health":"OK"}` |

**Signature.** Every `/apps` request carries `auth_key`, `auth_timestamp`, `auth_version` and `auth_signature` in its
query string, and `body_md5` when it has a body. The server rebuilds

```
METHOD \n path \n sorted "key=value" pairs joined with "&"
```

from every query parameter except `auth_signature`, `body_md5`, `appId`, `appKey` and `channelName`, plus
`body_md5 = md5(body)` when the body is not empty, and compares `hex(HMAC-SHA256(secret, ...))` in constant time.
Arrays join with `,`. The timestamp must be within 600 seconds of the server clock. Failures answer 401
`Authentication signature invalid.`; an unknown app 404 `No matching application for ID [x].`.

**Event body.** `{"name": string, "data": string, "channel": string}` or `"channels": [string]`, optional
`socket_id` and `info`. A missing field answers 422 with Laravel's validation messages (`{"name":["The name field is
required."]}`). Batch items take `name`, `data`, `channel`, `socket_id`, `info`. `info` takes `subscription_count`,
`user_count` (presence channels only) and `occupied`; `cache` returns a cache channel's last event.

**Limits.** A request body over `max_request_size` (default 10,000 bytes, Reverb's) answers 413
`Payload too large.`; malformed JSON answers 500 `Internal server error.` as in Reverb. An unknown path answers 404
`Not found.`, a known path with the wrong method 405 `Method not allowed.`.

## 10. Bounds

Every resource a client can grow is bounded. The defaults hold for one app on one node.

| Bound | Default | Over the bound |
|---|---|---|
| Websocket message size (after reassembling fragments) `max_message_size` | 10,000 bytes (Reverb) | close 1009, as Reverb's frame buffer |
| HTTP request size `max_request_size` | 10,000 bytes | 413 |
| Connections per app per node `max_connections` | unlimited (Reverb); set it | `pusher:error` 4004, close 4004 |
| Channels per connection `max_channels_per_connection` | 1000 | `subscription_error` `LimitReached` |
| Presence members per channel `max_presence_members` | 100 | `subscription_error` `LimitReached` |
| Per-connection send queue `max_send_queue_bytes` / `max_send_queue_messages` | 1 MiB / 1,000 messages | `pusher:error` `{"code":4100,"message":"Over capacity"}`, close 4100, queue dropped |
| One write to a socket `send_timeout` | 10 seconds | the same as a full queue |
| Handshake (time from TCP connect to upgrade) | Kestrel's request-header timeout (30 s) | connection closed |

The send queue is the backpressure point: a broadcast is encoded once and the same bytes are queued on every
subscriber. A client that does not read fills its queue, is told it is over capacity and is disconnected; the server
never buffers without limit. Reverb has no send-queue bound (ReactPHP buffers in memory); 4100 is the Pusher code for
"over capacity, reconnect after a back-off".

## 11. Left out, and why

| Feature | Why |
|---|---|
| `pusher:signin`, user authentication and `#server-to-user-*` channels, `POST /apps/{id}/users/{user}/events` | Reverb does not implement them (`pusher:signin` is an unknown event); `laravel-echo` does not use them |
| Webhooks (`channel_occupied`, `member_added`, ...) | Not in Reverb |
| Protocol versions below 7, `protocol` query check (4006–4008) | Reverb accepts any; every current client speaks 7 |
| `4000` SSL only, `4003` app disabled, `4005` path not found | Reverb does not send them; TLS is the reverse proxy's job (Kestrel can still be given a certificate) |
| JSONP auth (`callback`) | Laravel only allows it with `allow_jsonp`; deprecated |
| Reverb's Pulse and Telescope recorders, `reverb:restart` signal file | Laravel tooling; LaraNet has none of it. Restart by stopping the process (sockets close with 1001, §12) |
| Mixing Reverb and LaraNet nodes on one Redis channel | Reverb's envelope is PHP-serialized (§8) |

## 12. Shutdown

On SIGTERM or `StopAsync` the server stops accepting connections, then sends each open socket a close frame 1001
("going away") and waits up to 5 seconds for the clients to answer before aborting. pusher-js reconnects on 1001,
so clients move to another node behind a load balancer. Presence members of the stopping node are removed and
`member_removed` is broadcast before it leaves the cluster.

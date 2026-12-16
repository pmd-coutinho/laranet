# M12 broadcasting conformance

LaraNet's websocket server, `/broadcasting/auth` and Inertia live props, checked against the Laravel originals.
Nothing here is part of the solution build. The tests in `tests/LaraNet.Tests/Broadcasting` use the recorded
results, so the PHP side only has to run again when a pinned version changes.

## Pinned versions

| Piece | Version | Where |
|---|---|---|
| Laravel framework | v13.46.0 (from the v13.11.0 skeleton) | `../laravel-reverb` (composer.lock) |
| Laravel Reverb | 1.15.0 | `../laravel-reverb` |
| pusher/pusher-php-server | 7.3.0 | `../laravel-reverb` |
| inertiajs/inertia-laravel | 3.8.0 | `../laravel-reverb` |
| pusher-js / laravel-echo / @laravel/echo-vue | 8.6.0 / 2.6.3 / 2.6.3 | `samples/Publishing/Publishing.App/package.json` |
| @inertiajs/vue3 (live transport) | 3.11.0 | `samples/Publishing/Publishing.App/package.json` |

## Protocol differential: Reverb vs LaraNet

`differential.mjs` is a scripted Pusher client (Node 22's built-in `WebSocket` and `fetch`). It runs 17 scenarios
against a server: connect, unknown app, ping, public, private, presence (with and without `channel_data`), client
events (`members`, `all`, `none`), malformed messages, cache channels, encrypted channels, the HTTP API (events,
batch events, channels, channel, users, connections, signature errors, and a body that differs from the signed one), terminate_connections, quotas and limits
(connections, message size, channels per connection), allowed origins, and rate limits that terminate. It writes one
transcript per server. Socket ids and signatures are normalized. HTTP answers are logged after a 400 ms quiet period,
so frames that arrive at the same time are recorded in a stable order.

`compare.mjs` diffs the two transcripts. It fails on any difference `expected-differences.json` does not list. The
only reordering it accepts is two frames to different sockets swapping places (D2, see
`docs/parity/broadcasting-differences.md`).

```sh
# PHP 8.4 and Composer from a temporary nix shell (no system change); Node 22 on PATH.
nix shell nixpkgs#php84 nixpkgs#php84Packages.composer nixpkgs#nodejs_22 -c ./run.sh
# Against a Native AOT build of the proof app instead of `dotnet run`:
LARANET_HOST=/path/to/LaraNet.Broadcasting.AotProof nix shell ... -c ./run.sh
```

`run.sh` starts Reverb with `php artisan reverb:start` on port 18080, as a child process that is stopped when the
script exits. It then starts LaraNet on port 18081 from `tests/aot/LaraNet.Broadcasting.AotProof` in `serve` mode. Both
servers get the same four apps (`../laravel-reverb/config/reverb.php`, and the proof app's `serve` mode). Neither
needs Docker. Before Reverb starts, `run.sh` creates and migrates the Laravel app's SQLite database (git-ignored, so a
fresh clone has none). Without it, Reverb's restart check throws at startup, Collision registers Whoops as PHP's error
handler, and every later PHP deprecation is thrown: Reverb then answers 4200 where it answers 4009. That happened in
R1 (see the [M12 decision record](../../docs/decisions/2026-12-15-m12-broadcasting.md#2026-12-16--r1-follow-up-the-failing-differential)).
After the Reverb run, `run.sh` fails if Reverb logged anything but INFO lines, and leaves `recorded/reverb.json` as it was.

Results go to `recorded/`: `reverb.json`, `laranet.json` and `diff.txt`. `diff.txt` is written whether the run passes
or not, and its last line starts with `PASS` or `FAIL`. **Commit the recordings only after a run that exits 0.**
`BroadcastDifferentialRecordM12Tests` fails the suite when the committed transcripts have an undocumented difference
or the committed `diff.txt` is not exactly what the comparison writes. It uses a C# port of `compare.mjs`, so it runs
without Node; a second test (with Node) checks that `compare.mjs` and the port agree. The last run (2026-12-16, against
the Native AOT build) gave `PASS: 17 scenarios, 185 Reverb lines, 8 documented differences, 0 undocumented`.

`SCENARIOS=a,b node differential.mjs ...` records only the named scenarios, and `compare.mjs ... --partial` compares
only the scenarios the LaraNet transcript has.

## Mutation self-test

`self-test.sh` checks that the differential can fail. Each entry in `mutations/mutations.json` is a planted bug:
- a wrong error code or HTTP status;
- unchecked channel signatures;
- `socket_id` ignored;
- the client's `body_md5` trusted;
- no `member_removed`;
- no timestamp window.

For each entry the script:
1. copies `src/` and the proof app to a temporary directory;
2. applies the mutation (`mutations/apply.mjs`, which fails unless the text occurs exactly once);
3. builds and serves the copy on port 18082;
4. records the mutation's scenarios;
5. requires `compare.mjs --partial` to fail against `recorded/reverb.json`.

The unmutated copy goes first and must pass. Record `reverb.json` with `run.sh` first.

```sh
nix shell nixpkgs#nodejs_22 nixpkgs#rsync -c ./self-test.sh
```

The last run (2026-12-16): the control passed and all 7 mutations were caught
(`docs/evidence/m12-review/r1-differential-self-test.txt`).

## Goldens for the Laravel side

- `recorded/live-props.json`: the page objects inertia-laravel 3.8.0 renders for live props, and its error messages.
  `InertiaLivePropsM12Tests` compares against it.
  `cd ../laravel-reverb && nix shell nixpkgs#php84 -c php scripts/live-props.php > ../broadcast/recorded/live-props.json`
- `/broadcasting/auth` bodies: pusher-php-server signs, and Laravel's `JsonResponse` encodes, as `PusherBroadcaster`
  returns them. Its output is inlined in `BroadcastingApiM12Tests`.
  `cd ../laravel-reverb && nix shell nixpkgs#php84 -c php scripts/auth.php`

## Clean-up

`vendor/`, `.env` and logs are git-ignored. Reverb is a foreground process of `run.sh`; check with
`pgrep -f "artisan reverb:start"` that nothing is left after an interrupted run.
